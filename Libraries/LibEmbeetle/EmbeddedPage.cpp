#include "Embeetle.h"
#include "EmbeddedNetwork.h"
#include "HostFont.h"
#include "InProcessStorage.h"
#ifdef EMBEETLE_PACK_ANDROID_ICU_DATA
#    include "AndroidIcuData.h"
#endif
#include <AK/Base64.h>
#include <AK/ByteBuffer.h>
#include <AK/CharacterTypes.h>
#include <AK/HashMap.h>
#include <AK/ScopeGuard.h>
#include <AK/StringConversions.h>
#include <AK/StringBuilder.h>
#include <AK/Utf16String.h>
#include <LibCore/AnonymousBuffer.h>
#include <LibCore/EventLoop.h>
#include <LibCore/ResourceImplementationFile.h>
#include <LibGC/Heap.h>
#include <LibGC/Root.h>
#include <LibGfx/Bitmap.h>
#include <LibGfx/DecodedImageFrame.h>
#include <LibGfx/Font/Font.h>
#include <LibGfx/ImageFormats/ImageDecoder.h>
#include <LibGfx/ImageFormats/PNGWriter.h>
#include <LibGfx/Palette.h>
#include <LibGfx/SystemTheme.h>
#include <LibMediaClient/RemotePlaybackManager.h>
#include <LibURL/Parser.h>
#include <LibWeb/Bindings/MainThreadVM.h>
#include <LibWeb/CSS/CSSStyleProperties.h>
#include <LibWeb/DOM/Document.h>
#include <LibWeb/DOM/Element.h>
#include <LibWeb/DOM/Range.h>
#include <LibWeb/DOM/Text.h>
#include <LibWeb/Fetch/Fetching/Fetching.h>
#include <LibWeb/Fetch/Infrastructure/FetchAlgorithms.h>
#include <LibWeb/Fetch/Infrastructure/FetchController.h>
#include <LibWeb/Fetch/Infrastructure/HTTP/ResponseView.h>
#include <LibWeb/HTML/EventLoop/EventLoop.h>
#include <LibWeb/HTML/LocalTraversableNavigable.h>
#include <LibWeb/HTML/Parser/HTMLParser.h>
#include <LibWeb/HTML/SessionHistoryEntry.h>
#include <LibWeb/HTML/Scripting/Agent.h>
#include <LibWeb/HTML/Scripting/TemporaryExecutionContext.h>
#include <LibWeb/HTML/Window.h>
#include <LibWeb/Loader/ResourceLoader.h>
#include <LibWeb/Page/Page.h>
#include <LibWeb/Painting/HostPaint.h>
#include <LibWeb/Painting/Scrolling.h>
#include <LibWeb/Platform/EventLoopPlugin.h>
#include <LibWeb/Platform/FontPlugin.h>
#include <LibWeb/Platform/ImageCodecPlugin.h>
#include <LibWebCommon/HighResolutionTime/Clocks.h>
#include <LibWebCommon/HTML/NavigationPopulationRequest.h>
#include <LibWebCommon/HTML/PolicyContainers.h>
#include <LibWebCommon/MimeSniff/MimeType.h>
#include <bit>
#include <cmath>
#include <mutex>
#include <thread>

namespace {

class EmbeddedPageClient final : public Web::PageClient {
    GC_CELL(EmbeddedPageClient, Web::PageClient);
    GC_DECLARE_ALLOCATOR(EmbeddedPageClient);

public:
    EmbeddedPageClient(u64 namespace_id, u32 width, u32 height, NonnullRefPtr<Gfx::PaletteImpl> palette)
        : m_page_id(namespace_id)
        , m_cross_process_ids { .namespace_id = namespace_id }
        , m_screen_rect { 0, 0, static_cast<int>(width), static_cast<int>(height) }
        , m_palette(move(palette))
    {
    }

    virtual Web::PageId id() const override { return m_page_id; }
    virtual Web::HTML::CrossProcessId allocate_cross_process_id() override { return m_cross_process_ids.allocate(); }
    virtual Web::Page& page() override { return *m_page; }
    virtual Web::Page const& page() const override { return *m_page; }
    virtual bool is_connection_open() const override { return m_open; }
    virtual Gfx::Palette palette() const override { return Gfx::Palette(*m_palette); }
    virtual Web::DevicePixelRect screen_rect() const override { return m_screen_rect; }
    virtual double zoom_level() const override { return 1.0; }
    virtual double device_pixel_ratio() const override { return 1.0; }
    virtual double device_pixels_per_css_pixel() const override { return 1.0; }
    virtual Web::CSS::PreferredColorScheme preferred_color_scheme() const override { return Web::CSS::PreferredColorScheme::Auto; }
    virtual Web::CSS::PreferredContrast preferred_contrast() const override { return Web::CSS::PreferredContrast::NoPreference; }
    virtual Web::CSS::PreferredMotion preferred_motion() const override { return Web::CSS::PreferredMotion::NoPreference; }
    virtual size_t screen_count() const override { return 1; }
    virtual Queue<Web::QueuedInputEvent>& input_event_queue() override { return m_input_events; }
    virtual void report_finished_handling_input_event(Web::PageId, u64, Web::EventResult) override { }
    virtual void request_frame() override { }
    virtual void request_file(Web::FileRequest) override { }
    virtual bool is_headless() const override { return true; }
    virtual NonnullOwnPtr<MediaClient::RemotePlaybackManager> create_media_playback_manager(Media::PlaybackMode) override
    {
        return MediaClient::RemotePlaybackManager::create_without_media_server();
    }
    virtual void request_navigation_start(Web::HTML::LocalNavigable& navigable, Web::NavigationTarget target,
        URL::URL const& url, Utf16String navigation_id, Optional<Web::HTML::NavigationStartRequest> request) override
    {
        if (target == Web::NavigationTarget::TopLevel && request.has_value() && request->document_resource.has<Empty>()
            && url.scheme().is_one_of("http"sv, "https"sv))
            m_pending_navigation = url.to_string();
        // 宿主接管顶层 GET 请求并创建新文档，其余请求在此结束。
        navigable.navigation_ended(navigation_id);
    }

    Optional<String> take_navigation() { return exchange(m_pending_navigation, {}); }

    virtual bool page_did_request_host_window(URL::URL const& url) override
    {
        if (!url.scheme().is_one_of("http"sv, "https"sv))
            return false;
        m_new_window_requests.enqueue(url.to_string());
        return true;
    }

    Optional<String> take_new_window_request()
    {
        if (m_new_window_requests.is_empty())
            return {};
        return m_new_window_requests.dequeue();
    }

    bool is_waiting_for_response() const { return m_navigation_fetch.ptr() != nullptr; }
    bool network_load_failed() const { return m_network_load_failed; }
    u32 http_status() const { return m_http_status; }
    u32 response_size() const { return m_response_size; }
    void set_navigation_fetch(GC::Ref<Web::Fetch::Infrastructure::FetchController> fetch) { m_navigation_fetch = fetch; }
    void finish_network_load(u32 status, size_t size, bool succeeded)
    {
        m_navigation_fetch = nullptr;
        m_network_load_failed = !succeeded;
        m_http_status = status;
        m_response_size = min(size, static_cast<size_t>(NumericLimits<u32>::max()));
    }

    void attach(GC::Ref<Web::Page> page) { m_page = page; }
    bool finished_discarding() const { return m_finished_discarding; }
    virtual void page_did_close() override { m_finished_discarding = true; }
    void discard()
    {
        m_open = false;
        if (auto fetch = exchange(m_navigation_fetch, nullptr)) {
            auto& traversable = static_cast<Web::HTML::LocalTraversableNavigable&>(*m_page->top_level_traversable());
            fetch->abort(traversable.active_document()->relevant_settings_object());
        }
        m_page->discard();
    }

private:
    virtual void visit_edges(GC::Cell::Visitor& visitor) override
    {
        Base::visit_edges(visitor);
        visitor.visit(m_page);
        visitor.visit(m_navigation_fetch);
    }

    Web::PageId m_page_id;
    Web::HTML::CrossProcessIdAllocator m_cross_process_ids;
    Web::DevicePixelRect m_screen_rect;
    NonnullRefPtr<Gfx::PaletteImpl> m_palette;
    Queue<Web::QueuedInputEvent> m_input_events;
    Optional<String> m_pending_navigation;
    Queue<String> m_new_window_requests;
    GC::Ptr<Web::Page> m_page;
    GC::Ptr<Web::Fetch::Infrastructure::FetchController> m_navigation_fetch;
    u32 m_http_status { 0 };
    u32 m_response_size { 0 };
    bool m_network_load_failed { false };
    bool m_open { true };
    bool m_finished_discarding { false };
};

GC_DEFINE_ALLOCATOR(EmbeddedPageClient);

class EmbeddedImageCodec final : public Web::Platform::ImageCodecPlugin {
    using DecodedImage = Web::Platform::DecodedImage;
    using DecodedFirstFrame = Web::Platform::DecodedFirstFrame;

    virtual ErrorOr<DecodedFirstFrame> decode_first_frame_synchronously(ReadonlyBytes bytes, Optional<Gfx::IntSize> ideal_size) override
    {
        auto decoder = TRY(Gfx::ImageDecoder::try_create_for_raw_bytes(bytes));
        if (!decoder)
            return Error::from_string_literal("Unsupported image format");
        auto frame = TRY(decoder->frame(0, ideal_size));
        frame.image->set_alpha_type_destructive(Gfx::AlphaType::Premultiplied);
        auto color_space = TRY(decoder->color_space());
        return DecodedFirstFrame { move(frame.image), move(color_space) };
    }

    virtual NonnullRefPtr<Core::Promise<DecodedImage>> decode_image(ReadonlyBytes bytes, Optional<Gfx::IntSize> ideal_size, Function<ErrorOr<void>(DecodedImage&)> on_resolved, Function<void(Error&)> on_rejected) override
    {
        auto promise = Core::Promise<DecodedImage>::construct();
        promise->on_resolution = move(on_resolved);
        promise->on_rejection = move(on_rejected);
        auto frame = decode_first_frame_synchronously(bytes, ideal_size);
        if (frame.is_error()) {
            promise->reject(frame.release_error());
            return promise;
        }
        auto first_frame = frame.release_value();
        DecodedImage image;
        image.frame_count = 1;
        image.natural_size = first_frame.bitmap->size();
        image.color_space = move(first_frame.color_space);
        image.frames.append({ move(first_frame.bitmap), 0 });
        promise->resolve(move(image));
        return promise;
    }

    virtual void stop_animation_decode(i64) override { }
    virtual u64 client_generation() const override { return 0; }
};

using PackedNodes = HashMap<String, ByteBuffer>;

void append_uint(ByteBuffer& buffer, u32 value, size_t width = sizeof(u32))
{
    for (size_t byte = 0; byte < width; ++byte)
        buffer.append(static_cast<u8>(value >> (byte * 8)));
}

bool append_text(ByteBuffer& buffer, StringView text)
{
    if (text.length() > NumericLimits<u16>::max())
        return false;
    append_uint(buffer, static_cast<u32>(text.length()), sizeof(u16));
    buffer.append(text.bytes());
    return true;
}

bool append_widget_geometry(ByteBuffer& node, StringView image, u32 sibling_index, Gfx::DoubleRect const& box, float opacity)
{
    if (image.length() > NumericLimits<u32>::max())
        return false;
    append_uint(node, static_cast<u32>(image.length()));
    node.append(image.bytes());
    append_uint(node, sibling_index);
    for (float value : { static_cast<float>(box.x()), static_cast<float>(box.y()), static_cast<float>(box.width()), static_cast<float>(box.height()), opacity })
        append_uint(node, std::bit_cast<u32>(value));
    return true;
}

String attribute(Web::DOM::Element const& element, Utf16FlyString const& name)
{
    auto value = element.get_attribute(name);
    return value.has_value() ? value->to_well_formed_utf8() : String {};
}

Gfx::DoubleRect css_rect(Web::CSSPixelRect const& rect)
{
    return { rect.x().to_double(), rect.y().to_double(), rect.width().to_double(), rect.height().to_double() };
}

StringView inline_image_payload(StringView src)
{
    for (auto const prefix : { "data:image/png;base64,"sv, "data:image/jpeg;base64,"sv }) {
        if (src.starts_with(prefix))
            return src.substring_view(prefix.length());
    }
    return {};
}

using ImagePayloads = HashMap<u64, String>;

StringView decoded_image_payload(Gfx::DecodedImageFrame const& frame, ImagePayloads const& previous, ImagePayloads& current)
{
    if (frame.size_in_bytes() > 16 * 1024 * 1024)
        return {};

    // 帧 ID 代表解码后的像素。静态图片滚动及重复绘制时复用已编码的内容。
    return current.ensure(frame.id(), [&]() -> String {
        if (auto const* payload = previous.get(frame.id()).ptr(); payload)
            return *payload;
        auto png = Gfx::PNGWriter::encode(*frame.bitmap_sharing_pixels(), { .icc_data = {}, .compression = Gfx::PNGCompression::Fast });
        if (png.is_error())
            return {};
        auto encoded = encode_base64(png.value().bytes());
        if (encoded.is_error())
            return {};
        return encoded.release_value();
    }).bytes_as_string_view();
}

Optional<ByteBuffer> pack_widget(StringView id, StringView tag, StringView parent, StringView text, u32 sibling_index,
    Web::CSS::CSSStyleProperties const& style, StringView image, Gfx::DoubleRect const& box)
{
    ByteBuffer node;
    for (auto field : { id, tag, parent, text }) {
        if (!append_text(node, field))
            return {};
    }
    for (auto const& property : { "display"_utf16_fly_string, "color"_utf16_fly_string, "background-color"_utf16_fly_string,
             "background-image"_utf16_fly_string, "overflow"_utf16_fly_string, "border-top-left-radius"_utf16_fly_string,
             "font-size"_utf16_fly_string, "font-weight"_utf16_fly_string, "z-index"_utf16_fly_string,
             "object-fit"_utf16_fly_string, "font-style"_utf16_fly_string }) {
        auto value = style.get_property_value(property).to_well_formed_utf8();
        // 位图通过后面的图片字段传递，绘制渐变保留在 CSS 字段。
        if (property == "background-image"_utf16_fly_string && !value.bytes_as_string_view().starts_with("linear-gradient"sv))
            value = {};
        if (!append_text(node, value.bytes_as_string_view()))
            return {};
    }
    auto opacity = style.get_property_value("opacity"_utf16_fly_string);
    auto alpha = parse_number<float>(opacity.utf16_view()).value_or(1.0f);
    if (!append_widget_geometry(node, image, sibling_index, box, alpha))
        return {};
    return node;
}

Optional<ByteBuffer> pack_paint_widget(StringView id, StringView tag, StringView parent, StringView text, u32 rank,
    Gfx::FloatRect const& bounds, Gfx::Color color, float radius, Gfx::Font const* font,
    StringView image = {}, StringView image_uv = {}, Optional<Gfx::Color> gradient_end = {}, float gradient_angle = 0)
{
    bool const is_clip = tag == "paint-clip"sv;
    auto const css_color = color.serialize_a_srgb_value();
    auto const css_radius = MUST(String::formatted("{}", radius));
    auto const font_size = font ? MUST(String::formatted("{}", font->pixel_size())) : String {};
    auto const font_weight = font ? MUST(String::formatted("{}", font->weight())) : String {};
    auto const gradient = gradient_end.has_value()
        ? MUST(String::formatted("linear-gradient({}deg, {}, {})", gradient_angle, css_color, gradient_end->serialize_a_srgb_value()))
        : String {};
    ByteBuffer node;
    for (auto field : { id, tag, parent, text, "block"sv,
             font ? css_color.bytes_as_string_view() : ""sv,
             !font && !is_clip && image.is_empty() ? css_color.bytes_as_string_view() : ""sv,
             gradient.bytes_as_string_view(), is_clip ? "hidden"sv : ""sv, css_radius.bytes_as_string_view(),
             font_size.bytes_as_string_view(), font_weight.bytes_as_string_view(), ""sv, image_uv,
             font && font->slope() ? "italic"sv : "normal"sv }) {
        if (!append_text(node, field))
            return {};
    }
    auto opacity = image.is_empty() ? 1.0f : color.alpha() / 255.0f;
    if (!append_widget_geometry(node, image, rank, bounds.to_type<double>(), opacity))
        return {};
    return node;
}

Optional<ByteBuffer> pack_node(Web::DOM::Element& element, Web::HTML::Window& window, String const& id, String const& parent, u32 sibling_index)
{
    auto const tag = element.local_name().to_utf16_string().to_well_formed_utf8();
    auto const text = element.has_attribute("data-text"_utf16_fly_string) ? element.descendant_text_content().to_well_formed_utf8() : String {};
    auto const style = window.get_computed_style(element, {});
    auto const src = attribute(element, "src"_utf16_fly_string);
    return pack_widget(id, tag, parent, text, sibling_index, *style, inline_image_payload(src), css_rect(element.get_bounding_client_rect()));
}

}

struct Embeetle_Page {
    AK_ALLOC_WITH_KMALLOC;

    Embeetle_Page(GC::Ref<EmbeddedPageClient> page_client, Embeetle_BatchCallback batch_callback, void* batch_context, u32 page_id)
        : client(page_client)
        , callback(batch_callback)
        , context(batch_context)
        , id(page_id)
    {
    }

    GC::Root<EmbeddedPageClient> client;
    Embeetle_BatchCallback callback;
    void* context;
    u32 id;
    u64 version { 0 };
    bool awaiting_frame_ack { false };
    bool needs_full_snapshot { true };
    bool remote_preview { false };
    PackedNodes previous_nodes;
    ImagePayloads previous_images;

    bool publish(bool require_ack = false);
};

bool Embeetle_Page::publish(bool require_ack)
{
    if (awaiting_frame_ack || !callback || client->is_waiting_for_response() || client->network_load_failed())
        return true;
    auto& traversable = static_cast<Web::HTML::LocalTraversableNavigable&>(*client->page().top_level_traversable());
    auto document = traversable.active_document();
    // HTML 解析结束后即可发布，慢图片和子框架只应延迟 load 事件。
    if (!document || !document->window()
        || (remote_preview && (document->readiness() == Web::HTML::DocumentReadyState::Loading || document->is_render_blocked())))
        return true;

    PackedNodes current_nodes;
    ImagePayloads current_images;
    HashMap<String, u32> siblings;
    ByteBuffer upserts;
    u32 upsert_count = 0;
    u32 position = 0;
    auto const viewport_size = traversable.viewport_size();
    Gfx::DoubleRect viewport { 0, 0, viewport_size.width().to_double(), viewport_size.height().to_double() };
    auto stage_widget = [&](String id, ByteBuffer data) {
        auto previous = previous_nodes.find(id);
        if (needs_full_snapshot || previous == previous_nodes.end() || previous->value != data) {
            upserts.append(data.bytes());
            ++upsert_count;
        }
        current_nodes.set(move(id), move(data));
    };
    if (remote_preview) {
        HashMap<u64, u32> per_owner;
        bool valid = true;
        auto recorded = Web::Painting::visit_host_paint_primitives(*document, [&](Web::Painting::HostPaintPrimitive const& primitive) {
            auto ordinal = per_owner.ensure(primitive.owner_id)++;
            auto rank = position++;
            auto visible = primitive.bounds;
            if (primitive.clip.has_value())
                visible.intersect(*primitive.clip);
            if (visible.is_empty() || !visible.to_type<double>().intersects(viewport))
                return;
            StringView image;
            String uv;
            if (primitive.image) {
                image = decoded_image_payload(*primitive.image, previous_images, current_images);
                if (image.is_empty())
                    return;
                if (primitive.image_source.has_value()) {
                    auto const& source = *primitive.image_source;
                    auto width = static_cast<float>(primitive.image->width());
                    auto height = static_cast<float>(primitive.image->height());
                    uv = MUST(String::formatted("uv:{},{},{},{}", source.x() / width,
                        1.0f - source.bottom() / height, source.width() / width, source.height() / height));
                }
            }
            auto id = MUST(String::formatted("paint-{}-{}", primitive.owner_id, ordinal));
            String parent;
            if (primitive.clip.has_value()) {
                parent = MUST(String::formatted("{}-clip", id));
                auto mask = pack_paint_widget(parent, "paint-clip"sv, {}, {}, rank, *primitive.clip, {}, 0, nullptr);
                if (!mask.has_value()) {
                    valid = false;
                    return;
                }
                stage_widget(parent, mask.release_value());
            }
            auto tag = primitive.font ? "text-line"sv : primitive.image ? "img"sv : "paint-rect"sv;
            auto widget = pack_paint_widget(id, tag, parent, primitive.text, rank, primitive.bounds,
                primitive.color, primitive.radius, primitive.font, image, uv, primitive.gradient_end, primitive.gradient_angle);
            if (!widget.has_value()) {
                valid = false;
                return;
            }
            stage_widget(move(id), widget.release_value());
        });
        if (!valid)
            return false;
        if (!recorded)
            return true;
    }
    for (GC::Ptr<Web::DOM::Node> node = remote_preview ? nullptr : document->first_child(); node; node = node->next_in_pre_order()) {
        if (!node->is_element())
            continue;
        auto& element = static_cast<Web::DOM::Element&>(*node);
        auto id = attribute(element, "data-node"_utf16_fly_string);
        if (id.is_empty() || current_nodes.contains(id))
            continue;

        String parent;
        for (auto ancestor = element.parent_element(); ancestor; ancestor = ancestor->parent_element()) {
            parent = attribute(*ancestor, "data-node"_utf16_fly_string);
            if (!parent.is_empty())
                break;
        }
        auto packed = pack_node(element, *document->window(), id, parent, siblings.ensure(parent)++);
        if (!packed.has_value())
            return false;
        stage_widget(move(id), packed.release_value());
    }

    ByteBuffer removals;
    u32 removal_count = 0;
    if (!needs_full_snapshot) {
        for (auto const& previous : previous_nodes) {
            if (!current_nodes.contains(previous.key)) {
                if (!append_text(removals, previous.key.bytes_as_string_view()))
                    return false;
                ++removal_count;
            }
        }
    }
    if (!needs_full_snapshot && upsert_count == 0 && removal_count == 0)
        return true;

    ByteBuffer batch;
    append_uint(batch, upsert_count);
    batch.append(upserts.bytes());
    append_uint(batch, removal_count);
    batch.append(removals.bytes());
    if (batch.size() > NumericLimits<u32>::max())
        return false;

    auto base = needs_full_snapshot ? 0 : version;
    needs_full_snapshot = false;
    previous_nodes = move(current_nodes);
    previous_images = move(current_images);
    awaiting_frame_ack = require_ack;
    callback(context, id, base, ++version, batch.data(), static_cast<u32>(batch.size()));
    return true;
}

namespace {

struct Runtime {
    NonnullOwnPtr<Core::EventLoop> event_loop;
    std::thread::id owner { std::this_thread::get_id() };
    HashMap<Embeetle_Page*, NonnullOwnPtr<Embeetle_Page>> pages {};
    Vector<GC::Root<EmbeddedPageClient>> closing_pages {};
    Embeetle::InProcessStorage storage {};
    u64 next_namespace_id { 1 };
    bool busy { false };
    bool frame_requested { false };
    bool frame_in_progress { false };
};

Runtime* runtime;
bool runtime_was_shut_down;
std::mutex event_loop_wake_mutex;
Core::EventLoop* wakeable_event_loop;

bool can_use_runtime()
{
    return runtime && runtime->owner == std::this_thread::get_id() && !runtime->busy;
}

bool advance_requested_frame()
{
    auto& html_loop = Web::HTML::main_thread_event_loop();
    if (html_loop.rendering_task_queued_or_running() || html_loop.has_rendering_update_in_flight())
        return true;

    // 先交付已完成的更新，再安排下一次机会。持续请求新帧也不会饿死当前增量。
    bool success = true;
    if (exchange(runtime->frame_in_progress, false)) {
        for (auto const& entry : runtime->pages)
            success = entry.value->publish(true) && success;
    }
    if (exchange(runtime->frame_requested, false) && !runtime->pages.is_empty())
        runtime->frame_in_progress = html_loop.rendering_opportunity(Web::HighResolutionTime::unsafe_shared_current_time(), Web::HTML::EventLoop::RenderingOpportunitySource::Manual);
    return success;
}

void discard_page(Embeetle_Page& page)
{
    page.client->discard();
    if (!page.client->finished_discarding())
        runtime->closing_pages.append(GC::Root { *page.client });
    else
        runtime->storage.discard_session(page.client->id());
}

void forget_finished_pages()
{
    runtime->closing_pages.remove_all_matching([](auto const& page) {
        if (!page->finished_discarding())
            return false;
        runtime->storage.discard_session(page->id());
        return true;
    });
}

GC::Ptr<EmbeddedPageClient> create_page_client(u32 width, u32 height)
{
    if (!can_use_runtime() || !width || !height || width > 32767 || height > 32767)
        return {};
    auto palette_buffer = Core::AnonymousBuffer::create_with_size(sizeof(Gfx::SystemTheme));
    if (palette_buffer.is_error())
        return {};
    auto client = GC::Heap::the().allocate<EmbeddedPageClient>(runtime->next_namespace_id++, width, height, Gfx::PaletteImpl::create_with_anonymous_buffer(palette_buffer.value()));
    GC::Root client_root { client };
    auto page = Web::Page::create(*client);
    client->attach(page);
    page->set_system_visibility_state(Web::HTML::VisibilityState::Visible);
    auto traversable = Web::HTML::LocalTraversableNavigable::create_a_new_top_level_traversable(page, nullptr);
    page->set_top_level_traversable(traversable);
    traversable->set_viewport_size({ Web::CSSPixels { static_cast<int>(width) }, Web::CSSPixels { static_cast<int>(height) } });
    return client;
}

Embeetle_Page* register_page(GC::Ref<EmbeddedPageClient> client, Embeetle_BatchCallback callback, void* context, u32 id)
{
    auto state = make<Embeetle_Page>(client, callback, context, id);
    auto* handle = state.ptr();
    runtime->pages.set(handle, move(state));
    return handle;
}

bool parse_html_response(EmbeddedPageClient& client, URL::URL const& url, Optional<Web::MimeSniff::MimeType> mime_type, StringView csp, ReadonlyBytes html)
{
    if (!mime_type.has_value() || mime_type->essence() != "text/html"sv)
        return false;
    auto& traversable = static_cast<Web::HTML::LocalTraversableNavigable&>(*client.page().top_level_traversable());
    auto document = traversable.active_document();
    document->remove_all_children();
    document->set_is_initial_about_blank(false);
    document->set_url(url);
    document->set_origin(url.origin());
    if (!csp.is_empty()) {
        auto policies = Web::HTML::PolicyContainer::create();
        using Policy = Web::ContentSecurityPolicy::Policy;
        for (auto const token : csp.split_view(',')) {
            auto policy = Policy::parse_a_serialized_csp(ByteString { token }, Policy::Source::Header, Policy::Disposition::Enforce);
            policy->set_self_origin(url.origin());
            policies->csp_list.enforce_policy(move(policy));
        }
        auto flags = document->active_sandboxing_flag_set() | policies->csp_list.csp_derived_sandboxing_flags();
        document->set_active_sandboxing_flag_set(flags);
        if (has_flag(flags, Web::HTML::SandboxingFlagSet::SandboxedOrigin))
            document->set_origin(URL::Origin::create_opaque());
        document->set_policy_container(move(policies));
    }
    traversable.active_session_history_entry()->set_url(url);
    traversable.active_session_history_entry()->document_state()->set_origin(document->origin());
    document->update_readiness(Web::HTML::DocumentReadyState::Loading);
    auto parser = Web::HTML::HTMLParser::create_with_uncertain_encoding(*document, html, move(mime_type));
    parser->run(url);
    return true;
}

}

int32_t EMBEETLE_CALL Embeetle_InitializeWithFont(char const* resource_directory, uint32_t length, Embeetle_FontMetricsCallback font_metrics, void* font_context)
{
    if (!font_metrics)
        return 0;
    if (runtime)
        return can_use_runtime();
    if (runtime_was_shut_down || !resource_directory || !length)
        return 0;
    auto path = String::from_utf8(StringView { resource_directory, length });
    if (path.is_error())
        return 0;

#ifdef EMBEETLE_PACK_ANDROID_ICU_DATA
    if (!Embeetle::initialize_packed_icu_data()) {
        warnln("Embeetle: Unable to unpack ICU data");
        return 0;
    }
#endif

    auto event_loop = make<Core::EventLoop>();
    auto network = Embeetle::create_network_loader();
    if (network.is_error()) {
        warnln("Embeetle: {}", network.error());
        return 0;
    }
    Core::ResourceImplementation::install(make<Core::ResourceImplementationFile>(path.release_value()));
    Web::Platform::EventLoopPlugin::install(*new Web::Platform::EventLoopPlugin);
    Web::Bindings::initialize_embedded_agent();
    auto& agent = Web::HTML::surrounding_agent();
    agent.fetch_executor = Web::Fetch::Fetching::create_inline_fetch_executor(agent.network_activity_observers);
    Web::ResourceLoader::initialize(GC::Heap::the());
    Web::ResourceLoader::the().set_in_process_network_loader(network.release_value());
    auto& font_provider = Gfx::FontDatabase::the().install_system_font_provider(Embeetle::create_host_font_provider(font_metrics, font_context));
    Web::Platform::FontPlugin::install(*new Web::Platform::FontPlugin(false, &font_provider, false));
    Web::Platform::ImageCodecPlugin::install(*new EmbeddedImageCodec);

    runtime = new Runtime { .event_loop = move(event_loop) };
    {
        std::lock_guard lock { event_loop_wake_mutex };
        wakeable_event_loop = runtime->event_loop.ptr();
    }
    Web::StorageAPI::set_storage_area_mirror_client(&runtime->storage);
    return 1;
}

Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePage(uint32_t id, uint32_t width, uint32_t height, char const* html, uint32_t length, Embeetle_BatchCallback callback, void* context)
{
    if (!html || !callback)
        return nullptr;
    auto source = Utf16String::from_well_formed_utf8(StringView { html, length });
    if (!source.has_value())
        return nullptr;
    auto client = create_page_client(width, height);
    if (!client)
        return nullptr;
    GC::Root client_root { *client };
    auto document = static_cast<Web::HTML::LocalTraversableNavigable&>(*client->page().top_level_traversable()).active_document();
    bool loaded;
    {
        // document.open() 从当前脚本入口获取来源。宿主调用需要先进入该页面的执行上下文。
        Web::HTML::TemporaryExecutionContext execution_context(document->relevant_settings_object());
        loaded = !document->open().is_exception() && !document->write(source->utf16_view()).is_exception() && !document->close().is_exception();
    }
    if (!loaded) {
        client->discard();
        return nullptr;
    }

    return register_page(*client, callback, context, id);
}

Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePageFromResponse(uint32_t id, uint32_t width, uint32_t height, char const* url, uint32_t url_length, char const* content_type, uint32_t content_type_length, char const* csp, uint32_t csp_length, uint8_t const* html, uint32_t length, Embeetle_BatchCallback callback, void* context)
{
    if (!url || !content_type || !html || !length || !callback)
        return nullptr;
    auto parsed_url = URL::Parser::basic_parse(StringView { url, url_length });
    auto mime_type = Web::MimeSniff::MimeType::parse(StringView { content_type, content_type_length });
    if (!parsed_url.has_value() || !parsed_url->scheme().is_one_of("http"sv, "https"sv) || !mime_type.has_value() || mime_type->essence() != "text/html"sv)
        return nullptr;
    auto client = create_page_client(width, height);
    if (!client)
        return nullptr;
    GC::Root client_root { *client };
    if (!parse_html_response(*client, *parsed_url, move(mime_type), csp ? StringView { csp, csp_length } : StringView {}, { html, length })) {
        client->discard();
        return nullptr;
    }
    auto* page = register_page(*client, callback, context, id);
    page->remote_preview = true;
    return page;
}

Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePageFromUrl(uint32_t id, uint32_t width, uint32_t height, char const* url, uint32_t url_length, Embeetle_BatchCallback callback, void* context)
{
    if (!can_use_runtime() || !url || !callback)
        return nullptr;
    auto parsed_url = URL::Parser::basic_parse(StringView { url, url_length });
    if (!parsed_url.has_value() || !parsed_url->scheme().is_one_of("http"sv, "https"sv))
        return nullptr;
    auto client = create_page_client(width, height);
    if (!client)
        return nullptr;
    auto* page = register_page(*client, callback, context, id);
    page->remote_preview = true;

    auto document = static_cast<Web::HTML::LocalTraversableNavigable&>(*client->page().top_level_traversable()).active_document();
    auto& settings = document->relevant_settings_object();
    using Request = Web::Fetch::Infrastructure::Request;
    using Algorithms = Web::Fetch::Infrastructure::FetchAlgorithms;
    auto request = Request::create();
    request->set_url(parsed_url.release_value());
    request->set_destination(Request::Destination::Document);
    request->set_mode(Request::Mode::Navigate);
    request->set_credentials_mode(Request::CredentialsMode::Include);
    request->set_client(settings.address());
    Algorithms::Input algorithms { Web::Fetch::Engine::BodyIntent::ConsumeForCallback };
    algorithms.process_response_consume_body = GC::create_function(document->heap(), GC::captures(*client),
        [](EmbeddedPageClient& page_client, GC::Ref<Web::Fetch::Infrastructure::ResponseView> response, Algorithms::BodyBytes bytes) {
            if (!page_client.is_connection_open())
                return;
            auto final_url = response->url();
            auto status = response->status();
            auto const* body = bytes.get_pointer<Core::ImmutableBytes>();
            auto type = response->header_list()->get("Content-Type"sv);
            auto csp = response->header_list()->get("Content-Security-Policy"sv);
            bool loaded = final_url.has_value() && body && type.has_value()
                && parse_html_response(page_client, *final_url, Web::MimeSniff::MimeType::parse(*type), csp.value_or({}), body->bytes());
            page_client.finish_network_load(status, body ? body->bytes().size() : 0, loaded);
        });
    client->set_navigation_fetch(Web::Fetch::Fetching::fetch(settings, *request, Algorithms::create(move(algorithms))));
    return page;
}

int32_t EMBEETLE_CALL Embeetle_GetHttpResponse(Embeetle_Page* page, uint32_t* status_code, uint32_t* body_size)
{
    if (!can_use_runtime() || !runtime->pages.contains(page) || !status_code || !body_size)
        return -1;
    *status_code = page->client->http_status();
    *body_size = page->client->response_size();
    if (page->client->network_load_failed())
        return -1;
    return *status_code ? 1 : 0;
}

int32_t EMBEETLE_CALL Embeetle_GetParsedDocument(Embeetle_Page* page, Embeetle_DocumentCallback callback, void* context)
{
    if (!can_use_runtime() || !runtime->pages.contains(page) || !callback)
        return -1;
    if (page->client->network_load_failed())
        return -1;
    if (page->client->is_waiting_for_response())
        return 0;
    auto document = static_cast<Web::HTML::LocalTraversableNavigable&>(*page->client->page().top_level_traversable()).active_document();
    if (!document || document->readiness() == Web::HTML::DocumentReadyState::Loading)
        return 0;
    auto url = document->url().to_string();
    auto title = document->title().to_well_formed_utf8();
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    callback(context, url.bytes_as_string_view().characters_without_null_termination(), url.bytes_as_string_view().length(),
        title.bytes_as_string_view().characters_without_null_termination(), title.bytes_as_string_view().length());
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_SendPointer(Embeetle_Page* page, uint32_t event, int32_t x, int32_t y, float wheel_x, float wheel_y)
{
    if (!can_use_runtime() || !runtime->pages.contains(page) || !page->remote_preview)
        return 0;
    auto& web_page = page->client->page();
    Web::DevicePixelPoint position { x, y };
    auto const primary = Web::UIEvents::MouseButton::Primary;
    auto const none = Web::UIEvents::MouseButton::None;
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    switch (event) {
    case Embeetle_PointerDown:
        web_page.handle_mousedown(position, position, primary, primary, 0, 1);
        return 1;
    case Embeetle_PointerUp:
        web_page.handle_mouseup(position, position, primary, none, 0);
        return 1;
    case Embeetle_PointerCancel:
        web_page.handle_mousecancel();
        return 1;
    case Embeetle_PointerWheel: {
        if (!std::isfinite(wheel_x) || !std::isfinite(wheel_y))
            return 0;
        auto const precision = Web::WheelDeltaPrecision::Discrete;
        auto result = web_page.handle_mousewheel(position, position, none, none, 0, wheel_x, wheel_y,
            Web::wheel_tick_120ths_from_pixel_delta(wheel_x, precision), Web::wheel_tick_120ths_from_pixel_delta(wheel_y, precision));
        auto traversable = web_page.local_traversable();
        // 嵌入页没有 compositor，只有页面接受滚轮的默认行为后才滚动视口。
        if (result == Web::EventResult::Accepted && !traversable->has_compositor_context()) {
            Web::CSSPixelPoint delta { Web::CSSPixels::nearest_value_for(wheel_x), Web::CSSPixels::nearest_value_for(wheel_y) };
            traversable->scroll_viewport_by_delta(delta, Web::Bindings::ScrollBehavior::Instant, Web::Painting::ScrollKind::Relative);
        }
        return 1;
    }
    default:
        return 0;
    }
}

int32_t EMBEETLE_CALL Embeetle_TakeNavigation(Embeetle_Page* page, Embeetle_UrlCallback callback, void* context)
{
    if (!can_use_runtime() || !runtime->pages.contains(page) || !callback)
        return 0;
    auto url = page->client->take_navigation();
    if (!url.has_value())
        return 0;
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    callback(context, url->bytes_as_string_view().characters_without_null_termination(), url->bytes_as_string_view().length());
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_TakeNewWindowRequest(Embeetle_Page* page, Embeetle_UrlCallback callback, void* context)
{
    if (!can_use_runtime() || !runtime->pages.contains(page))
        return 0;
    auto url = page->client->take_new_window_request();
    if (!url.has_value())
        return 0;
    if (callback) {
        runtime->busy = true;
        ScopeGuard clear_busy = [] { runtime->busy = false; };
        auto bytes = url->bytes_as_string_view();
        callback(context, bytes.characters_without_null_termination(), bytes.length());
    }
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_Tick(void)
{
    if (!can_use_runtime())
        return 0;
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    auto& loop = Core::EventLoop::current();
    loop.pump(Core::EventLoop::WaitMode::PollForEvents);
    forget_finished_pages();
    auto& html_loop = Web::HTML::main_thread_event_loop();
    if (!runtime->pages.is_empty())
        html_loop.rendering_opportunity(Web::HighResolutionTime::unsafe_shared_current_time(), Web::HTML::EventLoop::RenderingOpportunitySource::Manual);
    loop.pump(Core::EventLoop::WaitMode::PollForEvents);

    bool success = true;
    if (!html_loop.rendering_task_queued_or_running()) {
        for (auto const& entry : runtime->pages)
            success = entry.value->publish() && success;
    }
    return success;
}

int32_t EMBEETLE_CALL Embeetle_PumpEvents(int32_t wait)
{
    if (!can_use_runtime())
        return 0;
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    if (!advance_requested_frame())
        return 0;
    runtime->event_loop->pump(wait ? Core::EventLoop::WaitMode::WaitForEvents : Core::EventLoop::WaitMode::PollForEvents);
    forget_finished_pages();
    return advance_requested_frame();
}

void EMBEETLE_CALL Embeetle_WakeEvents(void)
{
    std::lock_guard lock { event_loop_wake_mutex };
    if (wakeable_event_loop)
        wakeable_event_loop->wake();
}

int32_t EMBEETLE_CALL Embeetle_RequestFrame(void)
{
    if (!can_use_runtime())
        return 0;
    runtime->frame_requested = true;
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_AcknowledgeFrame(Embeetle_Page* page, uint64_t version)
{
    if (!can_use_runtime() || !runtime->pages.contains(page) || !page->awaiting_frame_ack || page->version != version)
        return 0;
    page->awaiting_frame_ack = false;
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_RequestFullSnapshot(Embeetle_Page* page)
{
    if (!can_use_runtime() || !runtime->pages.contains(page))
        return 0;
    page->needs_full_snapshot = true;
    page->awaiting_frame_ack = false;
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_ClosePage(Embeetle_Page* page)
{
    if (!can_use_runtime() || !runtime->pages.contains(page))
        return 0;
    discard_page(*page);
    runtime->pages.remove(page);
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_CloseAllPages(void)
{
    if (!can_use_runtime())
        return 0;
    for (auto const& entry : runtime->pages)
        discard_page(*entry.value);
    runtime->pages.clear();
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_Shutdown(void)
{
    if (!can_use_runtime() || !runtime->pages.is_empty() || Web::Bindings::worker_agent_count())
        return 0;

    runtime->busy = true;
    // Page::discard 会排队销毁文档。清理 Agent 前先等 page_did_close 通知。
    for (size_t attempt = 0; attempt < 4096 && !runtime->closing_pages.is_empty(); ++attempt) {
        Web::HTML::main_thread_event_loop().process();
        runtime->event_loop->pump(Core::EventLoop::WaitMode::PollForEvents);
        forget_finished_pages();
    }
    if (!runtime->closing_pages.is_empty()) {
        runtime->busy = false;
        return 0;
    }

    Web::Bindings::shut_down_embedded_agent();
    Web::StorageAPI::set_storage_area_mirror_client(nullptr);
    Core::ResourceImplementation::install({});
    {
        std::lock_guard lock { event_loop_wake_mutex };
        wakeable_event_loop = nullptr;
    }
    delete exchange(runtime, nullptr);
    runtime_was_shut_down = true;
    return 1;
}

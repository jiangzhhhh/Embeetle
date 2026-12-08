#include "Embeetle.h"
#include <AK/ByteBuffer.h>
#include <AK/HashMap.h>
#include <AK/ScopeGuard.h>
#include <AK/StringConversions.h>
#include <AK/Utf16String.h>
#include <LibCore/AnonymousBuffer.h>
#include <LibCore/EventLoop.h>
#include <LibCore/ResourceImplementationFile.h>
#include <LibGC/Heap.h>
#include <LibGC/Root.h>
#include <LibGfx/Bitmap.h>
#include <LibGfx/ImageFormats/ImageDecoder.h>
#include <LibGfx/Palette.h>
#include <LibGfx/SystemTheme.h>
#include <LibIPC/TransportHandle.h>
#include <LibWeb/Bindings/MainThreadVM.h>
#include <LibWeb/CSS/CSSStyleProperties.h>
#include <LibWeb/DOM/Document.h>
#include <LibWeb/DOM/Element.h>
#include <LibWeb/Fetch/Fetching/Fetching.h>
#include <LibWeb/HTML/EventLoop/EventLoop.h>
#include <LibWeb/HTML/LocalTraversableNavigable.h>
#include <LibWeb/HTML/Scripting/Agent.h>
#include <LibWeb/HTML/Scripting/TemporaryExecutionContext.h>
#include <LibWeb/HTML/Window.h>
#include <LibWeb/Loader/ResourceLoader.h>
#include <LibWeb/Page/Page.h>
#include <LibWeb/Platform/EventLoopPlugin.h>
#include <LibWeb/Platform/FontPlugin.h>
#include <LibWeb/Platform/ImageCodecPlugin.h>
#include <LibWebCommon/HighResolutionTime/Clocks.h>
#include <bit>
#include <thread>

namespace {

class EmbeddedPageClient final : public Web::PageClient {
    GC_CELL(EmbeddedPageClient, Web::PageClient);
    GC_DECLARE_ALLOCATOR(EmbeddedPageClient);

public:
    EmbeddedPageClient(u32 page_id, u64 namespace_id, u32 width, u32 height, NonnullRefPtr<Gfx::PaletteImpl> palette)
        : m_page_id(page_id)
        , m_cross_process_ids { .namespace_id = namespace_id }
        , m_screen_rect { 0, 0, static_cast<int>(width), static_cast<int>(height) }
        , m_palette(move(palette))
    {
    }

    virtual Web::PageId id() const override { return Web::PageId { m_page_id }; }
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

    void attach(GC::Ref<Web::Page> page) { m_page = page; }
    void discard()
    {
        m_open = false;
        m_page->discard();
    }

private:
    virtual void visit_edges(GC::Cell::Visitor& visitor) override
    {
        Base::visit_edges(visitor);
        visitor.visit(m_page);
    }

    u32 m_page_id;
    Web::HTML::CrossProcessIdAllocator m_cross_process_ids;
    Web::DevicePixelRect m_screen_rect;
    NonnullRefPtr<Gfx::PaletteImpl> m_palette;
    Queue<Web::QueuedInputEvent> m_input_events;
    GC::Ptr<Web::Page> m_page;
    bool m_open { true };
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
    virtual void connect_frame_client(IPC::TransportHandle) override { }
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

String attribute(Web::DOM::Element const& element, Utf16FlyString const& name)
{
    auto value = element.get_attribute(name);
    return value.has_value() ? value->to_well_formed_utf8() : String {};
}

Optional<ByteBuffer> pack_node(Web::DOM::Element& element, Web::HTML::Window& window, String const& id, String const& parent, u32 sibling_index)
{
    auto const tag = element.local_name().to_utf16_string().to_well_formed_utf8();
    auto const text = element.has_attribute("data-text"_utf16_fly_string) ? element.descendant_text_content().to_well_formed_utf8() : String {};
    auto const style = window.get_computed_style(element, {});
    ByteBuffer node;
    for (auto const* field : { &id, &tag, &parent, &text }) {
        if (!append_text(node, field->bytes_as_string_view()))
            return {};
    }
    for (auto const& property : { "display"_utf16_fly_string, "color"_utf16_fly_string, "background-color"_utf16_fly_string,
             "background-image"_utf16_fly_string, "overflow"_utf16_fly_string, "border-top-left-radius"_utf16_fly_string,
             "font-size"_utf16_fly_string, "font-weight"_utf16_fly_string, "z-index"_utf16_fly_string }) {
        auto value = style->get_property_value(property).to_well_formed_utf8();
        if (!append_text(node, value.bytes_as_string_view()))
            return {};
    }
    auto src = attribute(element, "src"_utf16_fly_string);
    auto image = src.bytes_as_string_view();
    auto png_prefix = "data:image/png;base64,"sv;
    if (!append_text(node, image.starts_with(png_prefix) ? image.substring_view(png_prefix.length()) : StringView {}))
        return {};

    append_uint(node, sibling_index);
    auto box = element.get_bounding_client_rect();
    auto opacity = style->get_property_value("opacity"_utf16_fly_string);
    auto alpha = parse_number<float>(opacity.utf16_view()).value_or(1.0f);
    for (float value : { box.x().to_float(), box.y().to_float(), box.width().to_float(), box.height().to_float(), alpha })
        append_uint(node, std::bit_cast<u32>(value));
    return node;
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
    bool needs_full_snapshot { true };
    PackedNodes previous_nodes;

    bool publish();
};

bool Embeetle_Page::publish()
{
    auto& traversable = static_cast<Web::HTML::LocalTraversableNavigable&>(*client->page().top_level_traversable());
    auto document = traversable.active_document();
    if (!document || !document->window())
        return true;

    PackedNodes current_nodes;
    HashMap<String, u32> siblings;
    ByteBuffer upserts;
    u32 upsert_count = 0;
    for (GC::Ptr<Web::DOM::Node> node = document->first_child(); node; node = node->next_in_pre_order()) {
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
        auto previous = previous_nodes.find(id);
        if (needs_full_snapshot || previous == previous_nodes.end() || previous->value != *packed) {
            upserts.append(packed->bytes());
            ++upsert_count;
        }
        current_nodes.set(move(id), packed.release_value());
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
    callback(context, id, base, ++version, batch.data(), static_cast<u32>(batch.size()));
    return true;
}

namespace {

struct Runtime {
    std::thread::id owner { std::this_thread::get_id() };
    HashMap<Embeetle_Page*, NonnullOwnPtr<Embeetle_Page>> pages;
    u64 next_namespace_id { 1 };
    bool busy { false };
};

// Ladybird 的主线程 agent 在进程内复用。Unity 停止 Play 时只销毁页面。
Runtime* runtime;

bool can_use_runtime()
{
    return runtime && runtime->owner == std::this_thread::get_id() && !runtime->busy;
}

}

int32_t EMBEETLE_CALL Embeetle_Initialize(char const* resource_directory, uint32_t length)
{
    if (runtime)
        return can_use_runtime();
    if (!resource_directory || !length)
        return 0;
    auto path = String::from_utf8(StringView { resource_directory, length });
    if (path.is_error())
        return 0;

    Core::EventLoop::initialize_for_current_thread();
    Core::ResourceImplementation::install(make<Core::ResourceImplementationFile>(path.release_value()));
    Web::Platform::EventLoopPlugin::install(*new Web::Platform::EventLoopPlugin);
    Web::Bindings::initialize_agent(Web::HTML::AgentType::SimilarOriginWindow);
    auto& agent = Web::HTML::surrounding_agent();
    agent.fetch_executor = Web::Fetch::Fetching::create_inline_fetch_executor(agent.network_activity_observers);
    Web::ResourceLoader::initialize(GC::Heap::the());
    Web::Platform::FontPlugin::install(*new Web::Platform::FontPlugin(false));
    Web::Platform::ImageCodecPlugin::install(*new EmbeddedImageCodec);

    runtime = new Runtime;
    return 1;
}

Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePage(uint32_t id, uint32_t width, uint32_t height, char const* html, uint32_t length, Embeetle_BatchCallback callback, void* context)
{
    if (!can_use_runtime() || !html || !callback || !width || !height || width > 32767 || height > 32767)
        return nullptr;
    auto source = Utf16String::from_well_formed_utf8(StringView { html, length });
    if (!source.has_value())
        return nullptr;
    auto palette_buffer = Core::AnonymousBuffer::create_with_size(sizeof(Gfx::SystemTheme));
    if (palette_buffer.is_error())
        return nullptr;
    auto client = GC::Heap::the().allocate<EmbeddedPageClient>(id, runtime->next_namespace_id++, width, height, Gfx::PaletteImpl::create_with_anonymous_buffer(palette_buffer.value()));
    GC::Root client_root { client };
    auto page = Web::Page::create(*client);
    client->attach(page);
    page->set_system_visibility_state(Web::HTML::VisibilityState::Visible);
    auto traversable = Web::HTML::LocalTraversableNavigable::create_a_new_top_level_traversable(page, nullptr);
    page->set_top_level_traversable(traversable);
    traversable->set_viewport_size({ Web::CSSPixels { static_cast<int>(width) }, Web::CSSPixels { static_cast<int>(height) } });

    auto document = traversable->active_document();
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

    auto state = make<Embeetle_Page>(client, callback, context, id);
    auto* handle = state.ptr();
    runtime->pages.set(handle, move(state));
    return handle;
}

int32_t EMBEETLE_CALL Embeetle_Tick(void)
{
    if (!can_use_runtime())
        return 0;
    runtime->busy = true;
    ScopeGuard clear_busy = [] { runtime->busy = false; };
    auto& loop = Core::EventLoop::current();
    loop.pump(Core::EventLoop::WaitMode::PollForEvents);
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

int32_t EMBEETLE_CALL Embeetle_RequestFullSnapshot(Embeetle_Page* page)
{
    if (!can_use_runtime() || !runtime->pages.contains(page))
        return 0;
    page->needs_full_snapshot = true;
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_ClosePage(Embeetle_Page* page)
{
    if (!can_use_runtime() || !runtime->pages.contains(page))
        return 0;
    page->client->discard();
    runtime->pages.remove(page);
    return 1;
}

int32_t EMBEETLE_CALL Embeetle_CloseAllPages(void)
{
    if (!can_use_runtime())
        return 0;
    for (auto const& entry : runtime->pages)
        entry.value->client->discard();
    runtime->pages.clear();
    return 1;
}

#include "HostFont.h"

#include <AK/HashMap.h>
#include <AK/Math.h>
#include <AK/Mutex.h>
#include <AK/Vector.h>
#include <LibGfx/Font/Font.h>
#include <harfbuzz/hb.h>

namespace Embeetle {

namespace {

// 字形编号仅在此字体内部有效，表示 Unicode 码点加一。零保留给缺失字形。
struct FontInstance {
    FontInstance(Embeetle_FontMetricsCallback callback, void* context, float pixel_size, u32 style)
        : callback(callback)
        , context(context)
        , pixel_size(pixel_size)
        , style(style)
    {
    }

    Optional<Embeetle_FontMetrics> query(u32 code_point)
    {
        MutexLocker locker(mutex);
        if (auto entry = cache.get(code_point); entry.has_value())
            return entry.value();
        Embeetle_FontMetrics metrics {};
        Optional<Embeetle_FontMetrics> result;
        if (callback(context, code_point, pixel_size, style, &metrics) == 1)
            result = metrics;
        if (cache.size() < 4096)
            cache.set(code_point, result);
        return result;
    }

    Embeetle_FontMetricsCallback callback;
    void* context;
    float pixel_size;
    u32 style;
    Mutex mutex;
    HashMap<u32, Optional<Embeetle_FontMetrics>> cache;
};

hb_position_t position(float pixels)
{
    if (!__builtin_isfinite(pixels))
        return 0;
    return static_cast<hb_position_t>(AK::round(clamp(pixels * Gfx::text_shaping_resolution, -1.0e9f, 1.0e9f)));
}

class HostTypeface final : public Gfx::Typeface {
public:
    HostTypeface(u32 style, Embeetle_FontMetricsCallback callback, void* context)
        : Typeface(Gfx::FaceDescription::for_host_font("Unity UI"_utf16_fly_string,
              { .weight = static_cast<u16>((style & 1) ? 700 : 400), .slope = static_cast<u8>((style & 2) ? 1 : 0) }))
        , m_callback(callback)
        , m_context(context)
        , m_style(style)
    {
    }

private:
    virtual hb_face_t* create_harfbuzz_face() const override
    {
        auto* face = hb_face_create_for_tables([](hb_face_t*, hb_tag_t, void*) { return hb_blob_get_empty(); }, nullptr, nullptr);
        hb_face_set_upem(face, 1000);
        hb_face_set_glyph_count(face, 0x110001);
        return face;
    }

    virtual bool configure_host_font(hb_font_t* font, float pixel_size) const override
    {
        auto* functions = hb_font_funcs_create();
        hb_font_funcs_set_nominal_glyph_func(functions, [](hb_font_t*, void* data, hb_codepoint_t code_point, hb_codepoint_t* glyph, void*) -> hb_bool_t {
            if (!static_cast<FontInstance*>(data)->query(code_point).has_value())
                return false;
            *glyph = code_point + 1;
            return true;
        }, nullptr, nullptr);
        hb_font_funcs_set_glyph_h_advance_func(functions, [](hb_font_t*, void* data, hb_codepoint_t glyph, void*) -> hb_position_t {
            auto& instance = *static_cast<FontInstance*>(data);
            if (auto metrics = instance.query(glyph ? glyph - 1 : '?'); metrics.has_value())
                return position(metrics->advance);
            return 0;
        }, nullptr, nullptr);
        hb_font_funcs_set_glyph_extents_func(functions, [](hb_font_t*, void* data, hb_codepoint_t glyph, hb_glyph_extents_t* extents, void*) -> hb_bool_t {
            auto metrics = static_cast<FontInstance*>(data)->query(glyph ? glyph - 1 : '?');
            if (!metrics.has_value())
                return false;
            *extents = { position(metrics->left), position(metrics->top), position(metrics->width), -position(metrics->height) };
            return true;
        }, nullptr, nullptr);
        hb_font_funcs_set_font_h_extents_func(functions, [](hb_font_t*, void* data, hb_font_extents_t* extents, void*) -> hb_bool_t {
            auto metrics = static_cast<FontInstance*>(data)->query(EMBEETLE_FONT_LINE_METRICS);
            if (!metrics.has_value())
                return false;
            extents->ascender = position(metrics->ascent);
            extents->descender = -position(metrics->descent);
            extents->line_gap = position(metrics->line_gap);
            return true;
        }, nullptr, nullptr);
        hb_font_funcs_make_immutable(functions);
        hb_font_set_funcs(font, functions, new FontInstance(m_callback, m_context, pixel_size, m_style), [](void* data) { delete static_cast<FontInstance*>(data); });
        hb_font_funcs_destroy(functions);
        return true;
    }

    Embeetle_FontMetricsCallback m_callback;
    void* m_context;
    u32 m_style;
};

class HostFontProvider final : public Gfx::SystemFontProvider {
    AK_ALLOC_WITH_KMALLOC;

public:
    HostFontProvider(Embeetle_FontMetricsCallback callback, void* context)
    {
        for (u32 style = 0; style < 4; ++style)
            m_faces.append(adopt_ref(*new HostTypeface(style, callback, context)));
    }

    virtual RefPtr<Gfx::Font> get_font(Utf16FlyString const&, float size, unsigned weight, unsigned, unsigned slope,
        Optional<Gfx::FontVariationSettings> const&, Optional<Gfx::ShapeFeatures> const&) override
    {
        return face(weight, slope).font(size);
    }

    virtual void for_each_typeface_with_family_name(Utf16FlyString const&, Function<void(Gfx::Typeface const&)> visit) override
    {
        for (auto const& typeface : m_faces)
            visit(*typeface);
    }

    virtual Optional<Utf16FlyString> resolve_family(StringView, u16, u8) override
    {
        return "Unity UI"_utf16_fly_string;
    }

    virtual RefPtr<Gfx::Font> get_font_for_code_point(u32 code_point, StringView, float size, u16 weight, u16, u8 slope, bool) override
    {
        auto font = face(weight, slope).font(size);
        if (font->horizontal_advance_of_code_point(code_point).has_value())
            return font;
        return {};
    }

private:
    Gfx::Typeface const& face(unsigned weight, unsigned slope) const
    {
        return *m_faces[(weight >= 600 ? 1u : 0u) | (slope ? 2u : 0u)];
    }

    Vector<NonnullRefPtr<Gfx::Typeface>> m_faces;
};

}

NonnullOwnPtr<Gfx::SystemFontProvider> create_host_font_provider(Embeetle_FontMetricsCallback callback, void* context)
{
    return make<HostFontProvider>(callback, context);
}

}

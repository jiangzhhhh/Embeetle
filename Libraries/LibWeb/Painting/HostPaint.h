#pragma once

#include <AK/Function.h>
#include <AK/Optional.h>
#include <AK/StringView.h>
#include <LibGfx/Color.h>
#include <LibGfx/Forward.h>
#include <LibGfx/Rect.h>
#include <LibWeb/Export.h>
#include <LibWeb/Forward.h>

namespace Web::Painting {

struct HostPaintPrimitive {
    u64 owner_id;
    Gfx::FloatRect bounds;
    Optional<Gfx::FloatRect> clip;
    Gfx::Color color;
    float radius;
    StringView text;
    Gfx::Font const* font;
    Gfx::DecodedImageFrame const* image;
    Optional<Gfx::FloatRect> image_source;
    Optional<Gfx::Color> gradient_end;
    float gradient_angle;
};

// 记录当前帧并同步交付宿主支持的图元。没有可读的绘制记录时返回 false。
WEB_API bool visit_host_paint_primitives(DOM::Document&, Function<void(HostPaintPrimitive const&)> const&);

}

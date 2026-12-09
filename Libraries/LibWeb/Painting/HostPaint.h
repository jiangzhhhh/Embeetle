#pragma once

#include <AK/Function.h>
#include <AK/Optional.h>
#include <AK/StringView.h>
#include <LibGfx/Color.h>
#include <LibGfx/DecodedImageFrame.h>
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
};

// 记录当前帧并同步交付宿主支持的矩形和水平文字。整帧使用不支持的命令时返回 false。
WEB_API bool visit_host_paint_primitives(DOM::Document&, Function<void(HostPaintPrimitive const&)> const&);

// 读取 HTML 图片当前已解码的帧，供宿主兼容路径消费。
WEB_API Optional<Gfx::DecodedImageFrame> host_image_frame(DOM::Element&);

}

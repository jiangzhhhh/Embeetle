#pragma once

#include "Embeetle.h"
#include <LibGfx/Font/FontDatabase.h>

namespace Embeetle {

NonnullOwnPtr<Gfx::SystemFontProvider> create_host_font_provider(Embeetle_FontMetricsCallback, void* context);

}

#include "Embeetle.h"
#include <AK/StringView.h>
#include <LibWeb/CSS/PropertyID.h>

uint32_t EMBEETLE_CALL Embeetle_GetAbiVersion(void)
{
    return EMBEETLE_ABI_VERSION;
}

int32_t EMBEETLE_CALL Embeetle_IsCssPropertySupported(char const* name, uint32_t length)
{
    if (!name || length == 0)
        return 0;
    auto property = Web::CSS::property_id_from_string(AK::StringView { name, length });
    return property.has_value() && *property != Web::CSS::PropertyID::Custom;
}

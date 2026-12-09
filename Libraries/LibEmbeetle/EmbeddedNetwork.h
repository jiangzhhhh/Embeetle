#pragma once

#include <AK/Error.h>
#include <AK/RefPtr.h>

namespace Web::Fetch::Engine {
class NetworkLoader;
}

namespace Embeetle {

ErrorOr<NonnullRefPtr<Web::Fetch::Engine::NetworkLoader>> create_network_loader();

}

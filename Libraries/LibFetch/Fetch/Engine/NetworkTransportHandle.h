/*
 * Copyright (c) 2026-present, the Ladybird developers.
 *
 * SPDX-License-Identifier: BSD-2-Clause
 */

#pragma once

#include <AK/Function.h>
#include <AK/ThreadID.h>
#include <AK/ThreadSafeWeakable.h>
#include <AK/Variant.h>
#include <LibFetch/Export.h>
#include <LibFetch/Fetch/Engine/FetchBodyDeliveryGate.h>
#include <LibRequests/Request.h>
#include <LibWebCommon/Fetch/Engine/Ids.h>

namespace Web::Fetch::Engine {

class FetchExecutor;

// 每个 handle 及其传输都在创建它的线程上使用和销毁。
class FETCH_API NetworkTransportHandle final : public FetchBodyDeliveryGate::Transport {
public:
    class DirectTransport : public FetchBodyDeliveryGate::Transport {
    public:
        virtual ByteString const& http_version() const = 0;

        Function<void(u64)> on_upload_progress;
        Function<void(Requests::Request::TeardownReason)> on_teardown;
    };

    [[nodiscard]] static NonnullRefPtr<NetworkTransportHandle> create(NonnullRefPtr<Requests::Request>);
    [[nodiscard]] static NonnullRefPtr<NetworkTransportHandle> create(NonnullRefPtr<DirectTransport>);
    virtual ~NetworkTransportHandle() override;

    [[nodiscard]] RequestId request_id() const;
    [[nodiscard]] NonnullRefPtr<Requests::Request> const& request() const { return m_transport.get<NonnullRefPtr<Requests::Request>>(); }
    [[nodiscard]] TransportId id() const { return m_id; }

    // The key another client adopts the request by, while this process holds its lease.
    [[nodiscard]] Optional<Requests::RequestTransferLeaseKey> transfer_lease() const;
    [[nodiscard]] ByteString const& http_version() const;

    virtual void resume_body_delivery_up_to(u64 byte_count) override;
    virtual void pause_body_delivery() override;
    virtual void stop() override;

    void release_transfer_lease();

    void set_control_executor(FetchExecutor&);

    // The agent's controls reach the transport through its executor. A stop is requested from the moment
    // it is posted.
    void post_stop();
    [[nodiscard]] bool is_stop_requested() const { return m_stop_requested; }
    void post_release_navigation_hold();

    // Runs in the first post_stop(), unless it was taken before.
    void set_on_stop_requested(Function<void()>);
    [[nodiscard]] Function<void()> take_on_stop_requested();

    void set_on_requires_network(Function<void()>);
    void set_on_upload_progress(Function<void(u64 bytes_sent)>);
    void set_on_teardown(Function<void(Requests::Request::TeardownReason)>);

private:
    using Transport = Variant<NonnullRefPtr<Requests::Request>, NonnullRefPtr<DirectTransport>>;
    explicit NetworkTransportHandle(Transport);

    [[nodiscard]] bool is_on_owner_thread() const { return m_owner_thread.is_current_thread(); }
    void post_transport_control(auto operation);

    ThreadSafeWeakRef<FetchExecutor> m_control_executor;
    TransportId const m_id;
    Transport m_transport;
    AK::ThreadID m_owner_thread { AK::ThreadID::current() };
    bool m_stop_requested { false };
    Function<void()> m_on_stop_requested;
};

}

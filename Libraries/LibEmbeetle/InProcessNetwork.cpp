#include "EmbeddedNetwork.h"
#include <AK/HashMap.h>
#include <AK/ScopeGuard.h>
#include <AK/StringConversions.h>
#include <LibCore/Timer.h>
#include <LibFetch/Fetch/Engine/NetworkLoader.h>
#if defined(AK_OS_WINDOWS)
#    include <AK/Windows.h>
#endif
#include <curl/curl.h>

namespace Embeetle {
namespace {

using namespace Web::Fetch::Engine;

class CurlRequest final : public NetworkTransportHandle::DirectTransport {
public:
    CurlRequest(NetworkLoadRequest const& request, NetworkLoader::OnHeadersReceived headers, NetworkLoader::OnDataReceived data, NetworkLoader::OnComplete complete)
        : m_handle(curl_easy_init())
        , m_body(MUST(ByteBuffer::copy(request.body().bytes())))
        , m_on_headers(move(headers))
        , m_on_data(move(data))
        , m_on_complete(move(complete))
    {
    }

    ~CurlRequest() override
    {
        if (m_handle)
            curl_easy_cleanup(m_handle);
        curl_slist_free_all(m_request_headers);
    }

    ErrorOr<void> configure(NetworkLoadRequest const& request)
    {
        if (!m_handle)
            return Error::from_string_literal("curl_easy_init failed");
        auto headers = request.headers().with_normalized_values();
        for (auto const& header : headers->headers()) {
            auto formatted = ByteString::formatted("{}{}{}", header.name, header.value.is_empty() ? ";"sv : ": "sv, header.value);
            auto* updated = curl_slist_append(m_request_headers, formatted.characters());
            if (!updated)
                return Error::from_string_literal("Could not allocate request headers");
            m_request_headers = updated;
        }
        auto url = request.url()->to_string().to_byte_string();
        TRY(set(CURLOPT_URL, url.characters()));
        TRY(set(CURLOPT_PROTOCOLS_STR, "http,https"));
        TRY(set(CURLOPT_FOLLOWLOCATION, 0L));
        TRY(set(CURLOPT_NOSIGNAL, 1L));
        TRY(set(CURLOPT_CONNECTTIMEOUT_MS, 15000L));
        TRY(set(CURLOPT_SUPPRESS_CONNECT_HEADERS, 1L));
        TRY(set(CURLOPT_ACCEPT_ENCODING, ""));
#if defined(AK_OS_WINDOWS) || defined(AK_OS_MACOS)
        TRY(set(CURLOPT_SSL_OPTIONS, static_cast<long>(CURLSSLOPT_NATIVE_CA)));
#endif
        TRY(set(CURLOPT_HTTPHEADER, m_request_headers));
        if (!m_body.is_empty() || request.method() == "POST"sv) {
            TRY(set(CURLOPT_POSTFIELDSIZE_LARGE, static_cast<curl_off_t>(m_body.size())));
            TRY(set(CURLOPT_POSTFIELDS, m_body.is_empty() ? "" : reinterpret_cast<char const*>(m_body.data())));
        }
        TRY(set(CURLOPT_CUSTOMREQUEST, request.method().characters()));
        TRY(set(CURLOPT_NOBODY, request.method() == "HEAD"sv ? 1L : 0L));
        TRY(set(CURLOPT_HEADERDATA, this));
        TRY(set(CURLOPT_HEADERFUNCTION, &CurlRequest::receive_header));
        TRY(set(CURLOPT_WRITEDATA, this));
        TRY(set(CURLOPT_WRITEFUNCTION, &CurlRequest::receive_bytes));
        return {};
    }

    CURL* handle() const { return m_handle; }
    ByteString const& http_version() const override { return m_http_version; }
    void resume_body_delivery_up_to(u64 byte_count) override { m_credit = byte_count; }
    void pause_body_delivery() override { m_credit = 0; }

    void stop() override
    {
        if (exchange(m_stopped, true) || m_reported)
            return;
        if (auto notify = exchange(on_teardown, {}))
            notify(Requests::Request::TeardownReason::Stopped);
    }

    void finished(CURLcode code) { m_result = code; }

    bool deliver(NetworkTransportHandle& transport)
    {
        if (m_stopped)
            return true;
        curl_off_t uploaded = 0;
        if (on_upload_progress && curl_easy_getinfo(m_handle, CURLINFO_SIZE_UPLOAD_T, &uploaded) == CURLE_OK && uploaded > m_uploaded) {
            m_uploaded = uploaded;
            on_upload_progress(uploaded);
        }
        if (m_stopped)
            return true;
        if (m_headers_ready && m_on_headers) {
            auto callback = exchange(m_on_headers, {});
            callback(&transport, *m_response_headers, m_status, m_reason, Requests::CacheState::NotCached);
        }
        if (m_stopped)
            return true;
        size_t available = min(static_cast<u64>(m_pending.size() - m_offset), m_credit);
        if (available) {
            size_t start = m_offset;
            m_offset += available;
            m_credit -= available;
            m_on_data(&transport, Requests::ResponseData::from_bytes(m_pending.bytes().slice(start, available)));
        }
        if (m_stopped)
            return true;

        if (m_offset != m_pending.size())
            return false;
        m_pending.clear();
        m_offset = 0;
        if (m_result.has_value())
            return true;
        // curl_easy_pause 可能同步交付暂存的数据，此处的 curl 回调只追加缓冲区。
        if (exchange(m_curl_paused, false)) {
            auto result = curl_easy_pause(m_handle, CURLPAUSE_CONT);
            if (result != CURLE_OK)
                finished(result);
        }
        return false;
    }

    void report_finished(NetworkTransportHandle& transport)
    {
        m_reported = true;
        m_on_headers = {};
        m_on_data = {};
        on_teardown = {};
        on_upload_progress = {};
        auto complete = exchange(m_on_complete, {});
        curl_off_t byte_count = 0;
        if (auto* handle = exchange(m_handle, nullptr)) {
            curl_easy_getinfo(handle, CURLINFO_SIZE_DOWNLOAD_T, &byte_count);
            curl_easy_cleanup(handle);
        }
        if (m_stopped)
            return;
        auto result = m_result.value();
        Requests::RequestTimingInfo timing;
        timing.encoded_body_size = byte_count;
        NetworkLoader::NetworkRequestEnd end {
            .request_id = transport.request_id(),
            .transport_id = transport.id(),
            .total_size = static_cast<u64>(max(static_cast<curl_off_t>(0), byte_count)),
            .network_error = {},
        };
        if (result != CURLE_OK) {
            end.network_error = Requests::NetworkError::Unknown;
            auto* error = curl_easy_strerror(result);
            complete(false, timing, StringView { error, strlen(error) }, end);
        } else if (!m_headers_ready) {
            end.network_error = Requests::NetworkError::IncompleteContent;
            complete(false, timing, "HTTP response did not include headers"sv, end);
        } else {
            complete(true, timing, {}, end);
        }
    }

private:
    ErrorOr<void> set(CURLoption option, auto value)
    {
        if (curl_easy_setopt(m_handle, option, value) != CURLE_OK)
            return Error::from_string_literal("Could not configure curl request");
        return {};
    }

    static size_t receive_header(char* bytes, size_t size, size_t count, void* opaque)
    {
        auto& request = *static_cast<CurlRequest*>(opaque);
        size_t length = size * count;
        auto line = StringView { bytes, length }.trim_whitespace();
        if (line.starts_with("HTTP/"sv)) {
            auto fields = line.split_view(' ');
            request.m_response_headers->clear();
            request.m_http_version = ByteString { fields[0] };
            request.m_status = fields.size() > 1 ? fields[1].to_number<u32>() : Optional<u32> {};
            request.m_reason = {};
            if (fields.size() > 2) {
                auto reason = String::from_utf8(line.substring_view(fields[2].characters_without_null_termination() - line.characters_without_null_termination()));
                if (!reason.is_error())
                    request.m_reason = reason.release_value();
            }
            request.m_headers_ready = false;
        } else if (line.is_empty()) {
            request.m_headers_ready = request.m_status.value_or(0) >= 200;
        } else if (!request.m_headers_ready) {
            if (auto colon = line.find(':'); colon.has_value())
                request.m_response_headers->append({ ByteString { line.substring_view(0, *colon) }, ByteString { line.substring_view(*colon + 1).trim_whitespace() } });
        }
        return length;
    }

    static size_t receive_bytes(char* bytes, size_t size, size_t count, void* opaque)
    {
        auto& request = *static_cast<CurlRequest*>(opaque);
        size_t length = size * count;
        if (request.m_pending.size() + length > 256 * 1024) {
            request.m_curl_paused = true;
            return CURL_WRITEFUNC_PAUSE;
        }
        if (request.m_pending.try_append(bytes, length).is_error())
            return CURL_WRITEFUNC_ERROR;
        return length;
    }

    CURL* m_handle;
    curl_slist* m_request_headers { nullptr };
    ByteBuffer m_body;
    NonnullRefPtr<HTTP::HeaderList> m_response_headers { HTTP::HeaderList::create() };
    Optional<u32> m_status;
    ByteString m_http_version;
    Optional<String> m_reason;
    NetworkLoader::OnHeadersReceived m_on_headers;
    NetworkLoader::OnDataReceived m_on_data;
    NetworkLoader::OnComplete m_on_complete;
    ByteBuffer m_pending;
    size_t m_offset { 0 };
    u64 m_credit { 0 };
    curl_off_t m_uploaded { 0 };
    Optional<CURLcode> m_result;
    bool m_headers_ready { false };
    bool m_curl_paused { false };
    bool m_stopped { false };
    bool m_reported { false };
};

class CurlNetworkLoader final : public NetworkLoader {
public:
    explicit CurlNetworkLoader(CURLM* multi)
        : m_multi(multi)
    {
        m_timer->set_interval(AK::Duration::from_milliseconds(10));
        m_timer->on_timeout = [this] { pump(); };
    }

    ~CurlNetworkLoader() override
    {
        m_timer->stop();
        for (auto const& entry : m_active) {
            curl_multi_remove_handle(m_multi, entry.key);
            entry.value.connection->stop();
            entry.value.connection->report_finished(*entry.value.transport);
        }
        m_active.clear();
        curl_multi_cleanup(m_multi);
        curl_global_cleanup();
    }

    bool can_load() const override { return true; }

    RefPtr<NetworkTransportHandle> load(NetworkLoadRequest& request, OnHeadersReceived headers, OnDataReceived data,
        OnCachedBodyAvailable, OnComplete complete, Requests::RequestClient::TransferLease lease) override
    {
        if (lease != Requests::RequestClient::TransferLease::No) {
            complete(false, {}, "In-process HTTP does not transfer responses between clients"sv, {});
            return {};
        }
        auto connection = adopt_ref(*new CurlRequest(request, move(headers), move(data), move(complete)));
        auto transport = NetworkTransportHandle::create(connection);
        auto configured = connection->configure(request);
        if (configured.is_error() || curl_multi_add_handle(m_multi, connection->handle()) != CURLM_OK) {
            connection->finished(CURLE_FAILED_INIT);
            connection->report_finished(*transport);
            return {};
        }
        m_active.set(connection->handle(), Transfer { connection, transport });
        if (!m_timer->is_active())
            m_timer->start();
        return transport;
    }

private:
    struct Transfer {
        NonnullRefPtr<CurlRequest> connection;
        NonnullRefPtr<NetworkTransportHandle> transport;
    };

    void pump()
    {
        if (exchange(m_pumping, true))
            return;
        ScopeGuard done = [&] { m_pumping = false; };
        int running = 0;
        if (curl_multi_perform(m_multi, &running) != CURLM_OK) {
            for (auto& entry : m_active)
                entry.value.connection->finished(CURLE_RECV_ERROR);
        }
        int remaining = 0;
        while (auto* message = curl_multi_info_read(m_multi, &remaining)) {
            if (message->msg == CURLMSG_DONE) {
                if (auto transfer = m_active.find(message->easy_handle); transfer != m_active.end())
                    transfer->value.connection->finished(message->data.result);
            }
        }

        // 退出 libcurl 后才回调 Fetch，允许重定向在回调里提交下一次请求。
        Vector<CURL*> handles;
        for (auto const& entry : m_active)
            handles.append(entry.key);
        for (auto* handle : handles) {
            auto transfer = m_active.find(handle)->value;
            if (!transfer.connection->deliver(*transfer.transport))
                continue;
            curl_multi_remove_handle(m_multi, handle);
            m_active.remove(handle);
            transfer.connection->report_finished(*transfer.transport);
        }
        if (m_active.is_empty())
            m_timer->stop();
    }

    CURLM* m_multi;
    NonnullRefPtr<Core::Timer> m_timer { Core::Timer::create() };
    HashMap<CURL*, Transfer> m_active;
    bool m_pumping { false };
};

}

ErrorOr<NonnullRefPtr<Web::Fetch::Engine::NetworkLoader>> create_network_loader()
{
    if (curl_global_init(CURL_GLOBAL_DEFAULT) != CURLE_OK)
        return Error::from_string_literal("Could not initialize libcurl");
    auto* multi = curl_multi_init();
    if (!multi) {
        curl_global_cleanup();
        return Error::from_string_literal("Could not create a libcurl multi handle");
    }
    return adopt_ref(*new CurlNetworkLoader(multi));
}

}

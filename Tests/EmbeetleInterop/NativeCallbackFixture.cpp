#include <algorithm>
#include <cstdint>
#include <cstring>
#include <span>
#include <string_view>
#include <system_error>
#include <thread>

#if defined(_WIN32)
#    define INTEROP_EXPORT __declspec(dllexport)
#    define INTEROP_CALL __cdecl
#else
#    define INTEROP_EXPORT
#    define INTEROP_CALL
#endif

using BatchCallback = void(INTEROP_CALL*)(uint32_t page_id, uint64_t base_version, uint64_t version, uint8_t const* bytes, uint32_t length);

struct Batch {
    uint64_t base_version;
    uint64_t version;
    std::u8string_view payload;
};

static constexpr uint32_t page_id = 7;
static constexpr uint8_t overwritten_byte = 0xd3;
static constexpr Batch test_batches[] = {
    { 0, 12, u8"full:clip,rect,text:\u4e2d\u6587" },
    { 12, 13, u8"delta:update:text:\u53d8\u66f4" },
    { 13, 14, u8"delta:add:text:line2" },
};

static int publish_batches(BatchCallback callback, uint8_t* scratch, uint32_t capacity, int run_on_worker, std::span<Batch const> batches)
{
    bool const buffer_too_small = std::ranges::any_of(batches, [capacity](Batch const& batch) { return batch.payload.size() > capacity; });
    if (!callback || !scratch || buffer_too_small)
        return 1;

    auto publish = [callback, scratch, capacity, batches] {
        for (auto const& batch : batches) {
            std::memcpy(scratch, batch.payload.data(), batch.payload.size());
            callback(page_id, batch.base_version, batch.version, scratch, static_cast<uint32_t>(batch.payload.size()));
            // 在回调返回后覆写同一块内存，让测试能观察到借用期限已经结束。
            std::fill_n(scratch, capacity, overwritten_byte);
        }
    };

    if (run_on_worker == 0) {
        publish();
        return 0;
    }

    try {
        std::jthread worker(publish);
    } catch (std::system_error const&) {
        return 2;
    }
    return 0;
}

extern "C" INTEROP_EXPORT int INTEROP_CALL EmbeetlePublishTestBatches(
    BatchCallback callback, uint8_t* scratch, uint32_t capacity, int run_on_worker)
{
    return publish_batches(callback, scratch, capacity, run_on_worker, test_batches);
}

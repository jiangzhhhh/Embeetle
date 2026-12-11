#include "AndroidIcuData.h"

#include <cstddef>
#include <cstdint>
#include <lzma.h>

extern "C" {
extern unsigned char const embeetle_packed_icu_data[];
extern unsigned char embeetle_icu_data[];
extern std::size_t const embeetle_packed_icu_size;
extern std::size_t const embeetle_icu_data_size;
}

namespace Embeetle {

bool initialize_packed_icu_data()
{
    // ICU 从静态数据符号读取，解压后的字节必须保留到动态库卸载。
    static bool const initialized = [] {
        uint64_t memory_limit = 16 * 1024 * 1024;
        std::size_t input_position = 0;
        std::size_t output_position = 0;
        auto result = lzma_stream_buffer_decode(&memory_limit, 0, nullptr,
            embeetle_packed_icu_data, &input_position, embeetle_packed_icu_size,
            embeetle_icu_data, &output_position, embeetle_icu_data_size);
        return result == LZMA_OK && input_position == embeetle_packed_icu_size && output_position == embeetle_icu_data_size;
    }();
    return initialized;
}

}

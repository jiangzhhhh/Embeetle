#ifndef EMBEETLE_H
#define EMBEETLE_H

#include <stdint.h>

#if defined(_WIN32)
#    if defined(Embeetle_EXPORTS)
#        define EMBEETLE_API __declspec(dllexport)
#    else
#        define EMBEETLE_API __declspec(dllimport)
#    endif
#    define EMBEETLE_CALL __cdecl
#else
#    define EMBEETLE_API __attribute__((visibility("default")))
#    define EMBEETLE_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define EMBEETLE_ABI_VERSION 2u

EMBEETLE_API uint32_t EMBEETLE_CALL Embeetle_GetAbiVersion(void);

// name 为 UTF-8 字节，长度不含终止符。识别内建 CSS 属性时返回 1，其余返回 0。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_IsCssPropertySupported(char const* name, uint32_t length);

typedef struct Embeetle_Page Embeetle_Page;
typedef void(EMBEETLE_CALL* Embeetle_BatchCallback)(void* context, uint32_t page_id, uint64_t base_version, uint64_t version, uint8_t const* bytes, uint32_t length);

// 初始化、创建、Tick、全量请求和销毁必须由同一个宿主线程调用。成功返回 1。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_Initialize(char const* resource_directory, uint32_t length);
EMBEETLE_API Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePage(uint32_t page_id, uint32_t width, uint32_t height, char const* html, uint32_t length, Embeetle_BatchCallback callback, void* context);
// 非阻塞推进所有页面。回调同步发生在 Tick 内，缓冲区只在回调期间有效，回调内不可重入此 API。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_Tick(void);
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_RequestFullSnapshot(Embeetle_Page* page);
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_ClosePage(Embeetle_Page* page);
// 清除所有页面和回调，用于宿主重载托管程序集。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_CloseAllPages(void);

#ifdef __cplusplus
}
#endif

#endif

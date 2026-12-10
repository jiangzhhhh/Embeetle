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

#define EMBEETLE_ABI_VERSION 8u

EMBEETLE_API uint32_t EMBEETLE_CALL Embeetle_GetAbiVersion(void);

// name 为 UTF-8 字节，长度不含终止符。识别内建 CSS 属性时返回 1，其余返回 0。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_IsCssPropertySupported(char const* name, uint32_t length);

typedef struct Embeetle_Page Embeetle_Page;
typedef void(EMBEETLE_CALL* Embeetle_BatchCallback)(void* context, uint32_t page_id, uint64_t base_version, uint64_t version, uint8_t const* bytes, uint32_t length);
typedef void(EMBEETLE_CALL* Embeetle_DocumentCallback)(void* context, char const* url, uint32_t url_length, char const* title, uint32_t title_length);
typedef void(EMBEETLE_CALL* Embeetle_UrlCallback)(void* context, char const* url, uint32_t url_length);

#define EMBEETLE_FONT_LINE_METRICS UINT32_MAX

typedef struct Embeetle_FontMetrics {
    float advance;
    float left;
    float top;
    float width;
    float height;
    float ascent;
    float descent;
    float line_gap;
} Embeetle_FontMetrics;

// style 的低两位表示粗体和斜体。坐标以 CSS 像素计，top 向上，下降部高度为正。
// EMBEETLE_FONT_LINE_METRICS 查询行度量。回调可由 Web 线程或布局线程调用。
typedef int32_t(EMBEETLE_CALL* Embeetle_FontMetricsCallback)(void* context, uint32_t code_point, float pixel_size, uint32_t style, Embeetle_FontMetrics* metrics);

// 初始化、创建、Tick、全量请求和销毁必须由同一个 Web 执行线程调用。成功返回 1。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_InitializeWithFont(char const* resource_directory, uint32_t length, Embeetle_FontMetricsCallback, void* context);
EMBEETLE_API Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePage(uint32_t page_id, uint32_t width, uint32_t height, char const* html, uint32_t length, Embeetle_BatchCallback callback, void* context);
// 通过 LibWeb 和进程内网络模块请求 HTTP(S) 主文档及其子资源。
EMBEETLE_API Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePageFromUrl(uint32_t page_id, uint32_t width, uint32_t height, char const* url, uint32_t url_length, Embeetle_BatchCallback callback, void* context);
// 0 表示等待主文档，1 表示接收成功，-1 表示失败。收到 HTTP 响应时返回状态码和解码后的正文大小。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_GetHttpResponse(Embeetle_Page* page, uint32_t* status_code, uint32_t* body_size);
// 解析宿主获取的顶层 HTML 响应，并发布视口内的图元及其增量。
EMBEETLE_API Embeetle_Page* EMBEETLE_CALL Embeetle_CreatePageFromResponse(uint32_t page_id, uint32_t width, uint32_t height, char const* url, uint32_t url_length, char const* content_type, uint32_t content_type_length, char const* csp, uint32_t csp_length, uint8_t const* html, uint32_t length, Embeetle_BatchCallback callback, void* context);
// 文档解析完成时通过回调返回其 URL 和标题。字符串只在回调期间有效。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_GetParsedDocument(Embeetle_Page* page, Embeetle_DocumentCallback callback, void* context);
typedef enum Embeetle_PointerEvent {
    Embeetle_PointerDown = 1,
    Embeetle_PointerUp,
    Embeetle_PointerWheel,
    Embeetle_PointerCancel,
} Embeetle_PointerEvent;
// 坐标与滚轮距离以视口 CSS 像素计。应在 Web 执行线程调用，接收输入时返回 1。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_SendPointer(Embeetle_Page* page, uint32_t event, int32_t x, int32_t y, float wheel_x, float wheel_y);
// 取走待处理的顶层 HTTP(S) GET 导航。回调内的 URL 仅在回调期间有效。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_TakeNavigation(Embeetle_Page* page, Embeetle_UrlCallback callback, void* context);
// 取走一个 _blank 链接请求。URL 只在回调期间有效。callback 为空时丢弃该请求。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_TakeNewWindowRequest(Embeetle_Page* page, Embeetle_UrlCallback callback, void* context);
// 兼容同步宿主。非阻塞推进事件、请求并尝试发布一帧，无需回执。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_Tick(void);
// 异步宿主在 Web 线程推进事件。wait 非零时可阻塞，直到 I/O、定时器或 WakeEvents 就绪。
// 请求帧后，完成的绘制增量通过回调交付。缓冲区只在回调期间有效，回调内不可重入 SDK。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_PumpEvents(int32_t wait);
// 唯一允许宿主从其他线程调用的调度入口。运行时关闭后为空操作。卸载 DLL 前仍须停止调用。
EMBEETLE_API void EMBEETLE_CALL Embeetle_WakeEvents(void);
// 在 Web 线程请求渲染机会。尚未开始的多个请求合并为一个。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_RequestFrame(void);
// 在 Web 线程确认宿主已完整应用该页的版本。确认前该页最多有一批在途。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_AcknowledgeFrame(Embeetle_Page* page, uint64_t version);
// 放弃旧在途批次，下一批从全量状态恢复。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_RequestFullSnapshot(Embeetle_Page* page);
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_ClosePage(Embeetle_Page* page);
// 清除所有页面和回调，用于宿主重载托管程序集。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_CloseAllPages(void);
// 在 Web 执行线程关闭原生运行时。宿主必须先关闭所有页面，再结束线程并卸载动态库。
EMBEETLE_API int32_t EMBEETLE_CALL Embeetle_Shutdown(void);

#ifdef __cplusplus
}
#endif

#endif

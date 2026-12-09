# Windows x64 SDK DLL 审计

以导入 Unity 的 65 个 DLL 为基线。使用 `llvm-readobj --coff-imports` 检查每个 PE 的普通导入和延迟导入，从 `Embeetle.dll` 递归追踪包内依赖。基线中 65 个 DLL 都可达。表中的导入方是该链路上的直接调用方之一。

相机裁剪保留相机后端的空设备列表和捕获失败行为，仅将这些实现链接到 LibWeb。Windows 媒体裁剪保留软件编解码，省去依赖浏览器进程启动配置的 D3D12VA 硬件解码注册及其 `LibPlatformFeatures` 依赖。桌面浏览器构建沿用原路径。

重新构建后，SDK 从 65 个 DLL、142,589,440 字节降到 63 个 DLL、142,014,464 字节。新包中的 63 个 DLL 都能从入口库追溯到，导入表不再引用 `lagom-camera.dll` 和 `lagom-platformfeatures.dll`。

Windows 验收通过 4 项 CTest。Unity Editor 从工程插件目录手动加载后，离线示例首帧生成 58 个 uGUI 图元，关闭页面后成功卸载入口库和 LibWeb。Windows Player 随包部署的 63 个 DLL 与 SDK 逐个哈希一致，离线示例首帧同样生成 58 个图元。

切换到 ABI 6 的宿主字体回调后，Windows SDK 再从 63 个 DLL、142,014,464 字节降到 60 个 DLL、140,653,056 字节。HarfBuzz SDK 构建关闭 FreeType，连同 `freetype.dll` 的两项专用依赖 `bz2.dll` 和 `libpng16.dll` 一起退出导入链。Unity 资源包也移除了字体文件。表中对应的三项保留原因属于迁移前的基线。

| DLL | 导入方 | 用途和处理 |
| --- | --- | --- |
| `Embeetle.dll` | Unity | SDK C ABI 入口，保留 |
| `lagom-ak.dll` | `Embeetle.dll` | 基础类型、内存、字符串，保留 |
| `lagom-audio.dll` | `lagom-web.dll` | Web Audio、设备枚举及媒体共用的音频类型，保留 |
| `lagom-camera.dll` | `lagom-web.dll` | 浏览器 CameraServer 客户端，嵌入构建只保留空设备返回和拒绝捕获，剥离 |
| `lagom-compositing.dll` | `lagom-web.dll` | 显示列表资源、字体、滚动和视频帧接口，保留 |
| `lagom-core.dll` | `Embeetle.dll` | 事件循环、计时器、文件及网络基础，保留 |
| `lagom-crypto.dll` | `lagom-fetch.dll` | Web 密码学和 Fetch 使用的密码算法，保留 |
| `lagom-fetch.dll` | `Embeetle.dll` | 主文档、子资源及脚本 Fetch，保留 |
| `lagom-filesystem.dll` | `lagom-gfx.dll` | 图形和字体资源的文件访问，保留 |
| `lagom-gc.dll` | `Embeetle.dll` | DOM 和脚本对象回收，保留 |
| `lagom-gfx.dll` | `Embeetle.dll` | 图形数据、字体及图像类型，保留 |
| `lagom-http.dll` | `Embeetle.dll` | HTTP 请求及响应类型、头字段和 Cookie，保留 |
| `lagom-imagedecoders.dll` | `Embeetle.dll` | 进程内网页图片解码，保留 |
| `lagom-media.dll` | `lagom-web.dll` | 媒体类型、帧和编解码管线，保留 |
| `lagom-mediaclient.dll` | `lagom-web.dll` | 媒体元素、MSE 和 Web Audio 仍编译到 MediaServer 客户端，需替换这些调用后剥离 |
| `lagom-mediacodecs.dll` | `lagom-web.dll` | 音视频帧类型、编解码能力和软件后端，保留 |
| `lagom-platformfeatures.dll` | `lagom-mediacodecs.dll` | 浏览器下发的平台功能配置，Windows SDK 按原有缺省功能运行，剥离 |
| `lagom-regex.dll` | `lagom-web.dll` | Web 平台正则表达式，保留 |
| `lagom-requests.dll` | `lagom-fetch.dll` | Fetch 仍链接浏览器请求、导航和流传输相关代码，需切断剩余调用后剥离 |
| `lagom-syntax.dll` | `lagom-web.dll` | 语法标记与高亮，现有 LibWeb 仍使用，保留 |
| `lagom-textcodec.dll` | `lagom-fetch.dll` | 文档和请求的字符编码转换，保留 |
| `lagom-threading.dll` | `lagom-web.dll` | 内部任务与线程同步，保留 |
| `lagom-unicode.dll` | `lagom-core.dll` | 文本、URL、Unicode 属性及国际化，保留 |
| `lagom-url.dll` | `Embeetle.dll` | URL 解析、来源及域名处理，保留 |
| `lagom-web.dll` | `Embeetle.dll` | DOM、CSS、布局、绘制和 JavaScript，保留 |
| `lagom-webcommon.dll` | `Embeetle.dll` | Web、Fetch 与绘制共用的数据类型，保留 |
| `lagom-webprotocol.dll` | `lagom-fetch.dll` | 网页消息及数据编解码，保留 |
| `lagom-webrtcclient.dll` | `lagom-web.dll` | WebRTC 绑定仍链接浏览器辅助进程代理，需切断代理调用后剥离 |
| `lagom-xml.dll` | `lagom-imagedecoders.dll` | XML、SVG 等解析，保留 |
| `avcodec-ladybird-63.dll` | `lagom-mediacodecs.dll` | FFmpeg 软件编解码，随现有媒体调用保留 |
| `avif.dll` | `lagom-imagedecoders.dll` | 网页 AVIF 图片解码，保留 |
| `avutil-ladybird-61.dll` | `lagom-mediacodecs.dll` | FFmpeg 帧、像素格式等公共类型，随现有媒体调用保留 |
| `brotlicommon.dll` | `brotlidec.dll` | Brotli 字典和公共代码，保留 |
| `brotlidec.dll` | `libcurl.dll` | HTTP Brotli 解压，FreeType 也使用，保留 |
| `bz2.dll` | `freetype.dll` | FreeType 的 bzip2 压缩字体支持，保留 |
| `cpptrace.dll` | `lagom-ak.dll` | C++ 栈回溯和诊断，保留 |
| `dav1d.dll` | `avif.dll` | AVIF 的 AV1 解码，FFmpeg 也使用，保留 |
| `freetype.dll` | `harfbuzz.dll` | 字体读取及字形度量，保留 |
| `harfbuzz.dll` | `lagom-gfx.dll` | 文字整形和字形定位，保留 |
| `icudt78.dll` | `icuuc78.dll` | ICU 的 Unicode 和地区数据，保留 |
| `icuin78.dll` | `lagom-unicode.dll` | ICU 国际化功能，保留 |
| `icuuc78.dll` | `lagom-unicode.dll` | ICU Unicode 基础，保留 |
| `jpeg62.dll` | `lagom-gfx.dll` | JPEG 解码和编码，保留 |
| `libcrypto-3-x64.dll` | `lagom-http.dll` | OpenSSL 密码学、TLS 及 Web 平台密码功能，保留 |
| `libcurl.dll` | `Embeetle.dll` | 进程内 HTTP(S) 传输，保留 |
| `libpng16.dll` | `freetype.dll` | FreeType 的 PNG 字形支持，保留 |
| `libsharpyuv.dll` | `libwebp.dll` | WebP 编码用色彩转换，保留 |
| `libssl-3-x64.dll` | `libcurl.dll` | HTTPS 的 TLS 会话，保留 |
| `libwebp.dll` | `lagom-imagedecoders.dll` | 网页 WebP 图片，保留 |
| `libwebpdemux.dll` | `lagom-imagedecoders.dll` | WebP 容器及动画帧读取，保留 |
| `libwebpmux.dll` | `lagom-imagedecoders.dll` | WebP 容器和帧封装，保留 |
| `libyuv.dll` | `avif.dll` | AVIF 图像的色彩空间转换，保留 |
| `libz.dll` | `libcurl.dll` | HTTP gzip、PNG 及字体压缩，保留 |
| `mimalloc-redirect.dll` | `mimalloc-secure.dll` | Windows 内存分配重定向，保留 |
| `mimalloc-secure.dll` | `lagom-ak.dll` | C++ 和 Rust 分配器，保留 |
| `nghttp2.dll` | `libcurl.dll` | HTTP/2，保留 |
| `nghttp3.dll` | `libcurl.dll` | HTTP/3，保留 |
| `ngtcp2_crypto_ossl.dll` | `libcurl.dll` | QUIC 与 OpenSSL 的连接层，保留 |
| `ngtcp2.dll` | `libcurl.dll` | HTTP/3 使用的 QUIC 传输，保留 |
| `opus.dll` | `avcodec-ladybird-63.dll` | Opus 编解码，随现有媒体调用保留 |
| `psl-5.dll` | `lagom-url.dll` | 公共后缀与域名边界，保留 |
| `sfparse.dll` | `nghttp3.dll` | HTTP 结构化字段解析，保留 |
| `simdutf.dll` | `lagom-ak.dll` | Unicode 输入校验及转码，保留 |
| `swresample-ladybird-7.dll` | `lagom-mediacodecs.dll` | PCM 音频重采样，随现有媒体调用保留 |
| `zstd.dll` | `libcurl.dll` | HTTP Zstandard 解压，保留 |

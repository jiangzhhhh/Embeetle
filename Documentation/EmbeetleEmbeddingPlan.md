# Embeetle 完整嵌入改造计划

验收对象是游戏宿主中的 HTML UI。使用同一张可控面板验证点击、脚本、重排和 uGUI 增量，使用 QQ 首页验证真实资源和较长文档。两张页面覆盖不同的故障，分别保留结果。

| 阶段 | 实施 | 验收条件 |
| --- | --- | --- |
| 1. 动态页面和输入 | 将鼠标输入交给 LibWeb，对首帧之后的 DOM 和布局结果发布增量。 | 点击改字，滚动后进入视口的节点加入、离开视口的节点删除。取消滚轮时位置保持，滚动回顶时内容恢复。HTTP CSP 生效。QQ 实际加载及滚动通过。 |
| 2. Unity 原生接入 | Editor 与 Player 在各自进程内通过专用 Web 线程调用 C ABI。Editor 换库前关闭页面并等待线程退出。EmbeetleNet 作为库依赖为 LibWeb 提供主文档和子资源请求。 | Windows 与 macOS Editor 和独立包分别通过交互页面及真实 URL。核对 ABI、DLL 实际卸载和关闭后重新创建，并验证运行不依赖 Python。 |
| 3. 正式绘制输出 | 从 LibWeb 的绘制记录提取宿主能消费的矩形、裁剪、文字和图像。先验证基础图元和稳定 ID，再替换当前 DOM 预览输出。 | 覆盖同层及跨层重叠、嵌套裁剪、两行中文基线，以及脚本改字后的 ID 复用。用第二个消费者验证协议独立于 uGUI。 |
| 4. 裁剪和平台门禁 | 以正式输出为界裁剪浏览器应用、栅格化与合成依赖。补齐宿主异步资源接口、辅助线程配置和无原生线程的 WebGL 构建。 | 核对 SDK 依赖、线程数和内存。Windows、macOS、WebGL 分别运行交互用例，记录构建制品和平台限制。 |

绘制输出的契约见[渲染树设计](EmbeetleRenderTree.md)。事件循环和线程预算见[线程模型](EmbeetleThreading.md)。Unity 的接入入口见[适配工程说明](../Adapters/Unity/README.md)。

## 当前验证

- Windows 原生链路已通过脚本、主键点击、默认滚动取消、视口增量、同窗口 GET 导航上报及 HTTP CSP 用例。Unity Editor Play Mode 的动态面板已通过同一点击与滚动验证。真实 QQ 首页在 Editor 中由 v1 更新到 v2，可见图元随滚动变化。
- Windows x64 Unity Player 通过独立包的 uGUI 射线命中、按钮改字和滚动测试，依次应用 v1、v2、v3。用原始 1 MiB 主线程栈直连时点击无法改字，启用申请 8 MiB 栈的 Web 线程后通过，撤掉该线程复现，再恢复后通过。macOS Player 和无原生线程的 WebGL 尚待验收。
- 嵌入页从 LibWeb 的绘制记录导出纯色矩形、统一圆角、水平文字、矩形裁剪、位图和线性渐变的首尾色。Windows Player 的像素用例核实了裁剪内的绿色、裁剪外的白色和重叠处的前景红色。复杂效果、完整渐变色标和准确的宿主字形排布仍待接入。当前导出会略过宿主尚未实现的绘制命令。
- Windows SDK 的 QQ 首页验收覆盖 HTTP 200、含图片的首屏和后续滚动，发布的图元来自绘制记录。交互页面共用该出口，DOM/CSS sampler 保留显式的节点预览入口。
- Windows Player 的分配探针在同一区间预热后测量空帧、滚动输入和新版本应用。首次呈现或首次遇到新控件、字形和纹理时仍需要创建资源。版本传输、二进制解析、排序和复用图元走稳态路径。
- 当前进程内网络 SDK 的 Windows 本地 HTTP 用例已通过。验收覆盖重定向、CSP 下的外链 CSS 和脚本、脚本 `fetch` 读取 640 KiB 正文、慢图片返回前发布首帧、图片解码后发布增量，以及关闭页面时取消挂起请求。
- Web 与 Net 采用进程内接口。Embeetle 注入网络 Loader，Net 在 Web 线程上交付响应头、正文和完成状态。取消及正文流量额度通过该接口传递，Fetch 保管重定向、CORS 和 CSP。
- Windows SDK 构建已排除浏览器 IPC 传输实现，产物导入表无 `lagom-ipc.dll`。本地 `MessagePort` 的消息和端口传递已验证，嵌入宿主未提供的 `SharedWorker` 走网页错误事件。
- Windows Editor 在同一进程通过两轮关页、卸载和从不同路径加载的验收。原生探针通过三轮，均在卸载后确认 `Embeetle.dll` 和 `lagom-web.dll` 解除映射。macOS 已检查 Rust 编解码配置和打包流程，原生 SDK 和 Unity Editor 运行仍待真机验收。
- [Windows SDK DLL 审计](EmbeetleWindowsDllAudit.md)记录了 Unity 导入基线中的 65 个 DLL，以及可以剥离的浏览器服务依赖。`LibWeb` 仍直接依赖 `LibCompositing`、`LibFetch`、`LibRequests` 和媒体库。

构建 SDK 后，用 .NET 10 和 CTest 复跑绘制及网络回归。配置参数指向完整 SDK 的入口，macOS 使用 `libEmbeetle.dylib`。

```powershell
cmake -S Tests/EmbeetleInterop -B Build/embeetle-interop -DEMBEETLE_SDK_LIBRARY=Build/embeetle-windows/sdk/Embeetle.dll
cmake --build Build/embeetle-interop --config Release
ctest --test-dir Build/embeetle-interop -C Release --output-on-failure
```

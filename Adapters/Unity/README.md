# Embeetle Unity uGUI 适配

本工程用 uGUI 显示进程内 LibWeb 的输出。交互页面与 HTTP(S) 页面消费 LibWeb 的绘制记录。用于检查 DOM 和 CSS 的 [HTML sampler](Assets/Resources/DomCssSampler.html) 单独按 `data-node` 呈现节点。

1. 按 [Unity Player 接入](#unity-player-接入) 导入 [Embeetle SDK](../../Libraries/LibEmbeetle/README.md) 和 Ladybird 资源。Editor 也可以直接加载仓库 `Build` 目录下的 SDK。
2. 用 Unity 2022.3.49f1c1 打开此目录和 `Assets/EmbeetleSampler.unity`。进入 Play Mode，选中 Hierarchy 里的 `Embeetle Window`，在 Inspector 的 **动态库** 区域点 **加载 SDK**。页面随即打开，「CSS 动画」卡片显示滑块往返和圆点缩放、淡入淡出。

Unity 主线程每帧请求一次 `Embeetle_Tick`，由宿主进程内的 Web 线程推进所有打开的页面。每个页面收到以版本 `0` 为基准的全量，然后收到连续版本的二进制增量。窗口在 `Update` 中应用数据。版本失步时请求下一次 `Tick` 发送全量。Inspector 显示窗口状态、URL、当前版本和待处理批次。关闭窗口会销毁对应的原生页面。

## 手动加载 DLL

进入 Play Mode 后，在 `Embeetle Window` 的 Inspector 点 **加载 SDK**。加载器优先使用工程内的插件，缺少入口库时从仓库 `Build/embeetle-windows/sdk` 或 `Build/embeetle-macos/sdk` 加载。用 **选择库文件…** 可以指定新构建的 `.dll` 或 `.dylib`。库加载成功后，**打开** 按钮可用。SDK 入口库与依赖放在同一目录，动态库采用与 Unity Editor 相同的架构。

加载器将动态库和同目录的依赖复制到 Unity 的临时目录，在 Editor 进程内加载。换库时先关闭所有 Embeetle 页面，再点 **卸载**，然后点 **加载 SDK** 或 **选择库文件…**。仍有页面打开或正在加载时，卸载按钮不可用。卸载会等待原生运行时和 Web 线程退出。退出 Play Mode 或重载脚本时，Editor 也会关闭页面和运行时。

Windows 会在 Editor 进程内保留已经初始化的 OpenSSL 共享库。Embeetle 和 LibWeb 可以正常换库，升级 OpenSSL 时需要退出 Editor。

如果当前 Windows Editor 曾由其他入口加载旧的 Embeetle 或 `lagom-*` DLL，Loader 会显示已加载的文件路径。保存工程并退出该 Editor 后，重新打开工程，通过 Inspector 的 **加载 SDK** 加载。

节点按 ID 复用、按父节点和同级顺序更新的方式参考 [PixUI Unity v5x 的 uGUI 呈现实现](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/PxWindowRendererCore.cs#L342)。

## 加载 QQ 首页

构建完整的 Windows ABI 8 SDK，并在 `Embeetle Window` 的 Inspector 点 **加载 SDK**。把初始 URL 改为 `qq.com`，再点 **打开**。LibWeb 通过进程内网络模块获取主文档和子资源，按 1440 × 810 CSS 像素计算布局。Unity 将首帧和滚动后的绘制记录增量应用到 uGUI，并按 Game View 大小缩放。Inspector 会显示最终 URL、文档标题、HTTP 状态和呈现版本。

鼠标主键和滚轮交给 LibWeb 处理，页面可监听 `click`、`wheel`、`scroll`。滚动和脚本修改后的图元通过同一版本化协议更新。普通同窗口 HTTP(S) GET 链接重新进入 Embeetle 的 URL 加载入口。子框架和输入法仍需接入。

在源窗口订阅 `NewWindowRequested` 即可接管 `target="_blank"` 的 HTTP(S) 链接。委托在 Unity 主线程收到 LibWeb 解析后的绝对 URI，可以创建窗口、复用窗口或忽略请求。无人订阅时，源窗口保留当前页面。

```csharp
sourceWindow.NewWindowRequested += uri =>
{
    EmbeetleWindow window = Instantiate(windowPrefab, windowParent);
    window.Open(uri.AbsoluteUri);
};
```

纯色矩形、统一圆角和水平文字可从 LibWeb 绘制记录直接导出。uGUI 按记录顺序显示，并为矩形裁剪建立遮罩。需要图片、渐变或复杂合成的画面目前使用 DOM 预览路径，QQ 首页属于这一类。`sample://dom-css-sampler` 继续提供 CSS 动画和增量演示。

## Unity Player 接入

Windows 的 Web 线程独立处理定时器和网络，Unity 在更新点异步请求帧。uGUI 完整应用增量后才确认版本，每页最多有一批在途。停用最后一个活跃窗口组件会停发帧请求，打开的页面仍能执行定时器和网络回调。macOS 继续使用同步 `Tick`。

Windows x64 把 ABI 8 的 `Embeetle.dll` 和相邻 DLL 一起放入 `Assets/Plugins/x86_64`。macOS 把同架构的 `libEmbeetle.dylib` 和依赖放入 `Assets/Plugins/macOS`。原生插件只启用对应的 Standalone 平台及 CPU，关闭 Editor 兼容性，由 Loader 手动加载。把 `Base/res` 中除 `fonts` 外的资源放到 `Assets/StreamingAssets/Embeetle/res`，供 Player 和 Editor 读取。

LibWeb 通过宿主字体回调拿到用来计算宽度和换行的字形度量。字形度量与 uGUI `Text` 使用同一个 Unity 动态 `Font`，字号按相同规则取整。页面字体文件加载在嵌入 SDK 中关闭，CSS 字体族统一映射到 Unity 选择的宿主字体。网页中的粗体和斜体由 Unity `FontStyle` 处理。

将 `Embeetle Window` 的初始 URL 设为 `sample://interactive` 并勾选启动时打开。也可调用 `OpenHtml(html, baseUrl)` 加载宿主提供的 UTF-8 HTML，必要时订阅 `NavigationRequested` 处理网页发起的导航。桌面 Player 的原生调用在申请 8 MiB 栈的专用 Web 线程执行，Unity 主线程消费增量并更新 uGUI。Editor 用 Loader 手动加载和卸载。

Player 直接打开 HTTP(S) URL 时，网络模块随 SDK 动态库加载，与 LibWeb 在同一进程内工作。

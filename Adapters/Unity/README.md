# Embeetle Unity uGUI 适配

本工程用于 Windows x64 和 macOS Unity Editor 的 uGUI 接入演示。每个窗口通过 DLL Loader 将 [HTML sampler](Assets/Resources/DomCssSampler.html) 交给独立进程中的 LibWeb，实时执行脚本、CSS 动画和布局。原生适配器按 `data-node` 标出要呈现的节点，Unity 把收到的差异应用到 uGUI。

1. 从仓库根目录构建 [Embeetle SDK](../../Libraries/LibEmbeetle/README.md)。Windows 默认加载 `Build/embeetle-windows/bin/Embeetle.dll`，macOS 默认加载 `Build/embeetle-macos/sdk/libEmbeetle.dylib`。Ladybird 资源位于 `Base/res`。
2. 用 Unity 2022.3.49f1c1 打开此目录和 `Assets/EmbeetleSampler.unity`。进入 Play Mode，在 **Embeetle → DLL Loader** 中点 **Load Build**，页面随即打开。「CSS 动画」卡片显示滑块往返和圆点缩放、淡入淡出。

Unity 主线程每帧请求一次 `Embeetle_Tick`，由加载器进程推进所有打开的页面。每个页面收到以版本 `0` 为基准的全量，然后收到连续版本的二进制增量。窗口在 `Update` 中应用数据。版本失步时请求下一次 `Tick` 发送全量。Inspector 显示窗口状态、URL、当前版本和待处理批次。关闭窗口会销毁对应的原生页面。

## 手动加载 DLL

调试加载器使用 64 位 Python 3。在 macOS 上会先查找常见的 Homebrew 路径，也可以通过启动 Editor 时的 `EMBEETLE_PYTHON` 环境变量指定解释器。Python 和 `.dylib` 需要使用同一架构。进入 Play Mode 后，用 **Load Build** 加载本仓库的默认构建，或用 **Load From File...** 选择 `.dll` 或 `.dylib`。依赖库应与选中的文件放在同一个目录。

加载器将动态库和同目录的依赖复制到 Unity 的临时目录，由独立进程加载。重新构建后点 **Reload**，已开启的窗口会从首屏重新打开。**Unload** 关闭页面并退出调试进程。退出 Play Mode 或重载脚本时也会关闭进程。重建和换库无需重启 Editor。

节点按 ID 复用、按父节点和同级顺序更新的方式参考 [PixUI Unity v5x 的 uGUI 呈现实现](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/PxWindowRendererCore.cs#L342)。

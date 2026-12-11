# Embeetle 原生 SDK

桌面 SDK 由 Embeetle 动态库及相邻依赖组成。宿主把 URL 交给 `Embeetle_CreatePageFromUrl`，LibWeb 通过注入的进程内 `EmbeetleNet` 加载主文档和子资源。SDK 构建保留 Web 数据编解码，排除浏览器的跨进程传输实现。

SDK 通过 `Embeetle_InitializeWithFont` 注册宿主的字形和行度量回调。回调可在 Web 和布局线程上执行。Unity 实现在主线程读取 `Font` 的度量，uGUI 使用相同的字体绘制。SDK 禁用网页字体文件的加载和 TTF、WOFF、WOFF2 文件解析。

ABI 7 新增 `Embeetle_TakeNewWindowRequest`。宿主在 Web 执行线程取走一条 `_blank` 链接请求，再自行决定如何打开目标 URL。

ABI 8 提供独立的 `Embeetle_PumpEvents`、`Embeetle_RequestFrame` 和 `Embeetle_AcknowledgeFrame`。Windows Unity 在 Web 线程等待定时器、网络和宿主消息。主线程提交请求后可调用 `Embeetle_WakeEvents` 唤醒事件循环，并在应用批次后回报版本。同步宿主仍可使用 `Embeetle_Tick`。

ABI 9 移除 CSS 属性探测接口。Android 的 `libEmbeetle.so` 只导出 `Embeetle.h` 声明的 C API。

Web Storage 由 SDK 运行时在进程内持有。`localStorage` 在该运行时内按源共享，`sessionStorage` 随 SDK 创建的页面生命周期管理。媒体源无法播放时会向页面报告错误，标准 `<video poster>` 仍可作为图片绘制。

要换库，先在 Web 执行线程关闭所有页面，再调用 `Embeetle_Shutdown`。返回 `1` 后，宿主结束并等待 Web 线程，再卸载动态库。

使用已构建的 SDK 和运行 Embeetle 的 .NET 回归不需要安装 Python。从源码构建 SDK 时，Ladybird 上游的 CSS、IPC 和 Web 绑定生成器仍需要 Python 3。

先在 `Build/vcpkg-release` 准备并 bootstrap vcpkg，或为脚本指定已有的 vcpkg 目录。仓库在 `vcpkg.json` 中固定依赖版本。

Windows x64 构建使用 Visual Studio x64 Developer PowerShell、clang-cl、CMake 3.30 或更新版本、Ninja、pkg-config 和仓库指定的 Rust 工具链。

```powershell
./Libraries/LibEmbeetle/BuildWindows.ps1
```

可用 `-CMake`、`-PkgConfig` 和 `-VcpkgRoot` 指定本机工具路径。SDK 构建沿用上游锁定的 vcpkg 依赖版本，省去 Qt 和 ANGLE。构建成功后 `Embeetle.dll` 和运行时依赖位于 `Build/embeetle-windows/sdk`。

macOS 使用 [Ladybird 的 macOS 工具链](../../Documentation/BuildInstructionsLadybird.md#macos)。在仓库根目录执行以下命令。

```sh
cmake -P Libraries/LibEmbeetle/BuildMacOS.cmake
```

入口 `libEmbeetle.dylib` 和依赖位于 `Build/embeetle-macos/sdk`。用 `cmake -DVCPKG_ROOT=/path/to/vcpkg -P Libraries/LibEmbeetle/BuildMacOS.cmake` 可指定 vcpkg。脚本沿用 Release 预设的本机架构，重写包内依赖路径并重新签名。这个目录可以整体交给 Unity 的 DLL Loader。

Android 嵌入式构建使用 `-DCMAKE_SYSTEM_NAME=Android -DEMBEETLE_BUILD_SDK=ON -DENABLE_GUI_TARGETS=OFF`，默认将 NDK 的 libc++ 静态链接到 `libEmbeetle.so`。ARM64 编译冒烟使用 Android API 30 和 Rust 目标 `aarch64-linux-android`。

SDK-only 构建可通过 `EMBEETLE_OMIT_XML`、`EMBEETLE_OMIT_ACCESSIBILITY`、`EMBEETLE_OMIT_PRINTING` 和 `EMBEETLE_OMIT_INTL` 独立控制裁剪。开关默认开启，设置为 `OFF` 可恢复相应能力。[能力基线与 Android 实测](../../Documentation/EmbeetleCapabilityBaseline.md)

如需减小 Android `.so`，可添加 `-DEMBEETLE_PACK_ANDROID_ICU_DATA=ON`。构建时将完整 ICU 数据压缩进 SDK，首次初始化时一次性解压。解压后的数据占用进程内存，随库卸载释放。

使用 `-DCMAKE_BUILD_TYPE=MinSizeRel` 构建 Android SDK 时，Rust 使用 `opt-level=z`。可同时传入 `-DCMAKE_C_FLAGS_MINSIZEREL="-Oz -DNDEBUG"` 和 `-DCMAKE_CXX_FLAGS_MINSIZEREL="-Oz -DNDEBUG"`，让 Clang 也按体积优化。

C ABI 由 [Embeetle.h](Embeetle.h) 定义。Unity Editor 在当前进程加载 SDK 并检查 ABI，Editor 和 Player 都通过各自进程内的 Web 线程调用 SDK。[Unity 绑定](../../Adapters/Unity/Assets/Embeetle/EmbeetleNative.cs)

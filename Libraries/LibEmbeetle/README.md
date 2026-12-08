# Embeetle 原生 SDK

Windows x64 构建使用 Visual Studio x64 Developer PowerShell、clang-cl、CMake 3.30 或更新版本、Ninja、pkg-config 和仓库指定的 Rust 工具链。首次构建先为仓库的 Release 配置准备 vcpkg，再运行构建脚本。

```powershell
python Meta/ladybird.py vcpkg --preset Release
./Libraries/LibEmbeetle/BuildWindows.ps1
```

可用 `-CMake`、`-PkgConfig` 和 `-VcpkgRoot` 指定本机工具路径。SDK 构建沿用上游锁定的 vcpkg 依赖版本，省去 Qt 和 ANGLE。构建成功后 `Embeetle.dll` 和运行时 DLL 位于 `Build/embeetle-windows/bin`。

macOS 使用 [Ladybird 的 macOS 工具链](../../Documentation/BuildInstructionsLadybird.md#macos)。在仓库根目录执行以下命令。

```sh
python3 Meta/ladybird.py vcpkg --preset Release
python3 Libraries/LibEmbeetle/BuildMacOS.py
```

入口 `libEmbeetle.dylib` 和依赖位于 `Build/embeetle-macos/sdk`。脚本沿用 Release 预设的本机架构，重写包内依赖路径并重新签名。这个目录可以整体交给 Unity 的 DLL Loader。

C ABI 由 [Embeetle.h](Embeetle.h) 定义。Unity 通过独立加载器进程读取 ABI 版本并调用 LibWeb。 [Unity 绑定](../../Adapters/Unity/Assets/Embeetle/EmbeetleNative.cs)

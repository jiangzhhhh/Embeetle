# 里程碑 1 · P/Invoke 增量回调 UT

## 目标

用最小的 C++ 测试库和独立 .NET UT，验证 Embeetle 将渲染树数据交给 C# 的方式。C# 在回调返回前复制数据，消费线程稍后可以按版本顺序应用副本。Unity、IL2CPP 和 WebGL 的真实接入在宿主阶段验收。

## 交付物

- 一个可独立构建的原生测试库，能够在调用线程或原生后台线程触发 C# 回调。
- 一组可独立运行的 .NET UT，模拟首次全量和后续增量。回调携带页面 ID、基线版本、结果版本、数据地址和长度。
- 一条可重复运行的构建与测试路径，能够报告各项用例的结果。

## 验收条件

1. **参数与版本顺序。** C# 从回调收到正确的页面 ID、版本、数据长度和内容。消费方先应用带版本的全量包，再按顺序应用连续的增量批次，最终版本符合预期。
2. **回调内复制。** C# 在回调内复制字节。原生端在回调返回后覆写并复用同一源缓冲区，托管副本仍与各批次的预期内容一致。
3. **线程交接。** 分别验证调用线程和原生后台线程触发回调的场景。复制后的各批数据可由另一线程按顺序消费。

全量与增量数据可使用最小面板的模拟 payload。协议背景见[渲染树增量回调](EmbeetleThreading.md#渲染树增量回调)，样例见[渲染树与 uGUI 图元映射](EmbeetleRenderTree.md#最小验收用例)。

## Windows x64 复跑

准备 .NET 10 SDK、CMake 3.20 或更新版本，以及 Visual Studio 2022 的 C++ 构建工具。以下命令在仓库根目录运行。

```powershell
cmake -S Tests/EmbeetleInterop -B BuildEmbeetleInterop -G 'Visual Studio 17 2022' -A x64
cmake --build BuildEmbeetleInterop --config Release
ctest --test-dir BuildEmbeetleInterop -C Release --output-on-failure
```

使用便携 SDK 时，在 CMake 配置命令中增加 `-DDOTNET_EXECUTABLE=<dotnet.exe 的绝对路径>`。CTest 分别报告 `MetadataAndVersionOrder`、`CallbackCopyLifetime` 和 `ThreadHandoff` 的结果。

首次验收使用 Windows x64 Release、MSVC 19.44 和 .NET SDK 10.0.404。三项用例各连续通过 20 次。

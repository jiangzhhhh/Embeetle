# Embeetle

Embeetle 是基于 Ladybird 的嵌入式 Web UI 项目，面向游戏引擎内的界面。当前代码基于 [Ladybird `ebee8da9c96f`](https://github.com/LadybirdBrowser/ladybird/commit/ebee8da9c96f58297497c8a8ddeb3b7f9ce9c02e)，裁剪与引擎接入是后续开发目标。

## 设计目的

用 HTML 和 CSS 编写游戏界面，通过 JavaScript 更新内容，并让页面作为游戏场景中的 UI 呈现。Embeetle 复用 Ladybird 已有的页面处理能力，让宿主游戏引擎的 UI 系统负责最终绘制。

从完整的 Ladybird 源码起步，按游戏界面的实际用例逐步裁剪。先以 Unity 的最小接入场景确定所需能力，再分步移除应用功能、浏览器渲染层及其依赖。

## 与原版 Ladybird 的差异

| 维度 | 原版 Ladybird | Embeetle 的目标 |
| --- | --- | --- |
| 产品形态 | 面向通用网页浏览的独立浏览器，提供窗口、标签页和导航。 | 作为 Web UI 核心嵌入游戏引擎，逐步移除浏览器应用层。 |
| Web 核心 | `LibWeb` 处理 HTML、DOM、CSS、样式计算和布局，`LibJS` 执行 JavaScript。 | 以这些能力为裁剪起点，由游戏 UI 用例决定具体保留范围。 |
| 渲染职责 | `WebContent` 记录 `DisplayList`，`Compositor` 使用 Skia 将其栅格化并合成，浏览器 UI 显示结果。 | 逐步移除 Ladybird 自带的绘制、栅格化和合成链路，由宿主 UI 系统渲染页面。 |
| 运行与依赖 | `Hub` 启动并连接 `WebContent`、网络请求、图片解码等进程。 | 按宿主接入需要裁剪服务与依赖，具体进程模型根据接入验证确定。 |

## 开发路线

1. **MVP · Unity uGUI**。用一张带文字和 CSS 背景色的 HTML 面板验证接入。Embeetle 加载页面并计算样式和布局，Unity uGUI 在场景的 `Canvas` 中呈现面板，显示页面定义的文字、位置和背景色。
2. **后续 · Unreal Engine Slate**。复用同一套 Web 核心，由 Slate 在 Unreal Engine 中呈现页面。

核心与宿主之间的呈现数据格式和 API 将在 Unity MVP 接入时确定。

分阶段验收和当前进度见[完整嵌入改造计划](Documentation/EmbeetleEmbeddingPlan.md)。

Web 执行模式和辅助线程预算见[线程模型设计](Documentation/EmbeetleThreading.md)。渲染树的数据和宿主表达见[渲染树与 uGUI 图元映射](Documentation/EmbeetleRenderTree.md)。

Unity uGUI 的运行演示见 [Unity 宿主适配工程](Adapters/Unity/README.md)。

<a name="get-in-touch-and-participate"></a>

## 上游资料

原版的进程职责和页面处理流程见 [Ladybird 进程架构](Documentation/ProcessArchitecture.md)与 [LibWeb 从加载到绘制](Documentation/LibWebFromLoadingToPainting.md)。构建说明见[仓库文档](Documentation/)，上游开发讨论见 [Ladybird Discord](https://discord.gg/nvfjVJ4Svh)。

## 许可证

本仓库沿用 Ladybird 的 [BSD 2-Clause 许可证](LICENSE)。

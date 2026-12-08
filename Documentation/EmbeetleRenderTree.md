# Embeetle 渲染树与 uGUI 图元映射

## 渲染树的职责

LibWeb 根据 DOM 和 CSS 计算样式、布局和绘制顺序。Embeetle 从绘制记录阶段取得已计算的结果，生成宿主可消费的渲染树。uGUI 负责将这些结果转换成 Canvas 上的图形，Slate 后续可以消费同一套节点。原版 Ladybird 的绘制记录已经包含绘制顺序、视觉上下文和字形运行等数据。参见 [LibWeb 绘制记录](../Libraries/LibWeb/Rust/src/painting/record/traversal.rs#L32)和[绘制命令定义](../Libraries/LibCompositing/Rust/src/display_list/commands.rs#L581)。

节点共用稳定 ID、节点类型、父节点、绘制顺序和所需的局部几何。变换、裁剪和资源引用随实际需要携带。一个 DOM 元素可以产出多个绘制节点，例如一个背景矩形和两行文字。Unity 按节点 ID 复用对象，并把几何和裁剪统一转换到 Canvas 局部坐标。PixUI 使用命令的类型和 ID 查找可复用的 Widget，再应用父节点、局部矩形和变换。参见 [PixUI 绘制命令](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/cmd/IDrawCmd.cs#L13)和 [uGUI Widget 复用](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/PxWindowRendererCore.cs#L342)。

## 图元映射

| 渲染树图元 | Embeetle 提供的数据与 CSS 语义 | uGUI 表达 |
| --- | --- | --- |
| `Layer` / `Group` | 节点关系、局部变换、已解析的绘制顺序。CSS 层叠上下文和 `z-index` 由 LibWeb 计算。 | 通过 `RectTransform` 容器组织对象，并按输出顺序提交图形。只在绘制顺序和裁剪关系一致时合批。 |
| `Rect` | 局部矩形、填充色。扩展时携带归一化后的四角圆角及各边的宽度和颜色。 | 纯色使用 `Image` 或简单 `Graphic`。圆角与边框可用自定义 `Graphic` 生成网格，也可由材质表达。 |
| `Clip` | 裁剪形状、局部几何、受裁剪子树。首版支持矩形视口和矩形 `overflow` 裁剪。 | 共面矩形使用 `RectMask2D`。圆角裁剪可用自定义遮罩网格配合 `Mask`，嵌套时验证裁剪与层级顺序。 |
| `TextRun` | 已分行的文字片段、字体 ID、字号、颜色、位置和基线。 | 使用同一份 Unity `Font` 测量和绘制。Embeetle 根据度量完成 CSS 换行，Unity 按给定行和位置绘制。字距、复杂字形定位和字体回退加入后，需要验证测量与呈现结果一致。 |
| `Image` | 图片资源 ID、目标矩形和源区域。`object-fit`、`object-position` 等规则在 Embeetle 中换算为几何。 | 查找宿主管理的纹理并通过 `RawImage` 或自定义 `Graphic` 绘制。局部采样区域由 UV 表达。 |

uGUI 的自定义 `Graphic` 可通过 `OnPopulateMesh` 生成顶点，作为标准组件之外的扩展入口。PixUI 的圆角矩形和遮罩是参考实现。参见 [Unity Graphic 接口](https://docs.unity3d.com/Packages/com.unity.ugui@2.0/api/UnityEngine.UI.Graphic.html)、[Unity RectMask2D](https://docs.unity3d.com/Packages/com.unity.ugui@2.0/manual/script-RectMask2D.html)、[PixUI 圆角矩形](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/ugui/widgets/RectUI.cs#L25)和 [PixUI 自定义遮罩](https://git.woa.com/sineypang/pixui_unity/blob/843471533f7bf27e5ddd043dd0a1fd5c29d87d0c/Runtime/common/ugui/widgets/ClipUI.cs#L14)。

组透明度、混合模式、滤镜和 3D 变换留待独立验证。组透明度的测试需包含两个互相覆盖的子图元，验证 uGUI 对整个组的合成结果与 CSS 预期一致。文字接入也要验证数据来源。Ladybird 的 `DrawGlyphRun` 携带字体资源和字形序列，首版 `TextRun` 所需的文字片段与基线应从布局或绘制记录中取得。参见 [Ladybird DrawGlyphRun](../Libraries/LibCompositing/Rust/src/display_list/commands.rs#L581)。

## 最小验收用例

固定宽度面板的首次全量包含一组矩形裁剪、一个纯色背景和一行中文 `TextRun`。JS 改字导致文字变成两行时，增量更新第一行并新增第二行，原背景和裁剪节点按原 ID 复用。回调内复制、主线程应用和失步恢复沿用[渲染树增量回调协议](EmbeetleThreading.md#渲染树增量回调)。

- 第一阶段将全量和增量作为模拟数据，用 .NET P/Invoke 回调 UT 验证版本顺序、回调内复制和源缓冲区复用。交付物和验收条件见[第一个里程碑](EmbeetleMilestone1.md)。
- uGUI 接入阶段验证背景尺寸与颜色、中文换行与基线、超出裁剪区的显示效果，以及改字前后未变图元的复用。

# Embeetle 能力决策基线

PixUI 对照取自 v5x \`27c8a0695a\` 的只读盲评。补入的宿主行为来自源码、测试断言和示例，旧页面兼容项以业务页面调用为准。

**待核**表示先维持现有行为，查过实际页面及其依赖后再决定。编号在各轮裁剪中保持稳定，方便追溯决策和实测。

| # | 能力 | 修订决策 |
|---|---|---|
| 1 | HTML 文档和片段解析 | **保留。** 页面加载、`innerHTML` 和组件模板都需要。 |
| 2 | Quirks Mode、旧标签、`document.write()` | **裁历史兼容。** 先处理 `frameset`、`font`、`marquee`。Quirks Mode 和 `document.write()` 各自验证，后者涉及脚本重入解析器。 |
| 3 | XML/XHTML 解析、XML 序列化、XPath | **裁。** 业务 XML 交给 JS 库或构建工具，保留 HTML 片段解析。 |
| 4 | DOM 查询、创建、修改、属性和 `classList` | **保留。** 自定义组件的基础。 |
| 5 | `MutationObserver` | **保留。** 框架、组件和业务代码会观察自己控制范围之外的 DOM 变化。 |
| 6 | `template`、Custom Elements、Shadow DOM | **留 `template`，后两项待核。** 如果业务组件依赖自定义元素、插槽或样式隔离，就保留相应实现。 |
| 7 | 浏览器内置控件 | **裁默认控件外观、内置弹出 UI、自动表单提交和校验提示。** 界面用项目自己的组件。自绘输入框需要的文字编辑原语放到第 9 项。 保留编辑必需的换行、滚动和尺寸规则。宿主对话框如需兼容旧页面，保留返回值及取消语义。 |
| 8 | 指针、触摸、滚动、键盘、焦点 | **保留。** 自定义控件仍依赖这些事件和焦点行为。 |
| 9 | 文本编辑、选区、Range、剪贴板、IME | **留文本编辑、光标、选区、输入事件和 IME。** 先核对自定义输入框对 `<input>`、`<textarea>` 的依赖。系统剪贴板交宿主，公开的文档 Range 与富文本编辑待核。 兼容 PixUI 页面时保留选区替换、剪切粘贴与 input 事件。控件私有富文本方法按业务使用核对。 |
| 10 | HTML 拖放、文件选择 | **内置文件选择器交宿主，HTML 拖放待核。** 自绘拖动可继续用 Pointer Events。 宿主选择文件后回填 input.files 及文件元数据，多选和 accept 按请求传递。取消不发 change，关页后丢弃迟到回调。 |
| 11 | 无障碍树、ARIA 专用绑定与桥接 | **裁。** DOM 的通用属性读写照常支持。 |
| 12 | URL、链接、History、Navigation API | **留链接、URL 和常用 History 路由。** 外跳交 Unity，Navigation API 待核。 先区分普通导航、系统外跳与脚本子窗口。兼容 PixUI 页面时核对 _system、open 返回值、opener、字符串 postMessage、close。 |
| 13 | `iframe`、多文档、跨窗口通信 | **待核。** 先查登录、支付或第三方内容是否嵌页，再决定能否去掉整套子页面能力。 PixUI 有 srcdoc、contentWindow、contentDocument 和跨顶层/子页输入路由用例。 |
| 14 | CSS 选择器、级联、继承、单位和变量 | **保留。** 自定义样式依赖这些基础能力。 |
| 15 | 盒模型、普通流、列表、表格和计数器 | **留基础布局和列表。** 表格、计数器、多栏按页面查证后再裁。 |
| 16 | Flexbox | **保留。** 常用组件布局。 |
| 17 | Grid | **保留。** Unity 示例已经使用。 |
| 18 | 定位、层叠、滚动、裁剪 | **保留。** 弹窗、滚动列表和覆盖层直接使用。 |
| 19 | 背景、渐变、圆角、阴影、变换、滤镜、遮罩 | **留常用效果和二维变换。** 滤镜、复杂混合、遮罩和三维变换逐项查素材和页面。 核对实际页面的 mask-image、perspective、rotateX、rotateY 及裁剪。 |
| 20 | Unicode、字形、断行与宿主字体 | **保留。** 中文、多语种和 Unity 字体布局依赖它。 |
| 21 | 媒体查询、容器查询和响应式尺寸 | **留媒体查询和响应式尺寸。** 容器查询待核。 |
| 22 | CSS 动画、Transition、Web Animations、View Transition | **留 CSS 动画和 Transition。** `Element.animate()` 和整页转场分别查业务使用。 |
| 23 | CSSOM、几何查询、Resize/Intersection Observer | **留常见样式和几何查询，两个 Observer 先留。** 它们服务于组件尺寸变化、懒加载和虚拟列表。完整样式表编辑待核。 |
| 24 | SVG、MathML | **留 SVG，裁 MathML。** 矢量图标和内联 SVG 是常见素材。 |
| 25 | 图片格式与动画帧 | **留 PNG、JPEG、WebP、GIF。** BMP、ICO、AVIF、JPEG XL 先查实际素材和远程资源格式，再决定裁剪或转换。 补列 KTX/KTX2/ASTC。迁移前按素材文件签名盘点，并验证透明压缩纹理。 |
| 26 | Canvas 2D、OffscreenCanvas | **留 Canvas 2D。** OffscreenCanvas 跟后台绘制需求一起评估。 |
| 27 | WebGL 1/2 | **待核。** 如果网页依赖 WebGL 库，Unity 自己能渲染也无法直接替代它的页面 API。 |
| 28 | 打印、分页 | **裁。** 去掉打印入口和专用分页布局。 |
| 29 | JavaScript、Promise、模块、WebIDL | **保留。** 先保住常见前端产物的运行入口。Import maps 等高级加载特性单独查。 |
| 30 | 事件循环、微任务、定时器和帧回调 | **留微任务、定时器和 `requestAnimationFrame`。** 空闲回调待核，先查框架和调度库。 |
| 31 | `Intl`、区域、日历和本地化格式化 | **裁。** 页面可以使用预格式化字符串或业务 JS。基础 `Date`、中文断行和 Unicode 处理继续保留。 |
| 32 | `MessageChannel`、`BroadcastChannel`、`structuredClone()` | **裁公开入口。** 内部结构化序列化要继续追调用方，常用 History 路由仍可能用到。 |
| 33 | Dedicated Worker、Shared Worker、Worklet | **优先审 Shared Worker。** Dedicated Worker 和各类 Worklet 按实际计算、绘制和音频需求分别决定。 |
| 34 | WebAssembly | **待核。** 先查第三方组件、解码器及计算库是否隐式依赖 Wasm。 |
| 35 | `localStorage`、`sessionStorage` | **保留。** 设置页和会话状态需要，仓库也有现成行为测试。 |
| 36 | IndexedDB、文件系统、Web Locks、配额 API | **逐项待核。** 先查缓存和存储库是否间接使用 IndexedDB；其余是优先裁剪候选。 |
| 37 | Service Worker、CacheStorage | **默认裁剪候选。** 核对离线启动、资源更新是否已由宿主包办，再让这套实现退出链接。 |
| 38 | 本地资源、HTTP/HTTPS、重定向、MIME 和缓存 | **留页面资源加载行为。** 优先试 Android 平台后端，实测 curl、OpenSSL 和缓存实现能退出多少。 迁移网络实现时回归条件请求、无正文 304、旧图先显示和不重复触发 load。 |
| 39 | Fetch、XHR、Streams、压缩与编码 | **留 Fetch、XHR、取消和常用响应读取。** Streams 先核对网络及媒体调用，压缩 API 单独看。 |
| 40 | WebSocket、SSE | **保留 WebSocket 页面 API。** `ws`/`wss`、消息和关闭事件按现有网页语义工作；SSE 单独查使用。 保留二进制消息和会话衔接。PixUI 私有 ws.zip/unzip 和宿主解压接口按现有业务依赖决定兼容或迁移。 |
| 41 | Cookie、Cookie Store 和请求凭证 | **留常规会话和请求凭证。** Cookie Store API 单独审，宿主接网络时核对登录态和隔离行为。 核对请求层资源、XHR、WSS 的登录态，并独立验证页面隔离。 |
| 42 | 同源、CORS、CSP、HSTS、Trusted Types | **留远程内容依赖的安全行为。** 网络实现迁到宿主时一并核对 HTTPS、重定向和证书策略。 |
| 43 | WebCrypto、Credential Management、WebAuthn | **留安全随机数。** 摘要、签名和登录扩展先查业务；平台可以接底层实现。 |
| 44 | `<video>`、`<audio>`、编解码、字幕 | **保留网页音视频和播放事件。** 支持页面自绘播放器，优先评估 Android 系统解码，按实际素材确定编码格式。字幕单独查需求。 自绘播放器验收首帧、seek、暂停、前后台及纹理恢复。PixUI 的逐帧控制及 PCM 回调按实际页面依赖核对。 |
| 45 | MediaSource、EME、媒体会话 | **按实际播放器判断。** 如果业务用 HLS/DASH 的 JS 播放器，先查 MediaSource 依赖；DRM 与系统媒体控制分别审查。 |
| 46 | Web Audio | **留常用 Web Audio。** 音源、音量、混音等页面接口保留，AudioWorklet 和少用效果节点单独核对。 媒体元素的 PCM 回调与 Web Audio 分别验证。 |
| 47 | 摄像头、麦克风、媒体流、WebRTC | **单独待核。** 普通音视频播放可以独立交付；采集、通话和点对点功能按业务决定。 |
| 48 | 全屏、画中画、指针锁 | **全屏可由宿主承接。** 画中画和指针锁先查页面需求。 |
| 49 | 手柄、定位、权限、通知和语音 | **保留宿主接入路径。** 逐个查是否需要网页标准 API，手柄可先通过 Unity 输入系统提供。 兼容 PixUI 手柄页时核对自定义事件的按键、轴值、按下状态及未被消费的摇杆滚动。 |
| 50 | 性能计时、埋点和调试 | **留 `performance.now()` 和必要诊断。** 更完整的性能条目查埋点依赖后再裁，开发工具按发布配置处理。 |
| 51 | 页面生命周期、事件泵和帧调度 | **保留。** Unity 驱动页面的基本契约。 |
| 52 | 绘制图元、增量更新、帧确认和恢复 | **保留。** uGUI 输出和恢复依赖它。 |
| 53 | DOM 导出、HTTP 响应查询等 C ABI | **留现有宿主调用。** Unity 目前使用这两个接口，后续按调用点审查。 |
| 54 | ICU、字体塑形、解压和栈展开 | **跟着实际调用裁。** 去掉 `Intl` 后重链，量出格式化代码和数据的减量，继续验证中文文本处理及故障诊断。 |

## Android arm64 裁剪记录

同一 NDK r30、API 30、MinSizeRel、ICU 压缩与 16 KiB ELF 对齐。每步在上一步基础上单独重链，体积为 llvm-strip --strip-unneeded 后的文件字节数。

| 步骤 | 字节 | 相比上一步减少 | 页面验证 |
|---|---:|---:|---|
| 基线 209bf1987d8 | 62,550,168 | 0 | Windows CTest 4/4 |
| 页面 XML/XPath | 62,476,824 | 73,344 | Windows CTest 4/4，两份 Unity 示例通过 |
| 无障碍 | 62,282,328 | 194,496 | Windows CTest 4/4，两份 Unity 示例通过 |
| 打印 | 62,249,624 | 32,704 | Windows CTest 4/4，两份 Unity 示例通过 |
| `Intl` | 61,844,440 | 405,184 | Windows CTest 4/4，两份 Unity 示例通过 |

累计减少 705,728 字节（0.673 MiB），最终为 58.979 MiB。四个裁剪产物均通过 AArch64 ELF 检查、19 项 C ABI 导出比对、16 KiB LOAD 段对齐检查和独立 C 宿主链接。

页面 XML 裁剪保留 `DOMParser` 的 `text/html` 路径和 SVG 使用的内部 XML 解析。无障碍裁剪去掉 ARIA 专用反射和无障碍树输出，页面仍然可以读写通用属性并接收 DOM 变更通知。

打印裁剪移除 `window.print()`、打印事件属性和分页 CSS，普通样式规则照常解析。Android 重链前后会清理 Rust 归档解包目录，防止不同构建选项的对象混入。修正归档流程后，XML/XPath 和无障碍两轮复测的文件字节数与原测量一致。

`Intl` 裁剪移除全局接口，`toLocale*` 方法改用基础格式。基本 `Date` 和 Unicode 处理通过回归，Android 产物仍包含供文本处理和日期等共享路径使用的压缩 ICU 数据。

页面验证使用 Windows SDK 执行现有互操作用例，以及原始 `InteractiveSample.html` 和 `DomCssSampler.html`。Android 本轮只做编译、重链和产物检查。分轮构建日志、测量记录及剥离后的二进制保存在 `Build/EmbeetleCapabilityCuts/`。

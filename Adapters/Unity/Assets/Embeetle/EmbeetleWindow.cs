using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Serialization;
using UnityEngine.UI;

namespace Embeetle.Unity
{
    [DisallowMultipleComponent, RequireComponent(typeof(RectTransform))]
    public sealed class EmbeetleWindow : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IScrollHandler
    {
        public const string SamplerUrl = "sample://dom-css-sampler";
        public const string InteractiveSampleUrl = "sample://interactive";
        private const string InteractiveSampleBase = "https://embeetle.invalid/";

        [SerializeField] private string initialUrl = SamplerUrl;
        [SerializeField] private bool openOnStart = true;
        [SerializeField, FormerlySerializedAs("showSamplerControls")] private bool showSamplerStatus;

        private struct Node
        {
            public string Id { get; set; }
            public string Tag { get; set; }
            public string ParentId { get; set; }
            public string Text { get; set; }
            public string Display { get; set; }
            public string Foreground { get; set; }
            public string Background { get; set; }
            public string BackgroundImage { get; set; }
            public string Overflow { get; set; }
            public string BorderRadius { get; set; }
            public string FontSize { get; set; }
            public string FontWeight { get; set; }
            public string ZIndex { get; set; }
            public string ImageFit { get; set; }
            public string FontStyle { get; set; }
            public string ImageData { get; set; }
            public float Opacity { get; set; }
            public float X { get; set; }
            public float Y { get; set; }
            public float Width { get; set; }
            public float Height { get; set; }
            public int SiblingIndex { get; set; }
        }

        private sealed class Widget
        {
            public readonly LinkedListNode<Widget> Parking;
            public Node Node;
            public RectTransform Rect;
            public SamplerShape Background;
            public RawImage Image;
            public Text Text;

            public Widget(RectTransform rect)
            {
                Rect = rect;
                Parking = new LinkedListNode<Widget>(this);
            }
        }

        private static int CompareWidgets(Widget first, Widget second)
        {
            int order = Number(first.Node.ZIndex).CompareTo(Number(second.Node.ZIndex));
            return order != 0 ? order : first.Node.SiblingIndex.CompareTo(second.Node.SiblingIndex);
        }

        private readonly struct WireText
        {
            public readonly byte[] Bytes;
            public readonly string Value;
            public readonly int Previous;

            public WireText(byte[] bytes, string value, int previous)
            {
                Bytes = bytes;
                Value = value;
                Previous = previous;
            }
        }

        private ref struct BatchReader
        {
            private ReadOnlySpan<byte> remaining;
            private readonly EmbeetleWindow window;

            public BatchReader(EmbeetleWindow window, EmbeetlePageSession.Batch batch)
            {
                this.window = window;
                remaining = batch.Data.AsSpan(0, batch.Length);
            }

            public bool AtEnd => remaining.IsEmpty;

            public ReadOnlySpan<byte> ReadBytes(int length)
            {
                if ((uint)length > (uint)remaining.Length)
                    throw new EndOfStreamException("Ladybird 增量字段不完整。");
                ReadOnlySpan<byte> result = remaining.Slice(0, length);
                remaining = remaining.Slice(length);
                return result;
            }

            public int ReadInt() => BinaryPrimitives.ReadInt32LittleEndian(ReadBytes(4));
            public float ReadFloat() => BitConverter.Int32BitsToSingle(ReadInt());
            public string ReadText() => ReadString(BinaryPrimitives.ReadUInt16LittleEndian(ReadBytes(2)));
            public string ReadImage() => ReadString(ReadInt());
            private string ReadString(int length) => window.InternText(ReadBytes(length));

            public int ReadCount()
            {
                int count = ReadInt();
                if ((uint)count > (uint)remaining.Length / 2)
                    throw new InvalidDataException("Ladybird 增量的节点计数超出数据长度。");
                return count;
            }
        }

        private const int MaxParkedWidgets = 512;
        private const int MaxCachedWireBytes = 48 * 1024 * 1024;
        // Unity Mono 会在排序时为 IComparer 创建委托。复用已有的 Comparison。
        private static readonly Comparison<Widget> widgetComparer = CompareWidgets;
        private readonly Dictionary<string, Widget> widgets = new Dictionary<string, Widget>(StringComparer.Ordinal);
        private readonly Dictionary<string, Widget> parkedWidgets = new Dictionary<string, Widget>(StringComparer.Ordinal);
        private readonly LinkedList<Widget> parkedOrder = new LinkedList<Widget>();
        private readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, int> wireTextHeads = new Dictionary<ulong, int>();
        private readonly List<WireText> wireTexts = new List<WireText>();
        private readonly List<Node> upserts = new List<Node>();
        private readonly List<string> removals = new List<string>();
        private readonly List<Widget> sortedWidgets = new List<Widget>();
        private int cachedWireBytes;
        private RectTransform viewport;
        private RectTransform previewRoot;
        private Text status;
        private int mainThread;
        private int? pressedPointer;
        private EmbeetlePageSession session;

        public int WindowId => GetInstanceID();
        public string InitialUrl => initialUrl;
        internal bool OpenOnStart => openOnStart;
        public string Url { get; private set; }
        public uint? NativePageId => session?.PageId;
        public bool IsOpen => PresentedVersion != 0 || HttpStatus.HasValue;
        public bool IsLoading => session != null && !IsOpen;
        public string LastError { get; private set; }
        public string PageTitle { get; private set; }
        public uint? HttpStatus { get; private set; }
        public uint ResponseBytes { get; private set; }
        public string DocumentPresentationStatus => HttpStatus.HasValue && PresentedVersion == 0
            ? "HTML 已加载，正文尚未绘制" : null;
        public bool ShowSamplerStatus { get => showSamplerStatus; set => showSamplerStatus = value; }
        public ulong PresentedVersion { get; private set; }
        public int WidgetCount => widgets.Count;
        public int PendingBatchCount => session?.PendingCount ?? 0;
        public bool LastCallbackOnWorker { get; private set; }
        public event Action<Uri> NavigationRequested;
        // 在 Unity 主线程通知宿主。宿主可创建窗口、复用窗口或忽略此请求。
        public event Action<Uri> NewWindowRequested;

        public GameObject FindWidget(string id) => widgets.TryGetValue(id, out Widget widget) ? widget.Rect.gameObject : null;

        private void Awake()
        {
            mainThread = Thread.CurrentThread.ManagedThreadId;
            viewport = CreateRect("Embeetle Viewport", transform);
            viewport.anchorMin = Vector2.zero;
            viewport.anchorMax = Vector2.one;
            viewport.offsetMin = viewport.offsetMax = Vector2.zero;
            viewport.gameObject.AddComponent<RectMask2D>();
            if (showSamplerStatus)
                AddStatus();
            UpdateStatus();
        }

        private void Start()
        {
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            if (!EmbeetleDllLoader.LoadedAbiVersion.HasValue)
                return;
#endif
            if (openOnStart && session == null)
                Open(initialUrl);
        }

        private void Update()
        {
            if (session == null || session.IsClosed)
                return;
            try
            {
                if (!EmbeetlePageSession.TickCurrentFrame())
                    throw new InvalidOperationException("Embeetle 无法推进页面或生成增量。");
                if (session.IsRemote && !HttpStatus.HasValue && session.ReadLoadedDocument() is EmbeetleNative.LoadedDocument document)
                {
                    Url = document.Url;
                    PageTitle = document.Title;
                    HttpStatus = document.HttpStatus;
                    ResponseBytes = document.ResponseBytes;
                    UpdateStatus();
                    Debug.Log($"Embeetle 已解析网页 {Url}，HTTP {HttpStatus}，{ResponseBytes} 字节，标题「{PageTitle}」。", this);
                }
                if (session.CallbackError is Exception callbackError)
                    throw new InvalidOperationException("Embeetle 无法复制回调数据。", callbackError);
                while (session.TryTake(out EmbeetlePageSession.Batch batch))
                {
                    try
                    {
                        ApplyBatch(batch);
                    }
                    finally
                    {
                        batch.Release();
                    }
                }
                if (session.IsInteractive)
                    DispatchNavigation();
            }
            catch (Exception error)
            {
                Close();
                ReportError(error.Message);
                Debug.LogException(error, this);
            }
        }

        private void DispatchNavigation()
        {
            var source = session;
            var (navigation, newWindow) = source.TakeNavigationRequests(source.IsRemote || NavigationRequested != null, NewWindowRequested != null);
            if (newWindow != null && TryParseWebAddress(newWindow, out Uri newWindowUrl))
                NewWindowRequested?.Invoke(newWindowUrl);

            // 新窗口委托也可以关闭或替换源页面。
            if (session != source || navigation == null || !TryParseWebAddress(navigation, out Uri destination))
                return;
            if (NavigationRequested != null)
                NavigationRequested(destination);
            else
                Open(destination.AbsoluteUri);
        }

        public bool Open(string url)
        {
            RequireMainThread();
            if (string.Equals(url, InteractiveSampleUrl, StringComparison.Ordinal))
            {
                var sample = Resources.Load<TextAsset>("InteractiveSample");
                return sample != null
                    ? OpenHtml(sample.text, InteractiveSampleBase, InteractiveSampleUrl)
                    : ReportError("找不到 InteractiveSample.html。");
            }
            bool samplerUrl = string.Equals(url, SamplerUrl, StringComparison.Ordinal);
            Uri address = null;
            if (!samplerUrl && !TryParseWebAddress(url, out address))
                return ReportError("请输入 HTTP(S) 网页地址。");

            Close();
            try
            {
                uint id = unchecked((uint)WindowId);
                if (samplerUrl)
                {
                    var sampler = Resources.Load<TextAsset>("DomCssSampler");
                    if (sampler == null)
                        throw new FileNotFoundException("找不到 DomCssSampler.html。");
                    session = new EmbeetlePageSession(id, sampler.bytes);
                }
                else
                {
                    session = new EmbeetlePageSession(id, address.AbsoluteUri);
                }
                Url = samplerUrl ? url : address.AbsoluteUri;
                UpdateStatus();
                return true;
            }
            catch (Exception error)
            {
                Close();
                return ReportError(error.Message);
            }
        }

        public bool OpenHtml(string html, string baseUrl) => OpenHtml(html, baseUrl, baseUrl);

        private bool OpenHtml(string html, string baseUrl, string displayUrl)
        {
            RequireMainThread();
            if (string.IsNullOrEmpty(html) || !TryParseWebAddress(baseUrl, out Uri address))
                return ReportError("请输入 HTML 和有效的 HTTP(S) 基础地址。");
            Close();
            try
            {
                session = new EmbeetlePageSession(unchecked((uint)WindowId), address.AbsoluteUri, Encoding.UTF8.GetBytes(html));
                Url = displayUrl;
                UpdateStatus();
                return true;
            }
            catch (Exception error)
            {
                Close();
                return ReportError(error.Message);
            }
        }

        private static bool TryParseWebAddress(string url, out Uri address)
        {
            url = url?.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out address) && !string.IsNullOrEmpty(url))
                Uri.TryCreate("https://" + url, UriKind.Absolute, out address);
            return address != null && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps)
                && address.Host.Length != 0 && address.UserInfo.Length == 0;
        }

        public void Close()
        {
            RequireMainThread();
            session?.Dispose();
            session = null;
            pressedPointer = null;
            ClearWidgets();
            Url = null;
            LastError = null;
            PageTitle = null;
            HttpStatus = null;
            ResponseBytes = 0;
            PresentedVersion = 0;
            LastCallbackOnWorker = false;
            UpdateStatus();
        }

        private void ClearWidgets()
        {
            for (int index = viewport.childCount - 1; index >= 0; --index)
            {
                Transform child = viewport.GetChild(index);
                child.gameObject.SetActive(false);
                child.SetParent(null, false);
                Destroy(child.gameObject);
            }
            widgets.Clear();
            parkedWidgets.Clear();
            parkedOrder.Clear();
            wireTextHeads.Clear();
            wireTexts.Clear();
            upserts.Clear();
            removals.Clear();
            sortedWidgets.Clear();
            cachedWireBytes = 0;
            previewRoot = null;
            ReleaseTextures();
        }

        private bool ReportError(string message)
        {
            LastError = message;
            UpdateStatus();
            return false;
        }

        private void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThread)
                throw new InvalidOperationException("Use the Embeetle window API on the Unity main thread after Awake");
        }

        public void OnPointerDown(PointerEventData input)
        {
            if (input.button == PointerEventData.InputButton.Left && !pressedPointer.HasValue &&
                ForwardPointer(input, input.pressEventCamera, EmbeetleNative.PointerEvent.Down, Vector2.zero, true))
                pressedPointer = input.pointerId;
        }

        public void OnPointerUp(PointerEventData input)
        {
            if (input.button != PointerEventData.InputButton.Left || pressedPointer != input.pointerId)
                return;
            pressedPointer = null;
            if (!ForwardPointer(input, input.pressEventCamera, EmbeetleNative.PointerEvent.Up, Vector2.zero, false))
                SendPointer(EmbeetleNative.PointerEvent.Cancel, 0, 0, Vector2.zero);
        }

        public void OnScroll(PointerEventData input)
        {
            const float cssPixelsPerWheelNotch = 120;
            Vector2 delta = new Vector2(input.scrollDelta.x, -input.scrollDelta.y) * cssPixelsPerWheelNotch;
            if (delta != Vector2.zero && ForwardPointer(input, input.enterEventCamera, EmbeetleNative.PointerEvent.Wheel, delta, true))
                input.Use();
        }

        private void OnApplicationFocus(bool focused)
        {
            if (focused || !pressedPointer.HasValue)
                return;
            pressedPointer = null;
            SendPointer(EmbeetleNative.PointerEvent.Cancel, 0, 0, Vector2.zero);
        }

        private bool ForwardPointer(PointerEventData input, Camera eventCamera, EmbeetleNative.PointerEvent type, Vector2 delta, bool requireInside)
        {
            if (previewRoot == null ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(previewRoot, input.position, eventCamera, out Vector2 local) ||
                (requireInside && !previewRoot.rect.Contains(local)))
                return false;
            int x = Mathf.FloorToInt(local.x - previewRoot.rect.xMin);
            int y = Mathf.FloorToInt(previewRoot.rect.yMax - local.y);
            return SendPointer(type, x, y, delta);
        }

        private bool SendPointer(EmbeetleNative.PointerEvent type, int x, int y, Vector2 delta)
        {
            if (session?.IsInteractive != true || session.IsClosed)
                return false;
            try
            {
                return session.SendPointer(type, x, y, delta.x, delta.y);
            }
            catch (Exception error)
            {
                ReportError(error.Message);
                Debug.LogException(error, this);
                return false;
            }
        }

        private string InternText(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return string.Empty;
            ulong hash = 14695981039346656037UL;
            foreach (byte value in bytes)
                hash = unchecked((hash ^ value) * 1099511628211UL);
            wireTextHeads.TryGetValue(hash, out int head);
            for (int index = head; index != 0;)
            {
                WireText current = wireTexts[index - 1];
                if (bytes.SequenceEqual(current.Bytes))
                    return current.Value;
                index = current.Previous;
            }

            string decoded = Encoding.UTF8.GetString(bytes);
            if (bytes.Length <= MaxCachedWireBytes - cachedWireBytes)
            {
                wireTexts.Add(new WireText(bytes.ToArray(), decoded, head));
                wireTextHeads[hash] = wireTexts.Count;
                cachedWireBytes += bytes.Length;
            }
            return decoded;
        }

        private static Node ReadNode(ref BatchReader reader)
        {
            var node = new Node
            {
                Id = reader.ReadText(),
                Tag = reader.ReadText(),
                ParentId = reader.ReadText(),
                Text = reader.ReadText(),
                Display = reader.ReadText(),
                Foreground = reader.ReadText(),
                Background = reader.ReadText(),
                BackgroundImage = reader.ReadText(),
                Overflow = reader.ReadText(),
                BorderRadius = reader.ReadText(),
                FontSize = reader.ReadText(),
                FontWeight = reader.ReadText(),
                ZIndex = reader.ReadText(),
                ImageFit = reader.ReadText(),
                FontStyle = reader.ReadText(),
                ImageData = reader.ReadImage(),
                SiblingIndex = reader.ReadInt(),
                X = reader.ReadFloat(),
                Y = reader.ReadFloat(),
                Width = reader.ReadFloat(),
                Height = reader.ReadFloat(),
                Opacity = reader.ReadFloat()
            };
            if (node.ParentId.Length == 0)
                node.ParentId = null;
            return node;
        }

        private void ApplyBatch(EmbeetlePageSession.Batch batch)
        {
            if (batch.PageId != session.PageId || batch.Version <= PresentedVersion)
                throw new InvalidDataException($"Embeetle 收到无效的页面或版本 {batch.PageId}, {batch.Version}。");
            if (batch.Base != 0 && batch.Base != PresentedVersion)
            {
                if (!session.RequestFullSnapshot())
                    throw new InvalidOperationException("Embeetle 无法请求全量同步。");
                return;
            }
            bool firstBatch = PresentedVersion == 0;
            if (batch.Base == 0)
                ClearWidgets();

            var reader = new BatchReader(this, batch);
            upserts.Clear();
            int upsertCount = reader.ReadCount();
            for (int index = 0; index < upsertCount; ++index)
                upserts.Add(ReadNode(ref reader));
            removals.Clear();
            int removedCount = reader.ReadCount();
            bool reorder = removedCount != 0;
            for (int index = 0; index < removedCount; ++index)
                removals.Add(reader.ReadText());
            if (!reader.AtEnd)
                throw new InvalidDataException("Ladybird 增量包含多余数据。");

            foreach (string id in removals)
            {
                Widget removed = widgets[id];
                removed.Rect.gameObject.SetActive(false);
                widgets.Remove(id);
                if (session.IsInteractive)
                {
                    removed.Rect.SetParent(PresentationRoot(), false);
                    parkedWidgets.Add(id, removed);
                    parkedOrder.AddLast(removed.Parking);
                    if (parkedOrder.Count > MaxParkedWidgets)
                    {
                        Widget oldest = parkedOrder.First.Value;
                        parkedOrder.RemoveFirst();
                        parkedWidgets.Remove(oldest.Node.Id);
                        DestroyWidget(oldest);
                    }
                }
                else
                {
                    DestroyWidget(removed);
                }
            }

            foreach (Node node in upserts)
            {
                if (!widgets.TryGetValue(node.Id, out Widget widget))
                {
                    if (parkedWidgets.Remove(node.Id, out widget))
                        parkedOrder.Remove(widget.Parking);
                    else
                        widget = new Widget(CreateRect(node.Id, PresentationRoot()));
                    widgets.Add(node.Id, widget);
                    reorder = true;
                }
                else if (widget.Node.ParentId != node.ParentId || widget.Node.SiblingIndex != node.SiblingIndex ||
                    widget.Node.ZIndex != node.ZIndex)
                    reorder = true;
                widget.Node = node;
            }
            if (reorder)
            {
                sortedWidgets.Clear();
                foreach (Widget widget in widgets.Values)
                    sortedWidgets.Add(widget);
                sortedWidgets.Sort(widgetComparer);
                foreach (Widget widget in sortedWidgets)
                    Present(widget, true);
            }
            else
            {
                foreach (Node node in upserts)
                    Present(widgets[node.Id], false);
            }

            PresentedVersion = batch.Version;
            session.AcknowledgeFrame(batch.Version);
            LastCallbackOnWorker = batch.ThreadId != mainThread;
            UpdateStatus();
            if (firstBatch)
                Debug.Log($"Embeetle 首帧 {Url}, page={batch.PageId}, v{PresentedVersion}, widgets={widgets.Count}, callbackOnWorker={LastCallbackOnWorker}", this);
        }

        private void DestroyWidget(Widget widget)
        {
            widget.Rect.SetParent(null, false);
            Destroy(widget.Rect.gameObject);
        }

        private void UpdateStatus()
        {
            if (status != null)
            {
                bool visible = session?.IsInteractive != true || PresentedVersion == 0;
                status.transform.parent.gameObject.SetActive(visible);
                if (!visible)
                    return;
                status.text = LastError ?? (DocumentPresentationStatus is string documentStatus ? $"{PageTitle}\nHTTP {HttpStatus} · {documentStatus}" :
                    IsOpen ? $"渲染树 v{PresentedVersion}\n{widgets.Count} 个 uGUI 对象" :
                    IsLoading ? "Ladybird 正在加载" : "窗口已关闭");
            }
        }

        private RectTransform PresentationRoot()
        {
            if (!session.IsInteractive)
                return viewport;
            if (previewRoot == null)
            {
                previewRoot = CreateRect("网页视口", viewport);
                Place(previewRoot, 0, 0, EmbeetlePageSession.PreviewWidth, EmbeetlePageSession.PreviewHeight);
                previewRoot.gameObject.AddComponent<RectMask2D>();
                var inputSurface = previewRoot.gameObject.AddComponent<Image>();
                inputSurface.color = Color.clear;
                inputSurface.canvasRenderer.cullTransparentMesh = false;
                FitPreviewToViewport();
            }
            return previewRoot;
        }

        private void OnRectTransformDimensionsChange()
        {
            if (previewRoot != null)
                FitPreviewToViewport();
        }

        private void FitPreviewToViewport()
        {
            float scale = Mathf.Min(viewport.rect.width / EmbeetlePageSession.PreviewWidth,
                viewport.rect.height / EmbeetlePageSession.PreviewHeight);
            previewRoot.localScale = new Vector3(scale, scale, 1);
        }

        private void Present(Widget widget, bool reorder)
        {
            Node node = widget.Node;
            Widget parent = node.ParentId == null ? null : widgets[node.ParentId];
            RectTransform parentRect = parent?.Rect ?? PresentationRoot();
            if (widget.Rect.parent != parentRect)
                widget.Rect.SetParent(parentRect, false);
            if (reorder)
                widget.Rect.SetAsLastSibling();
            Place(widget.Rect, node.X - (parent?.Node.X ?? 0), node.Y - (parent?.Node.Y ?? 0), node.Width, node.Height);
            GameObject target = widget.Rect.gameObject;
            bool visible = node.Display != "none";
            if (target.activeSelf != visible)
                target.SetActive(visible);

            Color background = CssColor(node.Background.AsSpan());
            float radius = Number(node.BorderRadius);
            bool hasGradient = node.BackgroundImage != null && node.BackgroundImage.StartsWith("linear-gradient", StringComparison.Ordinal);
            if (node.Overflow == "hidden" && radius > 0 && widget.Rect.GetComponent<Mask>() == null)
            {
                var graphic = widget.Rect.gameObject.AddComponent<SamplerShape>();
                graphic.SetPaint(Color.white, Color.white, radius);
                graphic.raycastTarget = false;
                widget.Rect.gameObject.AddComponent<Mask>().showMaskGraphic = false;
            }
            else if (node.Overflow == "hidden" && radius == 0 && widget.Rect.GetComponent<RectMask2D>() == null)
            {
                widget.Rect.gameObject.AddComponent<RectMask2D>();
            }

            if (background.a > 0 || hasGradient || widget.Background != null)
            {
                if (widget.Background == null)
                {
                    widget.Background = CreateGraphic<SamplerShape>("Background", widget.Rect);
                    widget.Background.transform.SetAsFirstSibling();
                }
                Color start = background;
                Color end = background;
                if (hasGradient)
                {
                    int first = node.BackgroundImage.IndexOf("rgb", StringComparison.Ordinal);
                    int last = node.BackgroundImage.LastIndexOf("rgb", StringComparison.Ordinal);
                    if (first >= 0 && last > first)
                    {
                        start = CssColor(node.BackgroundImage.AsSpan(first));
                        end = CssColor(node.BackgroundImage.AsSpan(last));
                    }
                }
                widget.Background.SetPaint(start, end, radius, hasGradient ? ReadGradientAngle(node.BackgroundImage) : 90);
                widget.Background.canvasRenderer.SetAlpha(node.Opacity);

                if (!session.IsInteractive && node.Tag == "button" && widget.Rect.GetComponent<Button>() == null)
                {
                    widget.Background.raycastTarget = true;
                    widget.Rect.gameObject.AddComponent<Button>().targetGraphic = widget.Background;
                }
            }

            if (!string.IsNullOrEmpty(node.ImageData))
            {
                if (widget.Image == null)
                    widget.Image = CreateGraphic<RawImage>("Image", widget.Rect);
                widget.Image.enabled = true;
                Texture2D texture = GetTexture(node.ImageData);
                widget.Image.texture = texture;
                widget.Image.uvRect = node.ImageFit == "cover" ? CoverImage(texture, node) : ReadImageUv(node.ImageFit);
                Vector2 size = new Vector2(node.Width, node.Height);
                if (node.ImageFit == "contain")
                {
                    float scale = Mathf.Min(node.Width / texture.width, node.Height / texture.height);
                    size = new Vector2(texture.width, texture.height) * scale;
                }
                Place(widget.Image.rectTransform, (node.Width - size.x) / 2, (node.Height - size.y) / 2, size.x, size.y);
                widget.Image.canvasRenderer.SetAlpha(node.Opacity);
            }
            else if (widget.Image != null)
            {
                widget.Image.enabled = false;
            }

            if (!string.IsNullOrEmpty(node.Text) || widget.Text != null)
            {
                if (widget.Text == null)
                    widget.Text = CreateGraphic<Text>("Text", widget.Rect);
                widget.Text.font = EmbeetleUnityFont.Shared;
                widget.Text.fontSize = EmbeetleUnityFont.Size(Number(node.FontSize, 14));
                widget.Text.fontStyle = EmbeetleUnityFont.Style(Number(node.FontWeight) >= 600,
                    node.FontStyle.StartsWith("italic", StringComparison.Ordinal) || node.FontStyle.StartsWith("oblique", StringComparison.Ordinal));
                widget.Text.supportRichText = false;
                widget.Text.color = CssColor(node.Foreground.AsSpan());
                widget.Text.canvasRenderer.SetAlpha(node.Opacity);
                widget.Text.alignment = node.Tag == "button" ? TextAnchor.MiddleCenter : TextAnchor.UpperLeft;
                widget.Text.horizontalOverflow = node.Tag == "text-line" ? HorizontalWrapMode.Overflow : HorizontalWrapMode.Wrap;
                widget.Text.verticalOverflow = VerticalWrapMode.Overflow;
                widget.Text.text = node.Text;
            }
        }

        private static Rect CoverImage(Texture2D texture, Node node)
        {
            if (node.Width <= 0 || node.Height <= 0)
                return new Rect(0, 0, 1, 1);
            float ratio = (node.Width / node.Height) / ((float)texture.width / texture.height);
            float width = Mathf.Min(1, ratio);
            float height = Mathf.Min(1, 1 / ratio);
            return new Rect((1 - width) * 0.5f, (1 - height) * 0.5f, width, height);
        }

        private static float ReadGradientAngle(string value)
        {
            const string prefix = "linear-gradient(";
            int suffix = value.IndexOf("deg,", prefix.Length, StringComparison.Ordinal);
            if (suffix < 0)
                return 90;
            return float.TryParse(value.AsSpan(prefix.Length, suffix - prefix.Length), NumberStyles.Float,
                CultureInfo.InvariantCulture, out float angle) ? angle : 90;
        }

        private static Rect ReadImageUv(string value)
        {
            if (!value.StartsWith("uv:", StringComparison.Ordinal))
                return new Rect(0, 0, 1, 1);
            ReadOnlySpan<char> source = value.AsSpan(3);
            Span<float> coordinates = stackalloc float[4];
            for (int index = 0; index < coordinates.Length; ++index)
            {
                int delimiter = source.IndexOf(',');
                if ((index < coordinates.Length - 1 && delimiter < 0) ||
                    !float.TryParse(delimiter < 0 ? source : source.Slice(0, delimiter), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out coordinates[index]))
                    return new Rect(0, 0, 1, 1);
                if (delimiter >= 0)
                    source = source.Slice(delimiter + 1);
            }
            return new Rect(coordinates[0], coordinates[1], coordinates[2], coordinates[3]);
        }

        private void AddStatus()
        {
            RectTransform panel = CreateRect("Sampler Status", transform);
            Place(panel, 724, 56, 248, 88);
            var background = CreateGraphic<SamplerShape>("Background", panel);
            var dark = new Color32(23, 47, 67, 255);
            background.SetPaint(dark, dark, 12);

            RectTransform statusRect = CreateRect("Status", panel);
            Place(statusRect, 18, 16, 224, 58);
            status = statusRect.gameObject.AddComponent<Text>();
            status.font = EmbeetleUnityFont.Shared;
            status.fontSize = 20;
            status.color = Color.white;
            status.raycastTarget = false;

        }

        private Texture2D GetTexture(string imageData)
        {
            if (textures.TryGetValue(imageData, out Texture2D texture))
                return texture;
            texture = new Texture2D(2, 2);
            if (!texture.LoadImage(Convert.FromBase64String(imageData), markNonReadable: true))
            {
                Destroy(texture);
                throw new InvalidOperationException("Could not decode sampler PNG");
            }
            textures.Add(imageData, texture);
            return texture;
        }

        private void ReleaseTextures()
        {
            foreach (Texture2D texture in textures.Values)
                Destroy(texture);
            textures.Clear();
        }

        private void OnDestroy()
        {
            session?.Dispose();
            ReleaseTextures();
        }

        private static RectTransform CreateRect(string name, Transform parent)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            return rect;
        }

        private static void Place(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(width, height);
        }

        private static T CreateGraphic<T>(string name, Transform parent) where T : Graphic
        {
            RectTransform rect = CreateRect(name, parent);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            T graphic = rect.gameObject.AddComponent<T>();
            graphic.raycastTarget = false;
            return graphic;
        }

        private static float Number(string value, float fallback = 0) => Number(value.AsSpan(), fallback);

        private static float Number(ReadOnlySpan<char> value, float fallback = 0)
        {
            if (value.EndsWith("px".AsSpan(), StringComparison.Ordinal))
                value = value.Slice(0, value.Length - 2);
            return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) ? number : fallback;
        }

        private static Color CssColor(ReadOnlySpan<char> value)
        {
            if (!value.StartsWith("rgb".AsSpan(), StringComparison.Ordinal))
                return Color.clear;
            int start = value.IndexOf('(');
            int end = value.IndexOf(')');
            if (start < 0 || end <= start)
                return Color.clear;
            ReadOnlySpan<char> channels = value.Slice(start + 1, end - start - 1);
            float red = ReadChannel(ref channels);
            float green = ReadChannel(ref channels);
            float blue = ReadChannel(ref channels);
            return new Color(red / 255, green / 255, blue / 255, Number(channels, 1));
        }

        private static float ReadChannel(ref ReadOnlySpan<char> channels)
        {
            int next = channels.IndexOf(',');
            float result = Number(next < 0 ? channels : channels.Slice(0, next));
            channels = next < 0 ? default : channels.Slice(next + 1);
            return result;
        }
    }
}

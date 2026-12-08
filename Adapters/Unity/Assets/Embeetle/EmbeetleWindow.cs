using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.UI;

namespace Embeetle.Unity
{
    [DisallowMultipleComponent, RequireComponent(typeof(RectTransform))]
    public sealed class EmbeetleWindow : MonoBehaviour
    {
        public const string SamplerUrl = "sample://dom-css-sampler";

        [SerializeField] private string initialUrl = SamplerUrl;
        [SerializeField] private bool openOnStart = true;
        [SerializeField, FormerlySerializedAs("showSamplerControls")] private bool showSamplerStatus;

        private sealed class Node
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
            public Node Node;
            public RectTransform Rect;
            public SamplerShape Background;
            public RawImage Image;
            public Text Text;
        }

        private static readonly Regex rgb = new Regex(@"rgba?\(([^)]*)\)");
        private readonly Dictionary<string, Widget> widgets = new Dictionary<string, Widget>(StringComparer.Ordinal);
        private readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
        private RectTransform viewport;
        private Font font;
        private Text status;
        private int mainThread;
        private EmbeetlePageSession session;

        public int WindowId => GetInstanceID();
        public string InitialUrl => initialUrl;
        internal bool OpenOnStart => openOnStart;
        public string Url { get; private set; }
        public uint? NativePageId => session?.PageId;
        public bool IsOpen => PresentedVersion != 0;
        public bool IsLoading => session != null && !IsOpen;
        public string LastError { get; private set; }
        public bool ShowSamplerStatus { get => showSamplerStatus; set => showSamplerStatus = value; }
        public ulong PresentedVersion { get; private set; }
        public int WidgetCount => widgets.Count;
        public int PendingBatchCount => session?.PendingCount ?? 0;
        public bool LastCallbackOnWorker { get; private set; }

        public GameObject FindWidget(string id) => widgets.TryGetValue(id, out Widget widget) ? widget.Rect.gameObject : null;

        private void Awake()
        {
            mainThread = Thread.CurrentThread.ManagedThreadId;
#if UNITY_EDITOR_OSX
            font = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Hiragino Sans GB", "Arial Unicode MS" }, 16);
#else
            font = Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 16);
#endif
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
            if (EmbeetleDllLoader.ActiveWorker == null)
                return;
#endif
            if (openOnStart && !IsOpen)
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
                if (session.CallbackError is Exception callbackError)
                    throw new InvalidOperationException("Embeetle 无法复制回调数据。", callbackError);
                while (session.TryTake(out EmbeetlePageSession.Batch batch))
                    ApplyBatch(batch);
            }
            catch (Exception error)
            {
                Close();
                ReportError(error.Message);
                Debug.LogException(error, this);
            }
        }

        public bool Open(string url)
        {
            RequireMainThread();
            if (!Uri.TryCreate(url, UriKind.Absolute, out _))
                return ReportError("请输入绝对 URL。");

            if (!string.Equals(url, SamplerUrl, StringComparison.Ordinal))
                return ReportError($"实时 sampler 只支持 {SamplerUrl}。");

            Close();
            try
            {
                var sampler = Resources.Load<TextAsset>("DomCssSampler");
                if (sampler == null)
                    throw new FileNotFoundException("找不到 DomCssSampler.html。");
                session = new EmbeetlePageSession(unchecked((uint)WindowId), sampler.bytes);
                Url = url;
                UpdateStatus();
                return true;
            }
            catch (Exception error)
            {
                Close();
                return ReportError(error.Message);
            }
        }

        public void Close()
        {
            RequireMainThread();
            session?.Dispose();
            session = null;
            ClearWidgets();
            Url = null;
            LastError = null;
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

        private static int ReadCount(BinaryReader reader)
        {
            uint count = reader.ReadUInt32();
            if (count > (reader.BaseStream.Length - reader.BaseStream.Position) / 2)
                throw new InvalidDataException("Ladybird 增量的节点计数超出数据长度。");
            return (int)count;
        }

        private static string ReadText(BinaryReader reader)
        {
            int length = reader.ReadUInt16();
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                throw new EndOfStreamException("Ladybird 增量的文本字段不完整。");
            return Encoding.UTF8.GetString(bytes);
        }

        private static Node ReadNode(BinaryReader reader)
        {
            var node = new Node
            {
                Id = ReadText(reader),
                Tag = ReadText(reader),
                ParentId = ReadText(reader),
                Text = ReadText(reader),
                Display = ReadText(reader),
                Foreground = ReadText(reader),
                Background = ReadText(reader),
                BackgroundImage = ReadText(reader),
                Overflow = ReadText(reader),
                BorderRadius = ReadText(reader),
                FontSize = ReadText(reader),
                FontWeight = ReadText(reader),
                ZIndex = ReadText(reader),
                ImageData = ReadText(reader),
                SiblingIndex = reader.ReadInt32(),
                X = reader.ReadSingle(),
                Y = reader.ReadSingle(),
                Width = reader.ReadSingle(),
                Height = reader.ReadSingle(),
                Opacity = reader.ReadSingle()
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

            using var reader = new BinaryReader(new MemoryStream(batch.Data, writable: false));
            var upserts = new Node[ReadCount(reader)];
            for (int index = 0; index < upserts.Length; ++index)
                upserts[index] = ReadNode(reader);
            int removedCount = ReadCount(reader);
            bool reorder = removedCount != 0;

            for (int index = 0; index < removedCount; ++index)
            {
                string id = ReadText(reader);
                Widget removed = widgets[id];
                removed.Rect.gameObject.SetActive(false);
                removed.Rect.SetParent(null, false);
                Destroy(removed.Rect.gameObject);
                widgets.Remove(id);
            }

            foreach (Node node in upserts)
            {
                if (!widgets.TryGetValue(node.Id, out Widget widget))
                {
                    widget = new Widget { Rect = CreateRect(node.Id, viewport) };
                    widgets.Add(node.Id, widget);
                    reorder = true;
                }
                else if (widget.Node.ParentId != node.ParentId || widget.Node.SiblingIndex != node.SiblingIndex ||
                    widget.Node.ZIndex != node.ZIndex)
                    reorder = true;
                widget.Node = node;
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Ladybird 增量包含多余数据。");

            var changedWidgets = reorder
                ? widgets.Values.OrderBy(entry => Number(entry.Node.ZIndex)).ThenBy(entry => entry.Node.SiblingIndex)
                : upserts.Select(node => widgets[node.Id]);
            foreach (Widget widget in changedWidgets)
                Present(widget, reorder);

            PresentedVersion = batch.Version;
            LastCallbackOnWorker = batch.ThreadId != mainThread;
            UpdateStatus();
            if (firstBatch)
                Debug.Log($"Embeetle sampler {WindowId}, page={batch.PageId}, v{PresentedVersion}, widgets={widgets.Count}, callbackOnWorker={LastCallbackOnWorker}", this);
        }

        private void UpdateStatus()
        {
            if (status != null)
                status.text = LastError ?? (IsOpen ? $"渲染树 v{PresentedVersion}\n{widgets.Count} 个 uGUI 对象" :
                    IsLoading ? "Ladybird 正在加载" : "窗口已关闭");
        }

        private void Present(Widget widget, bool reorder)
        {
            Node node = widget.Node;
            Widget parent = node.ParentId == null ? null : widgets[node.ParentId];
            RectTransform parentRect = parent?.Rect ?? viewport;
            if (widget.Rect.parent != parentRect)
                widget.Rect.SetParent(parentRect, false);
            if (reorder)
                widget.Rect.SetAsLastSibling();
            Place(widget.Rect, node.X - (parent?.Node.X ?? 0), node.Y - (parent?.Node.Y ?? 0), node.Width, node.Height);
            widget.Rect.gameObject.SetActive(node.Display != "none");

            Color background = CssColor(node.Background);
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
                var colors = rgb.Matches(node.BackgroundImage ?? "");
                Color start = hasGradient && colors.Count >= 2 ? CssColor(colors[0].Value) : background;
                Color end = hasGradient && colors.Count >= 2 ? CssColor(colors[colors.Count - 1].Value) : background;
                widget.Background.SetPaint(start, end, radius);
                widget.Background.canvasRenderer.SetAlpha(node.Opacity);

                if (node.Tag == "button" && widget.Rect.GetComponent<Button>() == null)
                {
                    widget.Background.raycastTarget = true;
                    widget.Rect.gameObject.AddComponent<Button>().targetGraphic = widget.Background;
                }
            }

            if (!string.IsNullOrEmpty(node.ImageData))
            {
                if (widget.Image == null)
                    widget.Image = CreateGraphic<RawImage>("Image", widget.Rect);
                widget.Image.texture = GetTexture(node.ImageData);
            }

            if (!string.IsNullOrEmpty(node.Text) || widget.Text != null)
            {
                if (widget.Text == null)
                    widget.Text = CreateGraphic<Text>("Text", widget.Rect);
                widget.Text.font = font;
                widget.Text.fontSize = Mathf.Max(1, Mathf.RoundToInt(Number(node.FontSize, 14)));
                widget.Text.fontStyle = Number(node.FontWeight) >= 600 ? FontStyle.Bold : FontStyle.Normal;
                widget.Text.color = CssColor(node.Foreground);
                widget.Text.alignment = node.Tag == "button" ? TextAnchor.MiddleCenter : TextAnchor.UpperLeft;
                widget.Text.verticalOverflow = VerticalWrapMode.Overflow;
                widget.Text.text = node.Text;
            }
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
            status.font = font;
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
            if (font != null)
                Destroy(font);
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

        private static float Number(string value, float fallback = 0) =>
            float.TryParse(value?.Replace("px", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out float number) ? number : fallback;

        private static Color CssColor(string value)
        {
            Match match = rgb.Match(value ?? "");
            if (!match.Success)
                return Color.clear;
            string[] channels = match.Groups[1].Value.Split(',');
            return new Color(Number(channels[0]) / 255, Number(channels[1]) / 255, Number(channels[2]) / 255,
                channels.Length > 3 ? Number(channels[3], 1) : 1);
        }
    }
}

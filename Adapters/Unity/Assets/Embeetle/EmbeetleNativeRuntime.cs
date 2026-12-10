#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
#define EMBEETLE_ASYNC_SCHEDULER
#endif
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Embeetle.Unity
{
    internal static partial class EmbeetleNativeRuntime
    {
#if UNITY_EDITOR
        private static EditorExports exports;
#else
        private const string Library = "Embeetle";
#endif
        private const CallingConvention Cdecl = CallingConvention.Cdecl;
        private const int WebThreadStackBytes = 8 * 1024 * 1024;
        private static readonly byte[] HtmlMime = Encoding.UTF8.GetBytes("text/html; charset=utf-8");
        private static readonly UrlCallback CaptureNavigationCallback = CaptureNavigation;
        private static readonly UrlCallback CaptureNewWindowCallback = CaptureNewWindow;
        private static readonly DocumentCallback CaptureDocumentCallback = CaptureDocument;
        private static readonly FontMetricsCallback MeasureFontCallback = MeasureFont;
        private enum WebOperation { Action, Tick, Pointer, Navigation, Document, Snapshot, Stop }

        private struct FontRequest
        {
            public uint CodePoint;
            public float Size;
            public uint Style;
            public IntPtr Metrics;
        }

        private struct PointerRequest
        {
            public EmbeetleNative.PointerEvent Type;
            public int X, Y;
            public float DeltaX, DeltaY;
        }

        private static readonly object fontSubmit = new object();
        private static readonly object fontState = new object();
        private static readonly AutoResetEvent fontDone = new AutoResetEvent(false);
        private static readonly AutoResetEvent webWork = new AutoResetEvent(false);
        private static readonly AutoResetEvent requestReady = new AutoResetEvent(false);
        private static FontRequest fontRequest;
        private static bool fontPending;
        private static int fontResult;
        private static bool webDone;
        private static int operationPending;
        private static WebOperation operation;
        private static Action action;
        private static Exception operationError;
        private static int operationResult;
        private static IntPtr operationPage;
        private static PointerRequest pointer;
        private static bool takeSameWindow, deliverNewWindow;
        private static string navigation, newWindow;
        private static string documentUrl, documentTitle;
        private static EmbeetleNative.LoadedDocument? loadedDocument;
        private static int unityThreadId;
        private static Thread webThread;
        private static bool initialized;

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate void UrlCallback(IntPtr context, IntPtr url, uint length);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate void DocumentCallback(IntPtr context, IntPtr url, uint urlLength, IntPtr title, uint titleLength);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int FontMetricsCallback(IntPtr context, uint codePoint, float size, uint style, IntPtr metrics);

        [AOT.MonoPInvokeCallback(typeof(FontMetricsCallback))]
        private static int MeasureFont(IntPtr context, uint codePoint, float size, uint style, IntPtr metrics)
        {
            // 布局辅助线程也可能测量字形。一次交接一个请求，等待期间 Unity 主线程仍可处理它。
            lock (fontSubmit)
            {
                lock (fontState)
                {
                    fontRequest = new FontRequest { CodePoint = codePoint, Size = size, Style = style, Metrics = metrics };
                    fontPending = true;
                }
                requestReady.Set();
#if EMBEETLE_ASYNC_SCHEDULER
                QueueFontService();
#endif
                fontDone.WaitOne();
                return fontResult;
            }
        }

        private static bool ProcessFontRequest()
        {
            FontRequest request;
            lock (fontState)
            {
                if (!fontPending)
                    return false;
                request = fontRequest;
                fontPending = false;
            }
            fontResult = 0;
            try
            {
                if (EmbeetleUnityFont.TryMeasure(request.CodePoint, request.Size, request.Style, out var value))
                {
                    WriteMetric(request.Metrics, 0, value.Advance);
                    WriteMetric(request.Metrics, 4, value.Left);
                    WriteMetric(request.Metrics, 8, value.Top);
                    WriteMetric(request.Metrics, 12, value.Width);
                    WriteMetric(request.Metrics, 16, value.Height);
                    WriteMetric(request.Metrics, 20, value.Ascent);
                    WriteMetric(request.Metrics, 24, value.Descent);
                    WriteMetric(request.Metrics, 28, value.LineGap);
                    fontResult = 1;
                }
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            finally
            {
                fontDone.Set();
            }
            return true;
        }

        private static void WriteMetric(IntPtr target, int offset, float value) =>
            Marshal.WriteInt32(target, offset, BitConverter.SingleToInt32Bits(value));

        internal static IntPtr LoadUrl(uint pageId, uint width, uint height, string url, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            byte[] address = Encoding.UTF8.GetBytes(url);
            return OnWebThread(() => RegisterPage(CreatePageFromUrl(pageId, width, height, address, (uint)address.Length, callback, context), true));
        }

        internal static EmbeetleNative.LoadedDocument? ReadLoadedDocument(IntPtr page)
        {
#if EMBEETLE_ASYNC_SCHEDULER
            return ReadDocumentResult(page);
#else
            RunWebOperation(WebOperation.Document, page);
            var result = loadedDocument;
            loadedDocument = null;
            return result;
#endif
        }

        private static EmbeetleNative.LoadedDocument? PollLoadedDocument(IntPtr page)
        {
            int available = GetHttpResponse(page, out uint status, out uint size);
            if (available < 0)
                throw new InvalidOperationException("Embeetle 无法加载 HTTP 文档。");
            if (available == 0 || GetParsedDocument(page, CaptureDocumentCallback, IntPtr.Zero) != 1)
                return null;
            var result = new EmbeetleNative.LoadedDocument(status, size, documentUrl, documentTitle);
            documentUrl = documentTitle = null;
            return result;
        }

        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            return OnWebThread(() => RegisterPage(CreateSampler(pageId, width, height, html, (uint)html.Length, callback, context)));
        }

        internal static IntPtr CreateInteractivePage(uint pageId, uint width, uint height, string url, byte[] html, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            byte[] address = Encoding.UTF8.GetBytes(url);
            return OnWebThread(() => RegisterPage(CreatePageFromResponse(pageId, width, height, address, (uint)address.Length,
                HtmlMime, (uint)HtmlMime.Length, IntPtr.Zero, 0, html, (uint)html.Length, callback, context)));
        }

        private static IntPtr RegisterPage(IntPtr page, bool remote = false)
        {
#if EMBEETLE_ASYNC_SCHEDULER
            return TrackPage(page, remote);
#else
            return page;
#endif
        }

        internal static bool IsCssPropertySupported(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
#if UNITY_EDITOR
            EnsureInitialized();
#endif
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            return OnWebThread(() => NativeIsCssPropertySupported(bytes, (uint)bytes.Length)) != 0;
        }

        internal static (string Navigation, string NewWindow) TakeNavigationRequests(IntPtr page, bool sameWindow, bool hasNewWindowListener)
        {
#if EMBEETLE_ASYNC_SCHEDULER
            return ReadNavigationResults(page, sameWindow, hasNewWindowListener);
#else
            takeSameWindow = sameWindow;
            deliverNewWindow = hasNewWindowListener;
            RunWebOperation(WebOperation.Navigation, page);
            var result = (navigation, newWindow);
            navigation = newWindow = null;
            return result;
#endif
        }

        private static void PollNavigation(IntPtr page, bool sameWindow, bool hasNewWindowListener)
        {
            navigation = newWindow = null;
            if (sameWindow)
                ReadNavigation(page, CaptureNavigationCallback, IntPtr.Zero);
            ReadNewWindow(page, hasNewWindowListener ? CaptureNewWindowCallback : null, IntPtr.Zero);
        }

        [AOT.MonoPInvokeCallback(typeof(UrlCallback))]
        private static void CaptureNavigation(IntPtr context, IntPtr url, uint length)
        {
            navigation = DecodeUtf8(url, length);
        }

        [AOT.MonoPInvokeCallback(typeof(UrlCallback))]
        private static void CaptureNewWindow(IntPtr context, IntPtr url, uint length)
        {
            newWindow = DecodeUtf8(url, length);
        }

        [AOT.MonoPInvokeCallback(typeof(DocumentCallback))]
        private static void CaptureDocument(IntPtr context, IntPtr url, uint urlLength, IntPtr title, uint titleLength)
        {
            documentUrl = DecodeUtf8(url, urlLength);
            documentTitle = DecodeUtf8(title, titleLength);
        }

        private static string DecodeUtf8(IntPtr text, uint length)
        {
            if (length == 0)
                return string.Empty;
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(text, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void EnsureInitialized()
        {
            if (initialized)
                return;
#if UNITY_EDITOR
            throw new InvalidOperationException("请先在 Embeetle Window 的 Inspector 中加载动态库。");
#else
            uint abi = GetAbiVersion();
            if (!IsCompatibleAbi(abi))
                throw new InvalidOperationException($"Embeetle Player ABI 为 {abi}，期望 {EmbeetleNative.ExpectedAbiVersion}。");
            string directory = Path.Combine(Application.streamingAssetsPath, "Embeetle", "res");
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"找不到 Embeetle 运行资源目录 {directory}。");
            byte[] path = Encoding.UTF8.GetBytes(directory);
            if (OnWebThread(() => InitializeRuntime(path)) == 0)
                throw new InvalidOperationException("Embeetle 无法初始化 Player 运行时。");
            initialized = true;
#endif
        }

        private static bool IsCompatibleAbi(uint abi)
        {
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
            return abi == 7 || abi == EmbeetleNative.ExpectedAbiVersion;
#else
            return abi == EmbeetleNative.ExpectedAbiVersion;
#endif
        }

        private static int InitializeRuntime(byte[] path)
        {
            int result = InitializeWithFont(path, (uint)path.Length, MeasureFontCallback, IntPtr.Zero);
#if EMBEETLE_ASYNC_SCHEDULER
            if (result == 1)
                InitializeScheduler();
#endif
            return result;
        }

#if UNITY_EDITOR
        internal static bool IsInitialized => initialized;

        internal static uint StartEditor(EmbeetleEditorLibrary library, string directory)
        {
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"找不到 Embeetle 运行资源目录 {directory}。");
            uint abi = library.Bind<GetAbiVersionExport>("Embeetle_GetAbiVersion")();
            if (!IsCompatibleAbi(abi))
                throw new InvalidOperationException($"Embeetle ABI 为 {abi}，期望 {EmbeetleNative.ExpectedAbiVersion}。");

            exports = new EditorExports(library);
            try
            {
                byte[] path = Encoding.UTF8.GetBytes(directory);
                if (OnWebThread(() => InitializeRuntime(path)) == 0)
                    throw new InvalidOperationException("Embeetle 无法初始化 Editor 运行时。");
                initialized = true;
                return abi;
            }
            catch
            {
                StopWebThread();
                exports = null;
                throw;
            }
        }

        internal static void StopEditor()
        {
            if (!initialized)
                return;
            if (OnWebThread(ShutdownRuntime) != 1)
                throw new InvalidOperationException("Embeetle 页面仍在关闭，动态库保持加载。");

            StopWebThread();
            initialized = false;
            exports = null;
        }

        private static int ShutdownRuntime()
        {
            int result = Shutdown();
#if EMBEETLE_ASYNC_SCHEDULER
            if (result == 1)
                StopScheduler();
#endif
            return result;
        }

        private static void StopWebThread()
        {
            if (webThread == null)
                return;
            operation = WebOperation.Stop;
            Volatile.Write(ref operationPending, 1);
            SignalWebThread();
            webThread.Join();
            webThread = null;
        }
#endif

        private static void StartWebThread()
        {
            unityThreadId = Thread.CurrentThread.ManagedThreadId;
#if EMBEETLE_ASYNC_SCHEDULER
            unityContext = SynchronizationContext.Current ?? throw new InvalidOperationException("Embeetle 需要从 Unity 主线程启动。");
            lock (fontState)
                fontServicePosted = false;
#endif
            // LibWeb 的 JS 和布局递归需要自己的栈，不能依赖 Unity Player 主线程的栈大小。
            webThread = new Thread(WebLoop, WebThreadStackBytes)
            {
                IsBackground = true,
                Name = "Embeetle Web"
            };
            webThread.Start();
        }

        private static T OnWebThread<T>(Func<T> run)
        {
            T result = default;
            Action work = () => result = run();
            RunWebOperation(WebOperation.Action, work: work);
            return result;
        }

        private static void WebLoop()
        {
            while (true)
            {
#if EMBEETLE_ASYNC_SCHEDULER
                if (!Volatile.Read(ref eventLoopRunning))
#endif
                    webWork.WaitOne();
                if (Interlocked.Exchange(ref operationPending, 0) == 0)
                {
#if EMBEETLE_ASYNC_SCHEDULER
                    if (Volatile.Read(ref eventLoopRunning))
                        RunScheduler();
#endif
                    continue;
                }
                if (operation == WebOperation.Stop)
                    return;
                try
                {
                    switch (operation)
                    {
                        case WebOperation.Action:
                            action();
                            break;
                        case WebOperation.Tick:
                            operationResult = NativeTick();
                            break;
                        case WebOperation.Pointer:
                            operationResult = NativeSendPointer(operationPage, pointer.Type, pointer.X, pointer.Y, pointer.DeltaX, pointer.DeltaY);
                            break;
                        case WebOperation.Navigation:
                            PollNavigation(operationPage, takeSameWindow, deliverNewWindow);
                            break;
                        case WebOperation.Document:
                            loadedDocument = PollLoadedDocument(operationPage);
                            break;
                        case WebOperation.Snapshot:
                            operationResult = NativeRequestFullSnapshot(operationPage);
                            break;
                    }
                }
                catch (Exception error)
                {
                    operationError = error;
                }
                finally
                {
                    Volatile.Write(ref webDone, true);
                    requestReady.Set();
                }
            }
        }

        private static int RunWebOperation(WebOperation next, IntPtr page = default, Action work = null, PointerRequest input = default)
        {
            if (webThread == null)
                StartWebThread();
            if (Thread.CurrentThread.ManagedThreadId != unityThreadId)
                throw new InvalidOperationException("Embeetle 的 Unity 调用必须在主线程执行。");
            operation = next;
            operationPage = page;
            pointer = input;
            action = work;
            operationError = null;
            Volatile.Write(ref webDone, false);
            Volatile.Write(ref operationPending, 1);
            SignalWebThread();
            while (!Volatile.Read(ref webDone))
            {
                if (!ProcessFontRequest())
                    requestReady.WaitOne();
            }
            action = null;
            if (operationError is Exception error)
                ExceptionDispatchInfo.Capture(error).Throw();
            return operationResult;
        }

        private static void SignalWebThread()
        {
            webWork.Set();
#if EMBEETLE_ASYNC_SCHEDULER
            WakeScheduler();
#endif
        }

        internal static int SendPointer(IntPtr page, EmbeetleNative.PointerEvent type, int x, int y, float deltaX, float deltaY) =>
            RunWebOperation(WebOperation.Pointer, page, input: new PointerRequest { Type = type, X = x, Y = y, DeltaX = deltaX, DeltaY = deltaY });

        internal static int Tick()
        {
#if EMBEETLE_ASYNC_SCHEDULER
            return ScheduleFrame();
#else
            return RunWebOperation(WebOperation.Tick);
#endif
        }

        internal static int RequestFullSnapshot(IntPtr page)
        {
#if EMBEETLE_ASYNC_SCHEDULER
            return QueueSnapshot(page);
#else
            return RunWebOperation(WebOperation.Snapshot, page);
#endif
        }

        internal static void AcknowledgeAppliedFrame(IntPtr page, ulong version)
        {
#if EMBEETLE_ASYNC_SCHEDULER
            AcknowledgeFrame(page, version);
#endif
        }

        internal static int ClosePage(IntPtr page) => OnWebThread(() =>
        {
            int result = NativeClosePage(page);
#if EMBEETLE_ASYNC_SCHEDULER
            if (result == 1)
            {
                lock (hostedPages)
                    hostedPages.Remove(page);
            }
#endif
            return result;
        });

        internal static int CloseAllPages() => OnWebThread(() =>
        {
            int result = NativeCloseAllPages();
#if EMBEETLE_ASYNC_SCHEDULER
            if (result == 1)
            {
                lock (hostedPages)
                    hostedPages.Clear();
            }
#endif
            return result;
        });

#if UNITY_EDITOR
        [UnmanagedFunctionPointer(Cdecl)]
        private delegate uint GetAbiVersionExport();

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int InitializeExport(byte[] resourceDirectory, uint length, FontMetricsCallback fontMetrics, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate IntPtr CreatePageFromUrlExport(uint pageId, uint width, uint height, byte[] url, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int GetHttpResponseExport(IntPtr page, out uint status, out uint bodySize);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int GetParsedDocumentExport(IntPtr page, DocumentCallback callback, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate IntPtr CreateSamplerExport(uint pageId, uint width, uint height, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate IntPtr CreatePageFromResponseExport(uint pageId, uint width, uint height, byte[] url, uint urlLength,
            byte[] contentType, uint contentTypeLength, IntPtr csp, uint cspLength, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeIsCssPropertySupportedExport(byte[] name, uint length);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeSendPointerExport(IntPtr page, EmbeetleNative.PointerEvent type, int x, int y, float wheelX, float wheelY);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int ReadNavigationExport(IntPtr page, UrlCallback callback, IntPtr context);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeTickExport();

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeRequestFullSnapshotExport(IntPtr page);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeClosePageExport(IntPtr page);

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int NativeCloseAllPagesExport();

        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int ShutdownExport();

        private sealed class EditorExports
        {
            public readonly GetAbiVersionExport GetAbiVersion;
            public readonly InitializeExport Initialize;
            public readonly CreatePageFromUrlExport CreatePageFromUrl;
            public readonly GetHttpResponseExport GetHttpResponse;
            public readonly GetParsedDocumentExport GetParsedDocument;
            public readonly CreateSamplerExport CreateSampler;
            public readonly CreatePageFromResponseExport CreatePageFromResponse;
            public readonly NativeIsCssPropertySupportedExport NativeIsCssPropertySupported;
            public readonly NativeSendPointerExport NativeSendPointer;
            public readonly ReadNavigationExport ReadNavigation;
            public readonly ReadNavigationExport ReadNewWindow;
            public readonly NativeTickExport NativeTick;
            public readonly NativeRequestFullSnapshotExport NativeRequestFullSnapshot;
            public readonly NativeClosePageExport NativeClosePage;
            public readonly NativeCloseAllPagesExport NativeCloseAllPages;
            public readonly ShutdownExport Shutdown;
#if EMBEETLE_ASYNC_SCHEDULER
            public readonly PumpEventsExport PumpEvents;
            public readonly WakeEventsExport WakeEvents;
            public readonly RequestFrameExport RequestFrame;
            public readonly AcknowledgeFrameExport AcknowledgeFrame;
#endif

            internal EditorExports(EmbeetleEditorLibrary library)
            {
                GetAbiVersion = library.Bind<GetAbiVersionExport>("Embeetle_GetAbiVersion");
                Initialize = library.Bind<InitializeExport>("Embeetle_InitializeWithFont");
                CreatePageFromUrl = library.Bind<CreatePageFromUrlExport>("Embeetle_CreatePageFromUrl");
                GetHttpResponse = library.Bind<GetHttpResponseExport>("Embeetle_GetHttpResponse");
                GetParsedDocument = library.Bind<GetParsedDocumentExport>("Embeetle_GetParsedDocument");
                CreateSampler = library.Bind<CreateSamplerExport>("Embeetle_CreatePage");
                CreatePageFromResponse = library.Bind<CreatePageFromResponseExport>("Embeetle_CreatePageFromResponse");
                NativeIsCssPropertySupported = library.Bind<NativeIsCssPropertySupportedExport>("Embeetle_IsCssPropertySupported");
                NativeSendPointer = library.Bind<NativeSendPointerExport>("Embeetle_SendPointer");
                ReadNavigation = library.Bind<ReadNavigationExport>("Embeetle_TakeNavigation");
                ReadNewWindow = library.Bind<ReadNavigationExport>("Embeetle_TakeNewWindowRequest");
                NativeTick = library.Bind<NativeTickExport>("Embeetle_Tick");
                NativeRequestFullSnapshot = library.Bind<NativeRequestFullSnapshotExport>("Embeetle_RequestFullSnapshot");
                NativeClosePage = library.Bind<NativeClosePageExport>("Embeetle_ClosePage");
                NativeCloseAllPages = library.Bind<NativeCloseAllPagesExport>("Embeetle_CloseAllPages");
                Shutdown = library.Bind<ShutdownExport>("Embeetle_Shutdown");
#if EMBEETLE_ASYNC_SCHEDULER
                PumpEvents = library.Bind<PumpEventsExport>("Embeetle_PumpEvents");
                WakeEvents = library.Bind<WakeEventsExport>("Embeetle_WakeEvents");
                RequestFrame = library.Bind<RequestFrameExport>("Embeetle_RequestFrame");
                AcknowledgeFrame = library.Bind<AcknowledgeFrameExport>("Embeetle_AcknowledgeFrame");
#endif
            }
        }

        internal static uint GetAbiVersion()
        {
            EnsureInitialized();
            return exports.GetAbiVersion();
        }
        private static int InitializeWithFont(byte[] resourceDirectory, uint length, FontMetricsCallback fontMetrics, IntPtr context) =>
            exports.Initialize(resourceDirectory, length, fontMetrics, context);
        private static IntPtr CreatePageFromUrl(uint pageId, uint width, uint height, byte[] url, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context) => exports.CreatePageFromUrl(pageId, width, height, url, length, callback, context);
        private static int GetHttpResponse(IntPtr page, out uint status, out uint bodySize) => exports.GetHttpResponse(page, out status, out bodySize);
        private static int GetParsedDocument(IntPtr page, DocumentCallback callback, IntPtr context) => exports.GetParsedDocument(page, callback, context);
        private static IntPtr CreateSampler(uint pageId, uint width, uint height, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context) => exports.CreateSampler(pageId, width, height, html, length, callback, context);
        private static IntPtr CreatePageFromResponse(uint pageId, uint width, uint height, byte[] url, uint urlLength,
            byte[] contentType, uint contentTypeLength, IntPtr csp, uint cspLength, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context) => exports.CreatePageFromResponse(pageId, width, height, url, urlLength, contentType, contentTypeLength, csp, cspLength, html, length, callback, context);
        private static int NativeIsCssPropertySupported(byte[] name, uint length) => exports.NativeIsCssPropertySupported(name, length);
        private static int NativeSendPointer(IntPtr page, EmbeetleNative.PointerEvent type, int x, int y, float wheelX, float wheelY) => exports.NativeSendPointer(page, type, x, y, wheelX, wheelY);
        private static int ReadNavigation(IntPtr page, UrlCallback callback, IntPtr context) => exports.ReadNavigation(page, callback, context);
        private static int ReadNewWindow(IntPtr page, UrlCallback callback, IntPtr context) => exports.ReadNewWindow(page, callback, context);
        private static int NativeTick() => exports.NativeTick();
        private static int NativeRequestFullSnapshot(IntPtr page) => exports.NativeRequestFullSnapshot(page);
        private static int NativeClosePage(IntPtr page) => exports.NativeClosePage(page);
        private static int NativeCloseAllPages() => exports.NativeCloseAllPages();
        private static int Shutdown() => exports.Shutdown();
#else
        [DllImport(Library, EntryPoint = "Embeetle_GetAbiVersion", CallingConvention = Cdecl)]
        internal static extern uint GetAbiVersion();

        [DllImport(Library, EntryPoint = "Embeetle_InitializeWithFont", CallingConvention = Cdecl)]
        private static extern int InitializeWithFont(byte[] resourceDirectory, uint length, FontMetricsCallback fontMetrics, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_CreatePageFromUrl", CallingConvention = Cdecl)]
        private static extern IntPtr CreatePageFromUrl(uint pageId, uint width, uint height, byte[] url, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_GetHttpResponse", CallingConvention = Cdecl)]
        private static extern int GetHttpResponse(IntPtr page, out uint status, out uint bodySize);

        [DllImport(Library, EntryPoint = "Embeetle_GetParsedDocument", CallingConvention = Cdecl)]
        private static extern int GetParsedDocument(IntPtr page, DocumentCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_CreatePage", CallingConvention = Cdecl)]
        private static extern IntPtr CreateSampler(uint pageId, uint width, uint height, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_CreatePageFromResponse", CallingConvention = Cdecl)]
        private static extern IntPtr CreatePageFromResponse(uint pageId, uint width, uint height, byte[] url, uint urlLength,
            byte[] contentType, uint contentTypeLength, IntPtr csp, uint cspLength, byte[] html, uint length,
            EmbeetleNative.BatchCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_IsCssPropertySupported", CallingConvention = Cdecl)]
        private static extern int NativeIsCssPropertySupported(byte[] name, uint length);

        [DllImport(Library, EntryPoint = "Embeetle_SendPointer", CallingConvention = Cdecl)]
        private static extern int NativeSendPointer(IntPtr page, EmbeetleNative.PointerEvent type, int x, int y, float wheelX, float wheelY);

        [DllImport(Library, EntryPoint = "Embeetle_TakeNavigation", CallingConvention = Cdecl)]
        private static extern int ReadNavigation(IntPtr page, UrlCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_TakeNewWindowRequest", CallingConvention = Cdecl)]
        private static extern int ReadNewWindow(IntPtr page, UrlCallback callback, IntPtr context);

        [DllImport(Library, EntryPoint = "Embeetle_Tick", CallingConvention = Cdecl)]
        private static extern int NativeTick();

        [DllImport(Library, EntryPoint = "Embeetle_RequestFullSnapshot", CallingConvention = Cdecl)]
        private static extern int NativeRequestFullSnapshot(IntPtr page);

        [DllImport(Library, EntryPoint = "Embeetle_ClosePage", CallingConvention = Cdecl)]
        private static extern int NativeClosePage(IntPtr page);

        [DllImport(Library, EntryPoint = "Embeetle_CloseAllPages", CallingConvention = Cdecl)]
        private static extern int NativeCloseAllPages();
#endif
    }
}
#endif

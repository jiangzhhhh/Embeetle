#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Embeetle.Unity
{
    internal static class EmbeetleNativeRuntime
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
        private static readonly DocumentCallback CaptureDocumentCallback = CaptureDocument;
        private static readonly FontMetricsCallback MeasureFontCallback = MeasureFont;
        private static readonly ConcurrentQueue<Action> unityRequests = new ConcurrentQueue<Action>();
        private static readonly AutoResetEvent requestReady = new AutoResetEvent(false);
        private static int unityThreadId;
        private static BlockingCollection<Action> requests;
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
            try
            {
                var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                unityRequests.Enqueue(() =>
                {
                    try
                    {
                        bool measured = EmbeetleUnityFont.TryMeasure(codePoint, size, style, out var value);
                        if (measured)
                            Marshal.StructureToPtr(value, metrics, false);
                        result.SetResult(measured ? 1 : 0);
                    }
                    catch (Exception error)
                    {
                        result.SetException(error);
                    }
                });
                requestReady.Set();
                return result.Task.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return 0;
            }
        }

        internal static IntPtr LoadUrl(uint pageId, uint width, uint height, string url, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            byte[] address = Encoding.UTF8.GetBytes(url);
            return OnWebThread(() => CreatePageFromUrl(pageId, width, height, address, (uint)address.Length, callback, context));
        }

        internal static EmbeetleNative.LoadedDocument? ReadLoadedDocument(IntPtr page)
        {
            return OnWebThread<EmbeetleNative.LoadedDocument?>(() =>
            {
                int available = GetHttpResponse(page, out uint status, out uint size);
                if (available < 0)
                    throw new InvalidOperationException("Embeetle 无法加载 HTTP 文档。");
                if (available == 0)
                    return null;

                var fields = new string[2];
                var handle = GCHandle.Alloc(fields);
                try
                {
                    if (GetParsedDocument(page, CaptureDocumentCallback, GCHandle.ToIntPtr(handle)) != 1)
                        return null;
                    return new EmbeetleNative.LoadedDocument(status, size, fields[0], fields[1]);
                }
                finally
                {
                    handle.Free();
                }
            });
        }

        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            return OnWebThread(() => CreateSampler(pageId, width, height, html, (uint)html.Length, callback, context));
        }

        internal static IntPtr CreateInteractivePage(uint pageId, uint width, uint height, string url, byte[] html, EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            EnsureInitialized();
            byte[] address = Encoding.UTF8.GetBytes(url);
            return OnWebThread(() => CreatePageFromResponse(pageId, width, height, address, (uint)address.Length,
                HtmlMime, (uint)HtmlMime.Length, IntPtr.Zero, 0, html, (uint)html.Length, callback, context));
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

        internal static string TakeNavigation(IntPtr page)
            => OnWebThread(() => ReadNavigationOnWebThread(page));

        private static string ReadNavigationOnWebThread(IntPtr page)
        {
            var result = new string[1];
            var handle = GCHandle.Alloc(result);
            try
            {
                ReadNavigation(page, CaptureNavigationCallback, GCHandle.ToIntPtr(handle));
                return result[0];
            }
            finally
            {
                handle.Free();
            }
        }

        [AOT.MonoPInvokeCallback(typeof(UrlCallback))]
        private static void CaptureNavigation(IntPtr context, IntPtr url, uint length)
        {
            var result = (string[])GCHandle.FromIntPtr(context).Target;
            result[0] = DecodeUtf8(url, length);
        }

        [AOT.MonoPInvokeCallback(typeof(DocumentCallback))]
        private static void CaptureDocument(IntPtr context, IntPtr url, uint urlLength, IntPtr title, uint titleLength)
        {
            var result = (string[])GCHandle.FromIntPtr(context).Target;
            result[0] = DecodeUtf8(url, urlLength);
            result[1] = DecodeUtf8(title, titleLength);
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
            if (abi != EmbeetleNative.ExpectedAbiVersion)
                throw new InvalidOperationException($"Embeetle Player ABI 为 {abi}，期望 {EmbeetleNative.ExpectedAbiVersion}。");
            string directory = Path.Combine(Application.streamingAssetsPath, "Embeetle", "res");
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"找不到 Embeetle 运行资源目录 {directory}。");
            byte[] path = Encoding.UTF8.GetBytes(directory);
            if (OnWebThread(() => InitializeWithFont(path, (uint)path.Length, MeasureFontCallback, IntPtr.Zero)) == 0)
                throw new InvalidOperationException("Embeetle 无法初始化 Player 运行时。");
            initialized = true;
#endif
        }

#if UNITY_EDITOR
        internal static bool IsInitialized => initialized;

        internal static uint StartEditor(EmbeetleEditorLibrary library, string directory)
        {
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"找不到 Embeetle 运行资源目录 {directory}。");
            uint abi = library.Bind<GetAbiVersionExport>("Embeetle_GetAbiVersion")();
            if (abi != EmbeetleNative.ExpectedAbiVersion)
                throw new InvalidOperationException($"Embeetle ABI 为 {abi}，期望 {EmbeetleNative.ExpectedAbiVersion}。");

            exports = new EditorExports(library);
            try
            {
                byte[] path = Encoding.UTF8.GetBytes(directory);
                if (OnWebThread(() => InitializeWithFont(path, (uint)path.Length, MeasureFontCallback, IntPtr.Zero)) == 0)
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
            if (OnWebThread(Shutdown) != 1)
                throw new InvalidOperationException("Embeetle 页面仍在关闭，动态库保持加载。");

            StopWebThread();
            initialized = false;
            exports = null;
        }

        private static void StopWebThread()
        {
            if (requests == null)
                return;
            requests.CompleteAdding();
            webThread.Join();
            requests.Dispose();
            requests = null;
            webThread = null;
        }
#endif

        private static void StartWebThread()
        {
            unityThreadId = Thread.CurrentThread.ManagedThreadId;
            requests = new BlockingCollection<Action>();
            BlockingCollection<Action> queue = requests;
            // LibWeb 的 JS 和布局递归需要自己的栈，不能依赖 Unity Player 主线程的栈大小。
            webThread = new Thread(() =>
            {
                foreach (Action request in queue.GetConsumingEnumerable())
                    request();
            }, WebThreadStackBytes)
            {
                IsBackground = true,
                Name = "Embeetle Web"
            };
            webThread.Start();
        }

        private static T OnWebThread<T>(Func<T> run)
        {
            // Unity 等待 Web 调用时同时处理字形查询，避免两个线程相互等待。
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (requests == null)
                StartWebThread();
            if (Thread.CurrentThread.ManagedThreadId != unityThreadId)
                throw new InvalidOperationException("Embeetle 的 Unity 调用必须在主线程执行。");
            requests.Add(() =>
            {
                try
                {
                    result.SetResult(run());
                }
                catch (Exception error)
                {
                    result.SetException(error);
                }
                finally
                {
                    requestReady.Set();
                }
            });
            while (!result.Task.IsCompleted)
            {
                if (unityRequests.TryDequeue(out Action request))
                    request();
                else
                    requestReady.WaitOne();
            }
            return result.Task.GetAwaiter().GetResult();
        }

        internal static int SendPointer(IntPtr page, EmbeetleNative.PointerEvent type, int x, int y, float wheelX, float wheelY) =>
            OnWebThread(() => NativeSendPointer(page, type, x, y, wheelX, wheelY));

        internal static int Tick() => OnWebThread(NativeTick);
        internal static int RequestFullSnapshot(IntPtr page) => OnWebThread(() => NativeRequestFullSnapshot(page));
        internal static int ClosePage(IntPtr page) => OnWebThread(() => NativeClosePage(page));
        internal static int CloseAllPages() => OnWebThread(NativeCloseAllPages);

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
            public readonly NativeTickExport NativeTick;
            public readonly NativeRequestFullSnapshotExport NativeRequestFullSnapshot;
            public readonly NativeClosePageExport NativeClosePage;
            public readonly NativeCloseAllPagesExport NativeCloseAllPages;
            public readonly ShutdownExport Shutdown;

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
                NativeTick = library.Bind<NativeTickExport>("Embeetle_Tick");
                NativeRequestFullSnapshot = library.Bind<NativeRequestFullSnapshotExport>("Embeetle_RequestFullSnapshot");
                NativeClosePage = library.Bind<NativeClosePageExport>("Embeetle_ClosePage");
                NativeCloseAllPages = library.Bind<NativeCloseAllPagesExport>("Embeetle_CloseAllPages");
                Shutdown = library.Bind<ShutdownExport>("Embeetle_Shutdown");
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

using System;
using System.Runtime.InteropServices;
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System.IO;
using UnityEngine;
#endif

namespace Embeetle.Unity
{
    public static class EmbeetleNative
    {
        public const uint ExpectedAbiVersion = 8;

        internal enum PointerEvent : uint { Down = 1, Up, Wheel, Cancel }

        internal readonly struct LoadedDocument
        {
            public readonly uint HttpStatus;
            public readonly uint ResponseBytes;
            public readonly string Url;
            public readonly string Title;

            internal LoadedDocument(uint httpStatus, uint responseBytes, string url, string title)
            {
                HttpStatus = httpStatus;
                ResponseBytes = responseBytes;
                Url = url;
                Title = title;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void BatchCallback(IntPtr context, uint pageId, ulong baseVersion, ulong version, IntPtr bytes, uint length);

#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
        internal static string RepositoryPath(string relativePath) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "../../..", relativePath));

#endif

#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, BatchCallback callback, IntPtr context) =>
            EmbeetleNativeRuntime.CreatePage(pageId, width, height, html, callback, context);

        internal static IntPtr CreateInteractivePage(uint pageId, uint width, uint height, string url, byte[] html, BatchCallback callback, IntPtr context) =>
            EmbeetleNativeRuntime.CreateInteractivePage(pageId, width, height, url, html, callback, context);

        internal static IntPtr LoadUrl(uint pageId, uint width, uint height, string url, BatchCallback callback, IntPtr context) =>
            EmbeetleNativeRuntime.LoadUrl(pageId, width, height, url, callback, context);

        internal static LoadedDocument? ReadLoadedDocument(IntPtr page) => EmbeetleNativeRuntime.ReadLoadedDocument(page);

        internal static bool SendPointer(IntPtr page, PointerEvent type, int x, int y, float wheelX, float wheelY) =>
            EmbeetleNativeRuntime.SendPointer(page, type, x, y, wheelX, wheelY) != 0;
        internal static (string Navigation, string NewWindow) TakeNavigationRequests(IntPtr page, bool sameWindow, bool hasNewWindowListener) =>
            EmbeetleNativeRuntime.TakeNavigationRequests(page, sameWindow, hasNewWindowListener);

        internal static int Tick() => EmbeetleNativeRuntime.Tick();
        internal static int RequestFullSnapshot(IntPtr page) => EmbeetleNativeRuntime.RequestFullSnapshot(page);
        internal static void AcknowledgeFrame(IntPtr page, ulong version) => EmbeetleNativeRuntime.AcknowledgeAppliedFrame(page, version);
#if UNITY_EDITOR
        internal static int ClosePage(IntPtr page) => EmbeetleDllLoader.LoadedAbiVersion.HasValue ? EmbeetleNativeRuntime.ClosePage(page) : 1;
        internal static int CloseAllPages() => EmbeetleDllLoader.LoadedAbiVersion.HasValue ? EmbeetleNativeRuntime.CloseAllPages() : 1;
#else
        internal static int ClosePage(IntPtr page) => EmbeetleNativeRuntime.ClosePage(page);
        internal static int CloseAllPages() => EmbeetleNativeRuntime.CloseAllPages();
#endif
        public static uint GetAbiVersion() => EmbeetleNativeRuntime.GetAbiVersion();
        public static bool IsCssPropertySupported(string name) => EmbeetleNativeRuntime.IsCssPropertySupported(name);
#else
        private static PlatformNotSupportedException Unsupported() =>
            new PlatformNotSupportedException("Embeetle DLL Loader 支持 Windows 和 macOS Unity Editor。");

        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, BatchCallback callback, IntPtr context) =>
            throw Unsupported();

        internal static IntPtr LoadUrl(uint pageId, uint width, uint height, string url, BatchCallback callback, IntPtr context) =>
            throw Unsupported();

        internal static IntPtr CreateInteractivePage(uint pageId, uint width, uint height, string url, byte[] html, BatchCallback callback, IntPtr context) =>
            throw Unsupported();

        internal static LoadedDocument? ReadLoadedDocument(IntPtr page) => throw Unsupported();

        internal static bool SendPointer(IntPtr page, PointerEvent type, int x, int y, float wheelX, float wheelY) =>
            throw Unsupported();
        internal static (string Navigation, string NewWindow) TakeNavigationRequests(IntPtr page, bool sameWindow, bool hasNewWindowListener) => default;

        internal static int Tick() => throw Unsupported();

        internal static int RequestFullSnapshot(IntPtr page) => throw Unsupported();

        internal static void AcknowledgeFrame(IntPtr page, ulong version) { }

        internal static int ClosePage(IntPtr page) => 1;

        internal static int CloseAllPages() => 1;

        public static uint GetAbiVersion() => throw Unsupported();

        public static bool IsCssPropertySupported(string name) => string.IsNullOrEmpty(name) ? false : throw Unsupported();
#endif
    }
}

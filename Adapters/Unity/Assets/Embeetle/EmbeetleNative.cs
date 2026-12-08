using System;
using System.Runtime.InteropServices;
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System.IO;
using System.Text;
using UnityEngine;
#endif

namespace Embeetle.Unity
{
    public static class EmbeetleNative
    {
        public const uint ExpectedAbiVersion = 2;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void BatchCallback(IntPtr context, uint pageId, ulong baseVersion, ulong version, IntPtr bytes, uint length);

#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
        internal static string RepositoryPath(string relativePath) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "../../..", relativePath));

        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, BatchCallback callback, IntPtr context) =>
            EmbeetleDllLoader.Worker.CreatePage(pageId, width, height, html, callback, context);

        internal static int Tick() => EmbeetleDllLoader.Worker.Tick();

        internal static int RequestFullSnapshot(IntPtr page) =>
            EmbeetleDllLoader.Worker.PageCommand(EmbeetleDllWorker.Command.Snapshot, page);

        internal static int ClosePage(IntPtr page) => EmbeetleDllLoader.ActiveWorker?.ClosePage(page) ?? 1;

        internal static int CloseAllPages() => EmbeetleDllLoader.ActiveWorker?.CloseAllPages() ?? 1;

        public static uint GetAbiVersion() => EmbeetleDllLoader.Worker.AbiVersion;

        public static bool IsCssPropertySupported(string name) =>
            !string.IsNullOrEmpty(name) && EmbeetleDllLoader.Worker.IsCssPropertySupported(Encoding.UTF8.GetBytes(name));
#else
        private static PlatformNotSupportedException Unsupported() =>
            new PlatformNotSupportedException("Embeetle DLL Loader 支持 Windows 和 macOS Unity Editor。");

        internal static IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html, BatchCallback callback, IntPtr context) =>
            throw Unsupported();

        internal static int Tick() => throw Unsupported();

        internal static int RequestFullSnapshot(IntPtr page) => throw Unsupported();

        internal static int ClosePage(IntPtr page) => 1;

        internal static int CloseAllPages() => 1;

        public static uint GetAbiVersion() => throw Unsupported();

        public static bool IsCssPropertySupported(string name) => string.IsNullOrEmpty(name) ? false : throw Unsupported();
#endif
    }
}

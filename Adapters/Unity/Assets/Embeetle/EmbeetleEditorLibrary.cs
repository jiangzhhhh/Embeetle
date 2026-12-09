#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Embeetle.Unity
{
    internal sealed class EmbeetleEditorLibrary : IDisposable
    {
#if UNITY_EDITOR_WIN
        internal const string BuildLibrary = "Build/embeetle-windows/sdk/Embeetle.dll";
        internal const string ProjectLibrary = "Plugins/x86_64/Embeetle.dll";
        internal const string Extension = "dll";
#else
        internal const string BuildLibrary = "Build/embeetle-macos/sdk/libEmbeetle.dylib";
        internal const string ProjectLibrary = "Plugins/macOS/libEmbeetle.dylib";
        internal const string Extension = "dylib";
#endif

        private readonly string staging;
        private IntPtr handle;
        internal string Path { get; }
        internal uint AbiVersion { get; }

        internal EmbeetleEditorLibrary(string path)
        {
            Path = System.IO.Path.GetFullPath(path);
            if (!File.Exists(Path))
                throw new FileNotFoundException("找不到 Embeetle 动态库，请先构建 SDK。", Path);

            string directory = System.IO.Path.GetDirectoryName(Path);
#if UNITY_EDITOR_WIN
            // Windows 会优先复用进程中已加载的同名依赖。先检查旧运行库，避免新入口绑定到旧 ABI。
            CheckForLoadedRuntime(System.IO.Path.GetFileName(Path));
            foreach (string dependency in Directory.EnumerateFiles(directory, "lagom-*.dll"))
                CheckForLoadedRuntime(System.IO.Path.GetFileName(dependency));
#endif
            staging = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "../Temp", "Embeetle-" + Guid.NewGuid().ToString("N")));
            try
            {
                Directory.CreateDirectory(staging);
                foreach (string library in Directory.EnumerateFiles(directory, "*." + Extension))
                    File.Copy(library, System.IO.Path.Combine(staging, System.IO.Path.GetFileName(library)));
                handle = OpenLibrary(System.IO.Path.Combine(staging, System.IO.Path.GetFileName(Path)));
                string resources = System.IO.Path.Combine(Application.streamingAssetsPath, "Embeetle", "res");
                if (!Directory.Exists(resources))
                    resources = EmbeetleNative.RepositoryPath("Base/res");
                AbiVersion = EmbeetleNativeRuntime.StartEditor(this, resources);
            }
            catch
            {
                ReleaseLibrary();
                throw;
            }
        }

        internal T Bind<T>(string name) where T : Delegate
        {
#if UNITY_EDITOR_WIN
            IntPtr symbol = GetProcAddress(handle, name);
#else
            IntPtr symbol = dlsym(handle, name);
#endif
            if (symbol == IntPtr.Zero)
                throw new EntryPointNotFoundException($"Embeetle SDK 缺少 {name}，请重新构建 SDK。");
            return Marshal.GetDelegateForFunctionPointer<T>(symbol);
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
                EmbeetleNativeRuntime.StopEditor();
            ReleaseLibrary();
        }

        private void ReleaseLibrary()
        {
            if (handle != IntPtr.Zero)
            {
#if UNITY_EDITOR_WIN
                if (!FreeLibrary(handle))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
#else
                if (dlclose(handle) != 0)
                    throw new InvalidOperationException(Marshal.PtrToStringAnsi(dlerror()));
#endif
                handle = IntPtr.Zero;
            }
#if UNITY_EDITOR_WIN
            string entry = System.IO.Path.Combine(staging, System.IO.Path.GetFileName(Path));
            string web = System.IO.Path.Combine(staging, "lagom-web.dll");
            if (GetModuleHandleW(entry) != IntPtr.Zero || GetModuleHandleW(web) != IntPtr.Zero)
                throw new InvalidOperationException("Embeetle 或 LibWeb 仍被 Editor 持有，暂时无法换库。");
#endif
            CleanupStaging(staging, 3);
        }

        private static void CleanupStaging(string directory, int retries)
        {
            if (!Directory.Exists(directory))
                return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
#if UNITY_EDITOR_WIN
                    // OpenSSL 等共享组件可能留到进程退出。
                    if (GetModuleHandleW(file) != IntPtr.Zero)
                        continue;
#endif
                    File.Delete(file);
                }
                using (var remaining = Directory.EnumerateFileSystemEntries(directory).GetEnumerator())
                {
                    if (remaining.MoveNext())
                        return;
                }
                Directory.Delete(directory);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                // 运行时已经卸载。文件可能还在被其他进程读取，下一帧再清理。
                if (retries > 0)
                    EditorApplication.delayCall += () => CleanupStaging(directory, retries - 1);
                else
                    Debug.LogWarning($"Embeetle 临时文件仍被占用。{directory}");
            }
        }

        private static IntPtr OpenLibrary(string path)
        {
#if UNITY_EDITOR_WIN
            const uint SearchDllLoadDir = 0x100;
            const uint SearchDefaultDirs = 0x1000;
            IntPtr library = LoadLibraryExW(path, IntPtr.Zero, SearchDllLoadDir | SearchDefaultDirs);
            if (library == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法加载 Embeetle SDK {path}");
#else
            const int LoadNowAndLocal = 0x2 | 0x4;
            IntPtr library = dlopen(path, LoadNowAndLocal);
            if (library == IntPtr.Zero)
                throw new InvalidOperationException(Marshal.PtrToStringAnsi(dlerror()));
#endif
            return library;
        }

#if UNITY_EDITOR_WIN
        private static void CheckForLoadedRuntime(string name)
        {
            IntPtr module = GetModuleHandleW(name);
            if (module == IntPtr.Zero)
                return;

            var path = new StringBuilder(32768);
            int length = GetModuleFileNameW(module, path, path.Capacity);
            string loaded = length > 0 && length < path.Capacity ? path.ToString() : name;
            throw new InvalidOperationException($"当前 Editor 进程仍持有 Embeetle 运行库 {loaded}。请保存工程，退出并重新打开 Unity Editor，再用 Inspector 的「加载 SDK」加载。");
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr module);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string path);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetModuleFileNameW(IntPtr module, StringBuilder path, int capacity);
#else
        private const string LibSystem = "libSystem.B.dylib";

        [DllImport(LibSystem)]
        private static extern IntPtr dlopen(string path, int flags);

        [DllImport(LibSystem)]
        private static extern IntPtr dlsym(IntPtr module, string name);

        [DllImport(LibSystem)]
        private static extern int dlclose(IntPtr module);

        [DllImport(LibSystem)]
        private static extern IntPtr dlerror();
#endif
    }
}
#endif

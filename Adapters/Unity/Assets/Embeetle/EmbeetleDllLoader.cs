#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Embeetle.Unity
{
    [InitializeOnLoad]
    internal static class EmbeetleDllLoader
    {
        private const string LoadMenu = "Embeetle/DLL Loader/Load Build";
        private const string ChooseMenu = "Embeetle/DLL Loader/Load From File...";
        private const string ReloadMenu = "Embeetle/DLL Loader/Reload";
        private const string UnloadMenu = "Embeetle/DLL Loader/Unload";
        private static EmbeetleDllWorker worker;
        private static (EmbeetleWindow Window, string Url)[] suspendedWindows;

        internal static EmbeetleDllWorker ActiveWorker => worker?.IsRunning == true ? worker : null;
        internal static EmbeetleDllWorker Worker => ActiveWorker ??
            throw new InvalidOperationException("请先通过 Embeetle/DLL Loader 加载 DLL。");

        static EmbeetleDllLoader()
        {
            AssemblyReloadEvents.beforeAssemblyReload += StopWorker;
            EditorApplication.quitting += StopWorker;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode)
                    StopWorker();
            };
        }

        [MenuItem(LoadMenu, false, 20)]
        private static void LoadBuild() => TryLoad(EmbeetleNative.RepositoryPath(EmbeetleDllWorker.DefaultLibrary));

        [MenuItem(ChooseMenu, false, 21)]
        private static void ChooseDll()
        {
            string directory = Path.GetDirectoryName(worker?.DllPath ??
                EmbeetleNative.RepositoryPath(EmbeetleDllWorker.DefaultLibrary));
            string path = EditorUtility.OpenFilePanel("选择 Embeetle 动态库", directory, EmbeetleDllWorker.LibraryExtension);
            if (!string.IsNullOrEmpty(path))
                TryLoad(path);
        }

        [MenuItem(ReloadMenu, false, 22)]
        private static void Reload() => TryLoad(worker.DllPath);

        [MenuItem(UnloadMenu, false, 23)]
        private static void Unload()
        {
            try
            {
                suspendedWindows = CloseWindows(false);
                StopWorker(false);
                Debug.Log("Embeetle DLL 已卸载。");
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
        }

        [MenuItem(LoadMenu, true)]
        [MenuItem(ChooseMenu, true)]
        private static bool ValidateLoad() => EditorApplication.isPlaying;

        [MenuItem(ReloadMenu, true)]
        [MenuItem(UnloadMenu, true)]
        private static bool ValidateReload() => ValidateLoad() && worker != null;

        private static void TryLoad(string path)
        {
            EmbeetleDllWorker replacement = null;
            try
            {
                replacement = new EmbeetleDllWorker(path);
                var windows = suspendedWindows ?? CloseWindows(worker == null || ActiveWorker == null);
                StopWorker(false);
                worker = replacement;
                replacement = null;
                suspendedWindows = null;
                Debug.Log($"Embeetle DLL 已加载，ABI {worker.AbiVersion}，进程 {worker.ProcessId}，{worker.DllPath}");
                foreach (var entry in windows)
                {
                    if (entry.Window != null && entry.Window.isActiveAndEnabled)
                        entry.Window.Open(entry.Url);
                }
            }
            catch (Exception error)
            {
                Debug.LogException(error);
            }
            finally
            {
                replacement?.Dispose();
            }
        }

        private static (EmbeetleWindow Window, string Url)[] CloseWindows(bool openOnStart)
        {
            var windows = UnityEngine.Object.FindObjectsOfType<EmbeetleWindow>()
                .Where(window => window.IsOpen || window.IsLoading || (openOnStart && window.OpenOnStart))
                .Select(window => (Window: window, Url: window.Url ?? window.InitialUrl)).ToArray();
            foreach (var entry in windows)
            {
                if (entry.Window.IsOpen || entry.Window.IsLoading)
                    entry.Window.Close();
            }
            return windows;
        }

        private static void StopWorker() => StopWorker(true);

        private static void StopWorker(bool clearWindows)
        {
            if (clearWindows)
                suspendedWindows = null;
            if (worker == null)
                return;
            try
            {
                EmbeetlePageSession.CloseAll();
            }
            finally
            {
                worker.Dispose();
                worker = null;
            }
        }
    }
}
#endif

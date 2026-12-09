#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Embeetle.Unity
{
    [InitializeOnLoad]
    public static class EmbeetleDllLoader
    {
        private static EmbeetleEditorLibrary library;

        public static string SelectedLibraryPath => library?.Path;
        public static uint? LoadedAbiVersion => EmbeetleNativeRuntime.IsInitialized ? library?.AbiVersion : null;
        public static string LastError { get; private set; }
        public static bool HasOpenPages => EmbeetlePageSession.HasOpenPages;

        static EmbeetleDllLoader()
        {
            AssemblyReloadEvents.beforeAssemblyReload += StopRuntime;
            EditorApplication.quitting += StopRuntime;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode)
                    StopRuntime();
            };
        }

        public static void LoadDefault()
        {
            string path = Path.Combine(Application.dataPath, EmbeetleEditorLibrary.ProjectLibrary);
            if (File.Exists(path))
                TryLoad(path);
            else
                LoadBuild();
        }

        public static void LoadBuild() => TryLoad(EmbeetleNative.RepositoryPath(EmbeetleEditorLibrary.BuildLibrary));

        public static void LoadFromFile()
        {
            if (!EditorApplication.isPlaying || library != null)
                return;
            string directory = Path.GetDirectoryName(EmbeetleNative.RepositoryPath(EmbeetleEditorLibrary.BuildLibrary));
            if (!Directory.Exists(directory))
                directory = Path.GetDirectoryName(Path.Combine(Application.dataPath, EmbeetleEditorLibrary.ProjectLibrary));
            string path = EditorUtility.OpenFilePanel("选择 Embeetle 动态库", directory, EmbeetleEditorLibrary.Extension);
            if (!string.IsNullOrEmpty(path))
                TryLoad(path);
        }

        public static void Unload()
        {
            if (!EditorApplication.isPlaying || library == null)
                return;
            if (HasOpenPages)
            {
                LastError = "请先关闭所有 Embeetle 页面，再卸载动态库。";
                return;
            }
            try
            {
                StopRuntime();
                Debug.Log("Embeetle DLL 已卸载。");
            }
            catch (Exception error)
            {
                LastError = error.Message;
                Debug.LogException(error);
            }
        }

        private static void TryLoad(string path)
        {
            if (!EditorApplication.isPlaying)
                return;
            if (library != null)
            {
                LastError = "请先卸载当前的 Embeetle 动态库。";
                return;
            }
            LastError = null;
            try
            {
                library = new EmbeetleEditorLibrary(path);
            }
            catch (Exception error)
            {
                LastError = error.Message;
                Debug.LogException(error);
            }
            if (library == null)
                return;
            Debug.Log($"Embeetle DLL 已在 Editor 进程加载，ABI {library.AbiVersion}，{library.Path}");
            foreach (var window in UnityEngine.Object.FindObjectsOfType<EmbeetleWindow>().Where(window => window.OpenOnStart && window.isActiveAndEnabled))
                window.Open(window.InitialUrl);
        }

        private static void StopRuntime()
        {
            LastError = null;
            if (library == null)
                return;
            EmbeetlePageSession.CloseAll();
            library.Dispose();
            library = null;
        }
    }
}
#endif

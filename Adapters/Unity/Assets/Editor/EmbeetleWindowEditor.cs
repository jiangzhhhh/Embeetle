using Embeetle.Unity;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(EmbeetleWindow))]
public sealed class EmbeetleWindowEditor : Editor
{
    public override bool RequiresConstantRepaint() => EditorApplication.isPlaying;

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        EditorGUILayout.PropertyField(serializedObject.FindProperty("initialUrl"), new GUIContent("初始 URL"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("openOnStart"), new GUIContent("启动时打开"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("showSamplerStatus"), new GUIContent("在画面中显示状态"));
        serializedObject.ApplyModifiedProperties();

        bool libraryLoaded = DrawLibraryControls();
        var window = (EmbeetleWindow)target;
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("窗口状态", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("窗口 ID", window.WindowId.ToString());
        string state = window.DocumentPresentationStatus ??
            (window.IsOpen ? "已打开" : window.IsLoading ? "正在加载" : string.IsNullOrEmpty(window.LastError) ? "已关闭" : "打开失败");
        EditorGUILayout.LabelField("状态", state);
        EditorGUILayout.LabelField("当前 URL");
        EditorGUILayout.SelectableLabel(window.Url ?? "—", EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
        if (window.HttpStatus.HasValue)
        {
            EditorGUILayout.LabelField("网页标题", window.PageTitle);
            EditorGUILayout.LabelField("HTML 响应", $"HTTP {window.HttpStatus} · {window.ResponseBytes} 字节");
        }
        EditorGUILayout.LabelField("原生页面 ID", window.NativePageId?.ToString() ?? "—");
        EditorGUILayout.LabelField("呈现版本", window.PresentedVersion != 0 ? $"v{window.PresentedVersion}" : "—");
        EditorGUILayout.LabelField("uGUI 对象数", window.WidgetCount.ToString());
        EditorGUILayout.LabelField("待处理批次", window.PendingBatchCount.ToString());
        EditorGUILayout.LabelField("最近回调线程", window.PresentedVersion != 0 ? (window.LastCallbackOnWorker ? "后台线程" : "主线程") : "—");

        if (!string.IsNullOrEmpty(window.LastError))
            EditorGUILayout.HelpBox(window.LastError, MessageType.Warning);

        using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying || !window.isActiveAndEnabled))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!libraryLoaded))
                {
                    if (GUILayout.Button(window.IsOpen || window.IsLoading ? "重新打开" : "打开"))
                        window.Open(window.InitialUrl);
                }
                using (new EditorGUI.DisabledScope(!window.IsOpen && !window.IsLoading))
                {
                    if (GUILayout.Button("关闭"))
                        window.Close();
                }
            }
        }
    }

    private static bool DrawLibraryControls()
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("动态库", EditorStyles.boldLabel);
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
        string path = EmbeetleDllLoader.SelectedLibraryPath;
        uint? abi = EmbeetleDllLoader.LoadedAbiVersion;
        string error = EmbeetleDllLoader.LastError;
        string state = abi.HasValue ? $"已加载 · ABI {abi}" :
            !string.IsNullOrEmpty(error) ? "加载失败" : path != null ? "进程已退出" : "未加载";
        EditorGUILayout.LabelField("状态", state);
        if (path != null)
            EditorGUILayout.SelectableLabel(path, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
        if (!string.IsNullOrEmpty(error))
            EditorGUILayout.HelpBox(error, MessageType.Warning);

        using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying))
        {
            using (new EditorGUI.DisabledScope(path != null))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("加载 SDK"))
                    EmbeetleDllLoader.LoadDefault();
                if (GUILayout.Button("选择库文件…"))
                    EmbeetleDllLoader.LoadFromFile();
            }
            using (new EditorGUI.DisabledScope(path == null || EmbeetleDllLoader.HasOpenPages))
            {
                if (GUILayout.Button("卸载"))
                    EmbeetleDllLoader.Unload();
            }
        }
        if (path != null && EmbeetleDllLoader.HasOpenPages)
            EditorGUILayout.HelpBox("先关闭所有 Embeetle 页面，再卸载动态库。", MessageType.Info);
        if (!EditorApplication.isPlaying)
            EditorGUILayout.HelpBox("进入 Play Mode 后可加载动态库。", MessageType.Info);
        return EmbeetleDllLoader.LoadedAbiVersion.HasValue;
#else
        EditorGUILayout.HelpBox("动态库加载支持 Windows 和 macOS Unity Editor。", MessageType.Info);
        return false;
#endif
    }
}

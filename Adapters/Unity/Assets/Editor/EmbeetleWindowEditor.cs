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

        var window = (EmbeetleWindow)target;
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("窗口状态", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("窗口 ID", window.WindowId.ToString());
        string state = window.IsOpen ? "已打开" : window.IsLoading ? "正在加载" : string.IsNullOrEmpty(window.LastError) ? "已关闭" : "打开失败";
        EditorGUILayout.LabelField("状态", state);
        EditorGUILayout.LabelField("当前 URL");
        EditorGUILayout.SelectableLabel(window.Url ?? "—", EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
        EditorGUILayout.LabelField("原生页面 ID", window.NativePageId?.ToString() ?? "—");
        EditorGUILayout.LabelField("呈现版本", window.IsOpen ? $"v{window.PresentedVersion}" : "—");
        EditorGUILayout.LabelField("uGUI 对象数", window.WidgetCount.ToString());
        EditorGUILayout.LabelField("待处理批次", window.PendingBatchCount.ToString());
        EditorGUILayout.LabelField("最近回调线程", window.IsOpen ? (window.LastCallbackOnWorker ? "后台线程" : "主线程") : "—");

        if (!string.IsNullOrEmpty(window.LastError))
            EditorGUILayout.HelpBox(window.LastError, MessageType.Warning);

        using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying || !window.isActiveAndEnabled))
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(window.IsOpen || window.IsLoading ? "重新打开" : "打开"))
                    window.Open(window.InitialUrl);
                using (new EditorGUI.DisabledScope(!window.IsOpen && !window.IsLoading))
                {
                    if (GUILayout.Button("关闭"))
                        window.Close();
                }
            }
        }
    }
}

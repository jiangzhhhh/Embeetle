using Embeetle.Unity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

public static class SamplerScene
{
    [MenuItem("Embeetle/Create Sampler Scene")]
    public static void Create()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var camera = Camera.main;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color32(237, 242, 247, 255);
        camera.orthographic = true;

        var host = new GameObject("Embeetle Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler),
            typeof(GraphicRaycaster));
        var canvas = host.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceCamera;
        canvas.worldCamera = camera;
        canvas.planeDistance = 1;

        var scaler = host.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1024, 900);
        scaler.matchWidthOrHeight = 0;

        var window = new GameObject("Embeetle Window", typeof(RectTransform), typeof(EmbeetleWindow));
        var windowRect = window.GetComponent<RectTransform>();
        windowRect.SetParent(host.transform, false);
        windowRect.anchorMin = Vector2.zero;
        windowRect.anchorMax = Vector2.one;
        windowRect.offsetMin = windowRect.offsetMax = Vector2.zero;
        window.GetComponent<EmbeetleWindow>().ShowSamplerStatus = true;

        new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
        const string scenePath = "Assets/EmbeetleSampler.unity";
        EditorSceneManager.SaveScene(scene, scenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scenePath, true) };
        Selection.activeGameObject = window;
    }
}

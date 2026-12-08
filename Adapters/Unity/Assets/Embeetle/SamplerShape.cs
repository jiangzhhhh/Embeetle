using UnityEngine;
using UnityEngine.UI;

namespace Embeetle.Unity
{
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class SamplerShape : MaskableGraphic
    {
        private Color endColor;
        private float radius;

        public void SetPaint(Color start, Color end, float cornerRadius)
        {
            if (color == start && endColor == end && Mathf.Approximately(radius, cornerRadius))
                return;

            color = start;
            endColor = end;
            radius = cornerRadius;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            Rect rect = GetPixelAdjustedRect();
            float corner = Mathf.Clamp(radius, 0, Mathf.Min(rect.width, rect.height) * 0.5f);
            mesh.AddVert(rect.center, Color.Lerp(color, endColor, 0.5f), Vector2.zero);

            const int segments = 6;
            for (int side = 0; side < 4; ++side)
            {
                var center = new Vector2(side == 0 || side == 3 ? rect.xMax - corner : rect.xMin + corner,
                    side < 2 ? rect.yMax - corner : rect.yMin + corner);
                for (int index = 0; index <= segments; ++index)
                {
                    float angle = (side * 90f + index * 90f / segments) * Mathf.Deg2Rad;
                    Vector2 point = center + corner * new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    mesh.AddVert(point, Color.Lerp(color, endColor, Mathf.InverseLerp(rect.xMin, rect.xMax, point.x)), Vector2.zero);
                }
            }

            const int vertices = 4 * (segments + 1);
            for (int index = 0; index < vertices; ++index)
                mesh.AddTriangle(0, (index + 1) % vertices + 1, index + 1);
        }
    }
}

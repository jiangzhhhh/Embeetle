using UnityEngine;
using UnityEngine.UI;

namespace Embeetle.Unity
{
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class SamplerShape : MaskableGraphic
    {
        private Color endColor;
        private float radius;
        private float gradientAngle;

        public void SetPaint(Color start, Color end, float cornerRadius, float angle = 90)
        {
            if (color == start && endColor == end && Mathf.Approximately(radius, cornerRadius) &&
                Mathf.Approximately(gradientAngle, angle))
                return;

            color = start;
            endColor = end;
            radius = cornerRadius;
            gradientAngle = angle;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            Rect rect = GetPixelAdjustedRect();
            float corner = Mathf.Clamp(radius, 0, Mathf.Min(rect.width, rect.height) * 0.5f);
            Vector2 centerPoint = rect.center;
            float radians = gradientAngle * Mathf.Deg2Rad;
            var gradient = new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
            float gradientLength = Mathf.Abs(gradient.x) * rect.width + Mathf.Abs(gradient.y) * rect.height;
            mesh.AddVert(centerPoint, Color.Lerp(color, endColor, 0.5f), Vector2.zero);

            const int segments = 6;
            for (int side = 0; side < 4; ++side)
            {
                var center = new Vector2(side == 0 || side == 3 ? rect.xMax - corner : rect.xMin + corner,
                    side < 2 ? rect.yMax - corner : rect.yMin + corner);
                for (int index = 0; index <= segments; ++index)
                {
                    float angle = (side * 90f + index * 90f / segments) * Mathf.Deg2Rad;
                    Vector2 point = center + corner * new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    float stop = gradientLength > 0 ? 0.5f + Vector2.Dot(point - centerPoint, gradient) / gradientLength : 0.5f;
                    mesh.AddVert(point, Color.Lerp(color, endColor, stop), Vector2.zero);
                }
            }

            const int vertices = 4 * (segments + 1);
            for (int index = 0; index < vertices; ++index)
                mesh.AddTriangle(0, (index + 1) % vertices + 1, index + 1);
        }
    }
}

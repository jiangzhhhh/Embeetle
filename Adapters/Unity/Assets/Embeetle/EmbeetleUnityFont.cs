using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Embeetle.Unity
{
    internal static class EmbeetleUnityFont
    {
        private static Font shared;
        private static readonly Dictionary<ulong, Metrics> glyphMetrics = new Dictionary<ulong, Metrics>();
        private static readonly Dictionary<char, string> glyphText = new Dictionary<char, string>();

        [StructLayout(LayoutKind.Sequential)]
        internal struct Metrics
        {
            internal float Advance, Left, Top, Width, Height, Ascent, Descent, LineGap;
        }

        internal static Font Shared
        {
            get
            {
                if (shared != null)
                    return shared;
#if UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
                shared = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Hiragino Sans GB", "Arial Unicode MS" }, 16);
#elif UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                shared = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "Segoe UI", "Arial" }, 16);
#endif
                if (shared == null)
                    shared = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                return shared;
            }
        }

        internal static int Size(float cssPixels) => Mathf.Max(1, Mathf.RoundToInt(cssPixels));

        internal static FontStyle Style(bool bold, bool italic) =>
            (FontStyle)((bold ? 1 : 0) | (italic ? 2 : 0));

        // Font 和字形纹理只能在 Unity 主线程访问。
        internal static bool TryMeasure(uint codePoint, float cssPixels, uint style, out Metrics metrics)
        {
            metrics = default;
            Font font = Shared;
            int size = Size(cssPixels);
            var fontStyle = (FontStyle)(style & 3);
            if (codePoint == uint.MaxValue)
            {
                float scale = size / (float)Mathf.Max(1, font.fontSize);
                metrics.Ascent = font.ascent * scale;
                metrics.Descent = Mathf.Max(0, font.lineHeight * scale - metrics.Ascent);
                return true;
            }

            if (codePoint > char.MaxValue || char.IsSurrogate((char)codePoint))
                return false;
            char character = (char)codePoint;
            ulong key = ((ulong)(uint)size << 18) | ((ulong)fontStyle << 16) | character;
            if (glyphMetrics.TryGetValue(key, out metrics))
                return true;
            if (!glyphText.TryGetValue(character, out string text))
            {
                text = character.ToString();
                glyphText.Add(character, text);
            }
            font.RequestCharactersInTexture(text, size, fontStyle);
            if (!font.GetCharacterInfo(character, out CharacterInfo glyph, size, fontStyle))
                return false;
            metrics.Advance = glyph.advance;
            metrics.Left = glyph.minX;
            metrics.Top = glyph.maxY;
            metrics.Width = glyph.maxX - glyph.minX;
            metrics.Height = glyph.maxY - glyph.minY;
            glyphMetrics.Add(key, metrics);
            return true;
        }
    }
}

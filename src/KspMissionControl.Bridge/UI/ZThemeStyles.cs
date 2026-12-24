using System;
using System.Collections.Generic;
using KspMissionControl.Contracts;
using UnityEngine;

namespace KspMissionControl.Bridge.UI
{
    public sealed class ZThemeStyles : IDisposable
    {
        public static readonly Color PanelBackgroundColor = new Color(0.055f, 0.051f, 0.078f, 0.82f); // #0E0D14 @ 82%
        public static readonly Color WindowBackgroundColor = new Color(0.055f, 0.051f, 0.078f, 0.94f); // #0E0D14 @ 94%
        public static readonly Color HeaderBackgroundColor = new Color(0.102f, 0.094f, 0.118f, 1.0f); // #1A181E
        public static readonly Color CardBackgroundColor = new Color(0.075f, 0.071f, 0.102f, 0.96f); // #13121A
        public static readonly Color ButtonNormalColor = new Color(0.145f, 0.141f, 0.180f, 1.0f); // #25242E
        public static readonly Color ButtonHoverColor = new Color(0.200f, 0.192f, 0.243f, 1.0f); // #33313E
        public static readonly Color ButtonActiveColor = new Color(0.094f, 0.090f, 0.125f, 1.0f); // #181720
        public static readonly Color BorderColor = new Color(0.145f, 0.137f, 0.188f, 0.95f); // #252330
        public static readonly Color DividerColor = new Color(0.165f, 0.157f, 0.212f, 0.85f); // #2A2836
        public static readonly Color PrimaryTextColor = new Color(0.816f, 0.816f, 0.835f, 1.0f); // #D0D0D5
        public static readonly Color MutedTextColor = new Color(0.518f, 0.518f, 0.561f, 1.0f); // #84848F
        public static readonly Color AccentBlueColor = new Color(0.176f, 0.584f, 0.937f, 1.0f); // #2D95EF
        public static readonly Color AccentButtonNormalColor = new Color(0.192f, 0.463f, 0.776f, 1.0f); // #3176C6
        public static readonly Color AccentButtonHoverColor = new Color(0.239f, 0.529f, 0.859f, 1.0f); // #3D87DB
        public static readonly Color SliderTrackColor = new Color(0.043f, 0.035f, 0.059f, 1.0f); // #0B090F
        public static readonly Color SliderFillColor = new Color(0.192f, 0.486f, 0.808f, 0.67f); // #317CCE @ 67%
        public static readonly Color SliderFillHoverColor = new Color(0.251f, 0.569f, 0.910f, 0.82f); // #4091E8 @ 82%
        public static readonly Color ScrollbarThumbColor = new Color(0.278f, 0.271f, 0.310f, 0.95f); // #47454F
        public static readonly Color CommNetGreenColor = new Color(0.039f, 0.839f, 0.427f, 1.0f); // #0AD66D
        public static readonly Color CommNetOrangeColor = new Color(1.0f, 0.694f, 0.129f, 1.0f); // #FFB121
        public static readonly Color CommNetRedColor = new Color(1.0f, 0.0f, 0.247f, 1.0f); // #FF003F

        private readonly List<Texture2D> _textures = new List<Texture2D>();
        private bool _initialized;
        private bool _disposed;

        public GUIStyle SubtitleWindowStyle { get; private set; }
        public GUIStyle LogWindowStyle { get; private set; }
        public GUIStyle CardBoxStyle { get; private set; }
        public GUIStyle HeaderBarStyle { get; private set; }
        public GUIStyle HeaderTitleStyle { get; private set; }
        public GUIStyle BadgeStyle { get; private set; }
        public GUIStyle SpeakerStyle { get; private set; }
        public GUIStyle SubtitleTextStyle { get; private set; }
        public GUIStyle MutedLabelStyle { get; private set; }
        public GUIStyle PrimaryLabelStyle { get; private set; }
        public GUIStyle ButtonStyle { get; private set; }
        public GUIStyle AccentButtonStyle { get; private set; }
        public GUIStyle SegmentLeftStyle { get; private set; }
        public GUIStyle SegmentLeftActiveStyle { get; private set; }
        public GUIStyle SegmentRightStyle { get; private set; }
        public GUIStyle SegmentRightActiveStyle { get; private set; }
        public GUIStyle PillOffStyle { get; private set; }
        public GUIStyle PillOnStyle { get; private set; }
        public GUIStyle SliderTrackStyle { get; private set; }
        public GUIStyle SliderFillStyle { get; private set; }
        public GUIStyle SliderFillHoverStyle { get; private set; }
        public GUIStyle SliderLabelStyle { get; private set; }
        public GUIStyle SliderValueStyle { get; private set; }
        public GUIStyle LogDrawerStyle { get; private set; }
        public GUIStyle LogTimeStyle { get; private set; }
        public GUIStyle LogEntryStyle { get; private set; }
        public GUIStyle CloseButtonStyle { get; private set; }
        public GUIStyle VerticalScrollbarStyle { get; private set; }
        public GUIStyle VerticalScrollbarThumbStyle { get; private set; }

        public Texture2D SolidWhiteTexture { get; private set; }
        public Texture2D CircleTexture { get; private set; }
        public Texture2D CloseIconTexture { get; private set; }
        public Texture2D DividerTexture { get; private set; }

        public void EnsureInitialized()
        {
            if (_initialized || _disposed)
            {
                return;
            }

            Font uiFont = ResolveKspFont();

            SolidWhiteTexture = CreateSolidTexture(Color.white);
            DividerTexture = CreateSolidTexture(DividerColor);
            CircleTexture = CreateCircleTexture(32);
            CloseIconTexture = CreateCloseIconTexture(24);

            Texture2D windowBg = CreateRoundedRectTexture(WindowBackgroundColor, BorderColor, 1.0f, 5.0f, 5.0f, 5.0f, 5.0f);
            Texture2D subtitleBg = CreateRoundedRectTexture(PanelBackgroundColor, BorderColor, 1.0f, 5.0f, 5.0f, 5.0f, 5.0f);
            Texture2D headerBg = CreateRoundedRectTexture(HeaderBackgroundColor, BorderColor, 0.0f, 5.0f, 5.0f, 0.0f, 0.0f);
            Texture2D cardBg = CreateRoundedRectTexture(CardBackgroundColor, BorderColor, 1.0f, 4.0f, 4.0f, 4.0f, 4.0f);

            Texture2D btnNormal = CreateRoundedRectTexture(ButtonNormalColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);
            Texture2D btnHover = CreateRoundedRectTexture(ButtonHoverColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);
            Texture2D btnActive = CreateRoundedRectTexture(ButtonActiveColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);

            Texture2D accentNormal = CreateRoundedRectTexture(AccentButtonNormalColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);
            Texture2D accentHover = CreateRoundedRectTexture(AccentButtonHoverColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);

            Texture2D segLeftNormal = CreateRoundedRectTexture(ButtonNormalColor, BorderColor, 0.0f, 4.0f, 0.0f, 0.0f, 4.0f);
            Texture2D segLeftHover = CreateRoundedRectTexture(ButtonHoverColor, BorderColor, 0.0f, 4.0f, 0.0f, 0.0f, 4.0f);
            Texture2D segLeftActive = CreateRoundedRectTexture(AccentButtonNormalColor, BorderColor, 0.0f, 4.0f, 0.0f, 0.0f, 4.0f);

            Texture2D segRightNormal = CreateRoundedRectTexture(ButtonNormalColor, BorderColor, 0.0f, 0.0f, 4.0f, 4.0f, 0.0f);
            Texture2D segRightHover = CreateRoundedRectTexture(ButtonHoverColor, BorderColor, 0.0f, 0.0f, 4.0f, 4.0f, 0.0f);
            Texture2D segRightActive = CreateRoundedRectTexture(AccentButtonNormalColor, BorderColor, 0.0f, 0.0f, 4.0f, 4.0f, 0.0f);

            Texture2D pillOff = CreateRoundedRectTexture(new Color(0.114f, 0.110f, 0.149f, 1.0f), BorderColor, 1.0f, 4.0f, 4.0f, 4.0f, 4.0f);
            Texture2D pillOn = CreateRoundedRectTexture(new Color(0.145f, 0.141f, 0.188f, 1.0f), BorderColor, 1.0f, 4.0f, 4.0f, 4.0f, 4.0f);

            Texture2D sliderTrack = CreateRoundedRectTexture(SliderTrackColor, BorderColor, 0.0f, 4.0f, 4.0f, 4.0f, 4.0f);
            Texture2D sliderFill = CreateRoundedRectTexture(SliderFillColor, BorderColor, 0.0f, 3.0f, 3.0f, 3.0f, 3.0f);
            Texture2D sliderFillHover = CreateRoundedRectTexture(SliderFillHoverColor, BorderColor, 0.0f, 3.0f, 3.0f, 3.0f, 3.0f);

            Texture2D scrollBg = CreateRoundedRectTexture(new Color(0.055f, 0.051f, 0.078f, 0.7f), BorderColor, 0.0f, 3.0f, 3.0f, 3.0f, 3.0f);
            Texture2D scrollThumb = CreateRoundedRectTexture(ScrollbarThumbColor, BorderColor, 0.0f, 3.0f, 3.0f, 3.0f, 3.0f);

            RectOffset nineSlice = new RectOffset(8, 8, 8, 8);

            SubtitleWindowStyle = new GUIStyle
            {
                font = uiFont,
                padding = new RectOffset(12, 12, 8, 8),
                border = nineSlice,
                margin = new RectOffset(0, 0, 0, 0)
            };
            SubtitleWindowStyle.normal.background = subtitleBg;
            SubtitleWindowStyle.onNormal.background = subtitleBg;
            SubtitleWindowStyle.normal.textColor = PrimaryTextColor;

            LogWindowStyle = new GUIStyle
            {
                font = uiFont,
                padding = new RectOffset(10, 10, 30, 10),
                border = nineSlice,
                margin = new RectOffset(0, 0, 0, 0)
            };
            LogWindowStyle.normal.background = windowBg;
            LogWindowStyle.onNormal.background = windowBg;
            LogWindowStyle.normal.textColor = PrimaryTextColor;
            LogWindowStyle.onNormal.textColor = PrimaryTextColor;

            HeaderBarStyle = new GUIStyle
            {
                font = uiFont,
                border = nineSlice
            };
            HeaderBarStyle.normal.background = headerBg;

            HeaderTitleStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false
            };
            HeaderTitleStyle.normal.textColor = PrimaryTextColor;

            BadgeStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                wordWrap = false,
                richText = false
            };
            BadgeStyle.normal.textColor = MutedTextColor;

            CardBoxStyle = new GUIStyle
            {
                font = uiFont,
                padding = new RectOffset(8, 8, 6, 6),
                border = nineSlice,
                margin = new RectOffset(0, 0, 2, 2)
            };
            CardBoxStyle.normal.background = cardBg;
            CardBoxStyle.normal.textColor = PrimaryTextColor;

            LogDrawerStyle = new GUIStyle
            {
                font = uiFont,
                padding = new RectOffset(6, 6, 6, 6),
                border = nineSlice,
                margin = new RectOffset(0, 0, 0, 0)
            };
            LogDrawerStyle.normal.background = cardBg;
            LogDrawerStyle.normal.textColor = PrimaryTextColor;

            SpeakerStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false
            };
            SpeakerStyle.normal.textColor = AccentBlueColor;

            SubtitleTextStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 12,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                richText = false
            };
            SubtitleTextStyle.normal.textColor = PrimaryTextColor;

            PrimaryLabelStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                richText = false
            };
            PrimaryLabelStyle.normal.textColor = PrimaryTextColor;

            MutedLabelStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 10,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                richText = false
            };
            MutedLabelStyle.normal.textColor = MutedTextColor;

            LogTimeStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 10,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false
            };
            LogTimeStyle.normal.textColor = MutedTextColor;

            LogEntryStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                richText = false,
                margin = new RectOffset(0, 0, 0, 4)
            };
            LogEntryStyle.normal.textColor = PrimaryTextColor;

            ButtonStyle = BuildFlatButtonStyle(uiFont, nineSlice, btnNormal, btnHover, btnActive, PrimaryTextColor);
            AccentButtonStyle = BuildFlatButtonStyle(uiFont, nineSlice, accentNormal, accentHover, accentNormal, Color.white);

            SegmentLeftStyle = BuildFlatButtonStyle(uiFont, nineSlice, segLeftNormal, segLeftHover, btnActive, MutedTextColor);
            SegmentLeftActiveStyle = BuildFlatButtonStyle(uiFont, nineSlice, segLeftActive, accentHover, segLeftActive, Color.white);

            SegmentRightStyle = BuildFlatButtonStyle(uiFont, nineSlice, segRightNormal, segRightHover, btnActive, MutedTextColor);
            SegmentRightActiveStyle = BuildFlatButtonStyle(uiFont, nineSlice, segRightActive, accentHover, segRightActive, Color.white);

            PillOffStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(18, 4, 2, 2),
                border = nineSlice
            };
            PillOffStyle.normal.background = pillOff;
            PillOffStyle.hover.background = btnHover;
            PillOffStyle.normal.textColor = MutedTextColor;
            PillOffStyle.hover.textColor = PrimaryTextColor;

            PillOnStyle = new GUIStyle(PillOffStyle)
            {
                fontStyle = FontStyle.Bold
            };
            PillOnStyle.normal.background = pillOn;
            PillOnStyle.hover.background = btnHover;
            PillOnStyle.normal.textColor = PrimaryTextColor;
            PillOnStyle.hover.textColor = Color.white;

            SliderTrackStyle = new GUIStyle
            {
                border = nineSlice
            };
            SliderTrackStyle.normal.background = sliderTrack;

            SliderFillStyle = new GUIStyle
            {
                border = nineSlice
            };
            SliderFillStyle.normal.background = sliderFill;

            SliderFillHoverStyle = new GUIStyle
            {
                border = nineSlice
            };
            SliderFillHoverStyle.normal.background = sliderFillHover;

            SliderLabelStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(7, 4, 0, 0),
                wordWrap = false,
                richText = false
            };
            SliderLabelStyle.normal.textColor = PrimaryTextColor;

            SliderValueStyle = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                padding = new RectOffset(4, 7, 0, 0),
                wordWrap = false,
                richText = false
            };
            SliderValueStyle.normal.textColor = PrimaryTextColor;

            CloseButtonStyle = new GUIStyle
            {
                border = nineSlice,
                alignment = TextAnchor.MiddleCenter
            };
            CloseButtonStyle.hover.background = btnHover;
            CloseButtonStyle.active.background = btnActive;

            VerticalScrollbarStyle = new GUIStyle
            {
                fixedWidth = 6.0f,
                border = nineSlice,
                margin = new RectOffset(2, 0, 0, 0)
            };
            VerticalScrollbarStyle.normal.background = scrollBg;

            VerticalScrollbarThumbStyle = new GUIStyle
            {
                fixedWidth = 6.0f,
                border = nineSlice
            };
            VerticalScrollbarThumbStyle.normal.background = scrollThumb;

            _initialized = true;
        }

        private static GUIStyle BuildFlatButtonStyle(
            Font uiFont,
            RectOffset nineSlice,
            Texture2D normalTex,
            Texture2D hoverTex,
            Texture2D activeTex,
            Color textColor)
        {
            var style = new GUIStyle
            {
                font = uiFont,
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(8, 8, 2, 2),
                border = nineSlice,
                wordWrap = false,
                richText = false
            };
            style.normal.background = normalTex;
            style.hover.background = hoverTex;
            style.active.background = activeTex;
            style.normal.textColor = textColor;
            style.hover.textColor = Color.white;
            style.active.textColor = Color.white;
            return style;
        }

        private static Font ResolveKspFont()
        {
            try
            {
                if (UISkinManager.defaultSkin != null && UISkinManager.defaultSkin.font != null)
                {
                    return UISkinManager.defaultSkin.font;
                }

                if (HighLogic.Skin != null && HighLogic.Skin.font != null)
                {
                    return HighLogic.Skin.font;
                }
            }
            catch
            {
                // Fallback to GUI.skin.font in non-KSP / unit-test contexts.
            }

            return GUI.skin != null ? GUI.skin.font : null;
        }

        public static Color GetCommNetColor(CommNetState state)
        {
            switch (state)
            {
                case CommNetState.Green:
                    return CommNetGreenColor;
                case CommNetState.Orange:
                    return CommNetOrangeColor;
                case CommNetState.PlasmaBlackout:
                case CommNetState.NoSignal:
                    return CommNetRedColor;
                default:
                    return CommNetGreenColor;
            }
        }

        private Texture2D CreateSolidTexture(Color color)
        {
            var tex = new Texture2D(2, 2, TextureFormat.ARGB32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point
            };
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    tex.SetPixel(x, y, color);
                }
            }

            tex.Apply();
            _textures.Add(tex);
            return tex;
        }

        private Texture2D CreateRoundedRectTexture(
            Color fill,
            Color border,
            float borderWidth,
            float radiusTopLeft,
            float radiusTopRight,
            float radiusBottomRight,
            float radiusBottomLeft)
        {
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.ARGB32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            float half = size * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    // Unity Texture2D y=0 is bottom; map to top-down coordinates for corner radii.
                    float px = (x + 0.5f) - half;
                    float py = ((size - 1 - y) + 0.5f) - half;

                    float r;
                    if (px >= 0.0f && py < 0.0f)
                    {
                        r = radiusTopRight;
                    }
                    else if (px < 0.0f && py < 0.0f)
                    {
                        r = radiusTopLeft;
                    }
                    else if (px >= 0.0f && py >= 0.0f)
                    {
                        r = radiusBottomRight;
                    }
                    else
                    {
                        r = radiusBottomLeft;
                    }

                    float qx = Mathf.Abs(px) - (half - r);
                    float qy = Mathf.Abs(py) - (half - r);
                    float dist = Mathf.Sqrt(Mathf.Max(qx, 0.0f) * Mathf.Max(qx, 0.0f) + Mathf.Max(qy, 0.0f) * Mathf.Max(qy, 0.0f))
                                 + Mathf.Min(Mathf.Max(qx, qy), 0.0f) - r;

                    float outerAlpha = Mathf.Clamp01(0.5f - dist);
                    Color pixel = fill;
                    if (borderWidth > 0.0f)
                    {
                        float innerDist = dist + borderWidth;
                        float borderMix = Mathf.Clamp01(0.5f + innerDist);
                        pixel = Color.Lerp(fill, border, borderMix);
                    }

                    pixel.a *= outerAlpha;
                    tex.SetPixel(x, y, pixel);
                }
            }

            tex.Apply();
            _textures.Add(tex);
            return tex;
        }

        private Texture2D CreateCircleTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.ARGB32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            float half = size * 0.5f;
            float radius = half - 1.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x + 0.5f) - half;
                    float dy = (y + 0.5f) - half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy) - radius;
                    float alpha = Mathf.Clamp01(0.5f - dist);
                    tex.SetPixel(x, y, new Color(1.0f, 1.0f, 1.0f, alpha));
                }
            }

            tex.Apply();
            _textures.Add(tex);
            return tex;
        }

        private Texture2D CreateCloseIconTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.ARGB32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            float margin = size * 0.27f;
            float ax = margin;
            float ay = margin;
            float bx = size - margin;
            float by = size - margin;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    float d1 = DistanceToSegment(px, py, ax, ay, bx, by);
                    float d2 = DistanceToSegment(px, py, ax, by, bx, ay);
                    float d = Mathf.Min(d1, d2);
                    float alpha = Mathf.Clamp01(1.35f - d);
                    tex.SetPixel(x, y, new Color(1.0f, 1.0f, 1.0f, alpha));
                }
            }

            tex.Apply();
            _textures.Add(tex);
            return tex;
        }

        private static float DistanceToSegment(float px, float py, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float lenSq = dx * dx + dy * dy;
            if (lenSq <= 0.0001f)
            {
                return Mathf.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
            }

            float t = Mathf.Clamp01(((px - ax) * dx + (py - ay) * dy) / lenSq);
            float cx = ax + t * dx;
            float cy = ay + t * dy;
            return Mathf.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            for (int i = 0; i < _textures.Count; i++)
            {
                if (_textures[i] != null)
                {
                    UnityEngine.Object.Destroy(_textures[i]);
                }
            }

            _textures.Clear();
            _initialized = false;
        }
    }
}

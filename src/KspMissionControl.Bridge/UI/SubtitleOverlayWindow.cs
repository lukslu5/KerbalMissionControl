using System;
using ClickThroughFix;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Contracts;
using UnityEngine;

namespace KspMissionControl.Bridge.UI
{
    public sealed class SubtitleOverlayWindow : IDisposable
    {
        private const int WindowId = 748291;
        private const float OverlayWidth = 420.0f;
        private const float TextMaxWidth = 392.0f;
        private const float BaseOpacity = 0.82f;

        private readonly ZThemeStyles _styles;
        private readonly SubtitleQueueManager _queue;
        private readonly Action _onToggleLanguage;

        private Rect _windowRect;
        private bool _positionInitialized;
        private bool _uiHidden;
        private bool _subscribed;
        private bool _disposed;

        private SubtitleItem _currentItem;
        private DisplayLanguage _currentLanguage = DisplayLanguage.En;
        private CommNetState _currentCommNet = CommNetState.Green;
        private float _currentFadeAlpha;
        private bool _subtitlesEnabled = true;

        public SubtitleOverlayWindow(
            ZThemeStyles styles,
            SubtitleQueueManager queue,
            Action onToggleLanguage)
        {
            _styles = styles;
            _queue = queue;
            _onToggleLanguage = onToggleLanguage;

            GameEvents.onHideUI.Add(OnHideUi);
            GameEvents.onShowUI.Add(OnShowUi);
            _subscribed = true;
        }

        public DisplayLanguage ActiveLanguage
        {
            get { return _currentLanguage; }
            set { _currentLanguage = value; }
        }

        public CommNetState CurrentCommNetState
        {
            get { return _currentCommNet; }
            set { _currentCommNet = value; }
        }

        public bool SubtitlesEnabled
        {
            get { return _subtitlesEnabled; }
            set { _subtitlesEnabled = value; }
        }

        public void Draw(float unscaledTime)
        {
            if (_disposed || _uiHidden || !_subtitlesEnabled || _queue == null || _styles == null)
            {
                return;
            }

            float fadeAlpha;
            SubtitleItem item = _queue.GetActiveItem(unscaledTime, out fadeAlpha);
            if (item == null || fadeAlpha <= 0.01f)
            {
                return;
            }

            _styles.EnsureInitialized();

            _currentItem = item;
            _currentFadeAlpha = fadeAlpha;

            if (!_positionInitialized)
            {
                float x = Mathf.Max(20.0f, (Screen.width - OverlayWidth) * 0.5f);
                float y = Mathf.Max(40.0f, Screen.height - 165.0f);
                _windowRect = new Rect(x, y, OverlayWidth, 64.0f);
                _positionInitialized = true;
            }

            Color previousColor = GUI.color;
            try
            {
                float effectiveAlpha = Mathf.Clamp01(fadeAlpha * (0.85f + 0.15f * BaseOpacity));
                GUI.color = new Color(1.0f, 1.0f, 1.0f, effectiveAlpha);

                string text = SubtitleQueueManager.ResolveDisplayText(item, _currentLanguage);
                float estimatedTextHeight = _styles.SubtitleTextStyle.CalcHeight(new GUIContent(text), TextMaxWidth);
                _windowRect.width = OverlayWidth;
                _windowRect.height = Mathf.Clamp(estimatedTextHeight + 38.0f, 52.0f, 150.0f);

                _windowRect = ClickThruBlocker.GUILayoutWindow(
                    WindowId,
                    _windowRect,
                    DrawWindowContents,
                    string.Empty,
                    _styles.SubtitleWindowStyle,
                    GUILayout.Width(OverlayWidth));

                _windowRect.x = Mathf.Clamp(_windowRect.x, 8.0f, Mathf.Max(8.0f, Screen.width - _windowRect.width - 8.0f));
                _windowRect.y = Mathf.Clamp(_windowRect.y, 8.0f, Mathf.Max(8.0f, Screen.height - _windowRect.height - 8.0f));
            }
            finally
            {
                GUI.color = previousColor;
            }
        }

        private void DrawWindowContents(int id)
        {
            if (_currentItem == null)
            {
                return;
            }

            CommNetState ledState = _currentItem.CommNetState;
            Color ledColor = ZThemeStyles.GetCommNetColor(ledState);

            GUILayout.BeginHorizontal();

            DrawCommNetLedAndWaveform(ledColor, ledState);

            GUILayout.Space(6.0f);
            string speaker = string.IsNullOrEmpty(_currentItem.Speaker)
                ? _currentItem.SpeakerRole.ToString()
                : _currentItem.Speaker;
            GUILayout.Label(speaker.ToUpperInvariant(), _styles.SpeakerStyle, GUILayout.ExpandWidth(true), GUILayout.Height(16.0f));

            string langLabel = _currentLanguage == DisplayLanguage.De ? "DE" : "EN";
            if (GUILayout.Button(langLabel, _styles.ButtonStyle, GUILayout.Width(28.0f), GUILayout.Height(16.0f)))
            {
                if (_onToggleLanguage != null)
                {
                    _onToggleLanguage();
                }
            }

            GUILayout.EndHorizontal();

            GUILayout.Space(3.0f);

            string displayText = SubtitleQueueManager.ResolveDisplayText(_currentItem, _currentLanguage);
            GUILayout.Label(displayText, _styles.SubtitleTextStyle, GUILayout.MaxWidth(TextMaxWidth));

            GUI.DragWindow(new Rect(0.0f, 0.0f, OverlayWidth - 36.0f, 22.0f));
        }

        private void DrawCommNetLedAndWaveform(Color ledColor, CommNetState state)
        {
            Rect indicatorRect = GUILayoutUtility.GetRect(44.0f, 16.0f, GUILayout.Width(44.0f), GUILayout.Height(16.0f));
            Texture2D dotTex = _styles.CircleTexture != null ? _styles.CircleTexture : _styles.SolidWhiteTexture;
            if (dotTex == null || _styles.SolidWhiteTexture == null)
            {
                return;
            }

            float pulse = state == CommNetState.Green
                ? 1.0f
                : 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 5.0f));

            Color oldColor = GUI.color;
            GUI.color = new Color(ledColor.r, ledColor.g, ledColor.b, _currentFadeAlpha * pulse);
            GUI.DrawTexture(new Rect(indicatorRect.x, indicatorRect.y + 4.0f, 8.0f, 8.0f), dotTex);

            for (int i = 0; i < 6; i++)
            {
                float barAmp;
                if (state == CommNetState.PlasmaBlackout || state == CommNetState.NoSignal)
                {
                    barAmp = 0.18f + 0.15f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 19.0f + i * 2.1f));
                }
                else
                {
                    barAmp = 0.25f + 0.75f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * (7.5f + i * 1.4f) + i * 0.9f));
                }

                float barHeight = Mathf.Max(2.0f, 12.0f * barAmp);
                float barX = indicatorRect.x + 13.0f + i * 5.0f;
                float barY = indicatorRect.y + 14.0f - barHeight;
                GUI.color = new Color(ledColor.r, ledColor.g, ledColor.b, _currentFadeAlpha * 0.9f);
                GUI.DrawTexture(new Rect(barX, barY, 3.0f, barHeight), _styles.SolidWhiteTexture);
            }

            GUI.color = oldColor;
        }

        private void OnHideUi()
        {
            _uiHidden = true;
        }

        private void OnShowUi()
        {
            _uiHidden = false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_subscribed)
            {
                GameEvents.onHideUI.Remove(OnHideUi);
                GameEvents.onShowUI.Remove(OnShowUi);
                _subscribed = false;
            }
        }
    }
}

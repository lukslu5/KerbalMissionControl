using System;
using System.Collections.Generic;
using ClickThroughFix;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Contracts;
using UnityEngine;

namespace KspMissionControl.Bridge.UI
{
    public sealed class RadioLogWindow
    {
        private const int WindowId = 748292;
        private const float WindowWidth = 282.0f;
        private const float HeaderHeight = 24.0f;
        private const float LogDrawerHeight = 126.0f;

        private readonly ZThemeStyles _styles;
        private readonly SubtitleQueueManager _queue;
        private readonly Action<CompanionConfigUpdate> _onApplyConfig;
        private readonly Action _onTriggerManualTest;
        private readonly Action _onCloseRequested;

        private Rect _windowRect = new Rect(120.0f, 54.0f, WindowWidth, 154.0f);
        private bool _positionInitialized;
        private Vector2 _scrollPosition;

        private DisplayLanguage _language = DisplayLanguage.En;
        private bool _subtitlesEnabled = true;
        private bool _idleChatterEnabled = true;
        private float _chatterFrequencySeconds = 28.0f;
        private bool _ambienceEnabled = true;
        private float _masterVolume = 1.0f;
        private float _voiceVolume = 0.7f;
        private bool _showHistory;
        private bool _lastHadContextRow;
        private bool _configDirty;
        private float _lastConfigSyncTime;
        private List<SubtitleItem> _historySnapshot = new List<SubtitleItem>();

        public RadioLogWindow(
            ZThemeStyles styles,
            SubtitleQueueManager queue,
            Action<CompanionConfigUpdate> onApplyConfig,
            Action onTriggerManualTest,
            Action onCloseRequested)
        {
            _styles = styles;
            _queue = queue;
            _onApplyConfig = onApplyConfig;
            _onTriggerManualTest = onTriggerManualTest;
            _onCloseRequested = onCloseRequested;
            if (_queue != null)
            {
                _historySnapshot = _queue.GetHistorySnapshot();
            }
        }

        public void SyncHistorySnapshot()
        {
            if (_queue != null)
            {
                _historySnapshot = _queue.GetHistorySnapshot();
            }
        }

        public bool IsVisible { get; set; }

        public DisplayLanguage Language
        {
            get { return _language; }
            set { _language = value; }
        }

        public bool SubtitlesEnabled
        {
            get { return _subtitlesEnabled; }
            set { _subtitlesEnabled = value; }
        }

        public Action<bool> OnSubtitlesChanged { get; set; }

        public float MasterVolume
        {
            get { return _masterVolume; }
        }

        public float VoiceVolume
        {
            get { return _voiceVolume; }
        }

        public void LoadFromSettings(BridgeUiSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            settings.Sanitize();
            DisplayLanguage parsed;
            if (DisplayLanguageExtensions.TryParse(settings.Language, out parsed))
            {
                _language = parsed;
            }
            _subtitlesEnabled = settings.SubtitlesEnabled;
            _idleChatterEnabled = settings.IdleChatterEnabled;
            _chatterFrequencySeconds = settings.ChatterFrequencySeconds;
            _ambienceEnabled = settings.AmbienceEnabled;
            _masterVolume = settings.MasterVolume;
            _voiceVolume = settings.VoiceVolume;
        }

        public BridgeUiSettings ExportToSettings()
        {
            return new BridgeUiSettings
            {
                SubtitlesEnabled = _subtitlesEnabled,
                Language = _language.ToCode(),
                IdleChatterEnabled = _idleChatterEnabled,
                ChatterFrequencySeconds = _chatterFrequencySeconds,
                AmbienceEnabled = _ambienceEnabled,
                MasterVolume = _masterVolume,
                VoiceVolume = _voiceVolume
            };
        }

        public void Draw(float unscaledTime, HealthStatus health, TelemetrySnapshot telemetry, bool companionReachable)
        {
            if (!IsVisible || _styles == null || _queue == null)
            {
                if (_configDirty && unscaledTime - _lastConfigSyncTime > 0.35f)
                {
                    FlushConfig(unscaledTime);
                }
                return;
            }

            _styles.EnsureInitialized();

            if (!_positionInitialized)
            {
                float x = Mathf.Max(20.0f, Screen.width - WindowWidth - 46.0f);
                float y = 54.0f;
                _windowRect = new Rect(x, y, WindowWidth, 10.0f);
                _positionInitialized = true;
            }

            bool hasContextRow = (telemetry != null && telemetry.InFlight) || !companionReachable;
            if (hasContextRow != _lastHadContextRow)
            {
                _lastHadContextRow = hasContextRow;
                _windowRect.height = 10.0f;
            }

            _windowRect = ClickThruBlocker.GUILayoutWindow(
                WindowId,
                _windowRect,
                id => DrawContents(health, telemetry, companionReachable, unscaledTime),
                string.Empty,
                _styles.LogWindowStyle,
                GUILayout.Width(WindowWidth));

            _windowRect.x = Mathf.Clamp(_windowRect.x, 8.0f, Mathf.Max(8.0f, Screen.width - _windowRect.width - 8.0f));
            _windowRect.y = Mathf.Clamp(_windowRect.y, 8.0f, Mathf.Max(8.0f, Screen.height - _windowRect.height - 8.0f));

            if (_configDirty && unscaledTime - _lastConfigSyncTime > 0.35f)
            {
                FlushConfig(unscaledTime);
            }
        }

        private void DrawContents(HealthStatus health, TelemetrySnapshot telemetry, bool companionReachable, float unscaledTime)
        {
            DrawHeaderBar(health, companionReachable);

            bool inFlight = telemetry != null && telemetry.InFlight;
            if (inFlight || !companionReachable)
            {
                DrawCompactContextRow(telemetry, companionReachable);
                GUILayout.Space(4.0f);
            }

            DrawTopActionRow(unscaledTime);
            GUILayout.Space(5.0f);
            DrawToggleRow(unscaledTime);
            GUILayout.Space(6.0f);

            float newFreq = DrawPawSlider("Interval", _chatterFrequencySeconds, 15.0f, 180.0f, string.Format("{0:F0}s", _chatterFrequencySeconds));
            if (Mathf.Abs(newFreq - _chatterFrequencySeconds) >= 1.0f)
            {
                _chatterFrequencySeconds = Mathf.Round(newFreq);
                _configDirty = true;
            }

            GUILayout.Space(4.0f);
            float newMaster = DrawPawSlider("Master", _masterVolume, 0.0f, 1.0f, string.Format("{0:F0}%", _masterVolume * 100.0f));
            if (Mathf.Abs(newMaster - _masterVolume) >= 0.01f)
            {
                _masterVolume = newMaster;
                _configDirty = true;
            }

            GUILayout.Space(4.0f);
            float newVoice = DrawPawSlider("Voice", _voiceVolume, 0.0f, 1.0f, string.Format("{0:F0}%", _voiceVolume * 100.0f));
            if (Mathf.Abs(newVoice - _voiceVolume) >= 0.01f)
            {
                _voiceVolume = newVoice;
                _configDirty = true;
            }

            if (_showHistory)
            {
                GUILayout.Space(6.0f);
                DrawHistoryDrawer();
            }

            GUI.DragWindow(new Rect(0.0f, 0.0f, WindowWidth - 28.0f, HeaderHeight));
        }

        private void DrawHeaderBar(HealthStatus health, bool companionReachable)
        {
            Rect headerRect = new Rect(0.0f, 0.0f, WindowWidth, HeaderHeight);
            GUI.Box(headerRect, GUIContent.none, _styles.HeaderBarStyle);

            if (_styles.DividerTexture != null)
            {
                GUI.DrawTexture(new Rect(0.0f, HeaderHeight - 1.0f, WindowWidth, 1.0f), _styles.DividerTexture);
            }

            Color dotColor = companionReachable && health != null && health.Ready
                ? ZThemeStyles.CommNetGreenColor
                : (companionReachable ? ZThemeStyles.CommNetOrangeColor : ZThemeStyles.CommNetRedColor);

            if (_styles.CircleTexture != null)
            {
                Color prev = GUI.color;
                GUI.color = dotColor;
                GUI.DrawTexture(new Rect(10.0f, 8.0f, 8.0f, 8.0f), _styles.CircleTexture);
                GUI.color = prev;
            }

            GUI.Label(new Rect(23.0f, 2.0f, 132.0f, 20.0f), "Mission Control", _styles.HeaderTitleStyle);

            string badgeText = companionReachable && health != null && health.Ready
                ? (string.IsNullOrEmpty(health.LlmDevice) ? "NPU" : health.LlmDevice)
                : (companionReachable ? "INIT" : "OFF");
            GUI.Label(new Rect(WindowWidth - 112.0f, 2.0f, 82.0f, 20.0f), badgeText, _styles.BadgeStyle);

            Rect closeRect = new Rect(WindowWidth - 23.0f, 3.0f, 18.0f, 18.0f);
            if (GUI.Button(closeRect, GUIContent.none, _styles.CloseButtonStyle))
            {
                IsVisible = false;
                if (_onCloseRequested != null)
                {
                    _onCloseRequested();
                }
            }

            if (_styles.CloseIconTexture != null)
            {
                Color prev = GUI.color;
                GUI.color = ZThemeStyles.MutedTextColor;
                GUI.DrawTexture(new Rect(closeRect.x + 3.0f, closeRect.y + 3.0f, 12.0f, 12.0f), _styles.CloseIconTexture);
                GUI.color = prev;
            }
        }

        private void DrawCompactContextRow(TelemetrySnapshot telemetry, bool companionReachable)
        {
            Rect row = GUILayoutUtility.GetRect(WindowWidth - 20.0f, 15.0f, GUILayout.Height(15.0f));
            if (telemetry != null && telemetry.InFlight)
            {
                if (_styles.CircleTexture != null)
                {
                    Color prev = GUI.color;
                    GUI.color = ZThemeStyles.GetCommNetColor(telemetry.CommNetState);
                    GUI.DrawTexture(new Rect(row.x + 1.0f, row.y + 4.0f, 7.0f, 7.0f), _styles.CircleTexture);
                    GUI.color = prev;
                }

                string vesselText = string.Format("{0} · {1}", telemetry.VesselName, telemetry.Situation);
                GUI.Label(new Rect(row.x + 12.0f, row.y, row.width - 12.0f, row.height), vesselText, _styles.MutedLabelStyle);
            }
            else if (!companionReachable)
            {
                GUI.Label(row, "Companion offline — passive standby", _styles.MutedLabelStyle);
            }
        }

        private void DrawTopActionRow(float unscaledTime)
        {
            GUILayout.BeginHorizontal();

            if (GUILayout.Button("DE", _language == DisplayLanguage.De ? _styles.SegmentLeftActiveStyle : _styles.SegmentLeftStyle, GUILayout.Width(34.0f), GUILayout.Height(20.0f)))
            {
                if (_language != DisplayLanguage.De)
                {
                    _language = DisplayLanguage.De;
                    MarkDirtyAndFlushImmediate(unscaledTime);
                }
            }

            if (GUILayout.Button("EN", _language == DisplayLanguage.En ? _styles.SegmentRightActiveStyle : _styles.SegmentRightStyle, GUILayout.Width(34.0f), GUILayout.Height(20.0f)))
            {
                if (_language != DisplayLanguage.En)
                {
                    _language = DisplayLanguage.En;
                    MarkDirtyAndFlushImmediate(unscaledTime);
                }
            }

            GUILayout.Space(6.0f);

            if (GUILayout.Button("Test", _styles.ButtonStyle, GUILayout.Width(54.0f), GUILayout.Height(20.0f)))
            {
                if (_onTriggerManualTest != null)
                {
                    _onTriggerManualTest();
                }
            }

            GUILayout.Space(6.0f);

            int count = _historySnapshot != null ? _historySnapshot.Count : 0;
            string logLabel = _showHistory
                ? string.Format("Log ({0}) \u25B4", count)
                : string.Format("Log ({0}) \u25BE", count);
            if (GUILayout.Button(logLabel, _showHistory ? _styles.AccentButtonStyle : _styles.ButtonStyle, GUILayout.ExpandWidth(true), GUILayout.Height(20.0f)))
            {
                _showHistory = !_showHistory;
                _windowRect.height = 10.0f;
            }

            GUILayout.EndHorizontal();
        }

        private void DrawToggleRow(float unscaledTime)
        {
            GUILayout.BeginHorizontal();
            bool newSubtitles = DrawPillToggle(_subtitlesEnabled, "Subtitles", 84.0f);
            GUILayout.Space(5.0f);
            bool newIdle = DrawPillToggle(_idleChatterEnabled, "Chatter", 84.0f);
            GUILayout.Space(5.0f);
            bool newAmbience = DrawPillToggle(_ambienceEnabled, "Ambience", 84.0f);
            GUILayout.EndHorizontal();

            if (newSubtitles != _subtitlesEnabled)
            {
                _subtitlesEnabled = newSubtitles;
                if (OnSubtitlesChanged != null)
                {
                    OnSubtitlesChanged(_subtitlesEnabled);
                }
            }

            if (newIdle != _idleChatterEnabled || newAmbience != _ambienceEnabled)
            {
                _idleChatterEnabled = newIdle;
                _ambienceEnabled = newAmbience;
                MarkDirtyAndFlushImmediate(unscaledTime);
            }
        }

        private bool DrawPillToggle(bool value, string label, float width)
        {
            Rect rect = GUILayoutUtility.GetRect(width, 20.0f, GUILayout.Width(width), GUILayout.Height(20.0f));
            bool clicked = GUI.Button(rect, label, value ? _styles.PillOnStyle : _styles.PillOffStyle);

            if (_styles.CircleTexture != null)
            {
                Color prev = GUI.color;
                GUI.color = value ? ZThemeStyles.AccentBlueColor : new Color(0.32f, 0.32f, 0.36f, 0.9f);
                GUI.DrawTexture(new Rect(rect.x + 6.0f, rect.y + 6.5f, 7.0f, 7.0f), _styles.CircleTexture);
                GUI.color = prev;
            }

            return clicked ? !value : value;
        }

        private float DrawPawSlider(string label, float value, float min, float max, string valueText)
        {
            Rect rect = GUILayoutUtility.GetRect(WindowWidth - 20.0f, 18.0f, GUILayout.Height(18.0f));
            int controlId = GUIUtility.GetControlID(FocusType.Passive, rect);
            Event evt = Event.current;

            bool isHot = GUIUtility.hotControl == controlId;
            bool isHover = rect.Contains(evt.mousePosition);

            switch (evt.GetTypeForControl(controlId))
            {
                case EventType.MouseDown:
                    if (evt.button == 0 && rect.Contains(evt.mousePosition))
                    {
                        GUIUtility.hotControl = controlId;
                        value = ComputeSliderValueFromMouse(rect, evt.mousePosition.x, min, max);
                        evt.Use();
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == controlId)
                    {
                        value = ComputeSliderValueFromMouse(rect, evt.mousePosition.x, min, max);
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == controlId)
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                    }
                    break;
            }

            float normalized = Mathf.Clamp01((value - min) / Mathf.Max(0.0001f, max - min));
            GUI.Box(rect, GUIContent.none, _styles.SliderTrackStyle);

            float fillWidth = normalized * rect.width;
            if (fillWidth >= 4.0f)
            {
                GUI.Box(
                    new Rect(rect.x, rect.y, fillWidth, rect.height),
                    GUIContent.none,
                    (isHot || isHover) ? _styles.SliderFillHoverStyle : _styles.SliderFillStyle);
            }

            GUI.Label(rect, label, _styles.SliderLabelStyle);
            GUI.Label(rect, valueText, _styles.SliderValueStyle);
            return value;
        }

        private static float ComputeSliderValueFromMouse(Rect rect, float mouseX, float min, float max)
        {
            float t = Mathf.Clamp01((mouseX - rect.x) / Mathf.Max(1.0f, rect.width));
            return Mathf.Lerp(min, max, t);
        }

        private void DrawHistoryDrawer()
        {
            _scrollPosition = GUILayout.BeginScrollView(
                _scrollPosition,
                false,
                true,
                GUIStyle.none,
                _styles.VerticalScrollbarStyle,
                _styles.LogDrawerStyle,
                GUILayout.Height(LogDrawerHeight));

            List<SubtitleItem> history = _historySnapshot ?? new List<SubtitleItem>();
            if (history.Count == 0)
            {
                GUILayout.Label("No transmissions recorded yet.", _styles.MutedLabelStyle);
            }
            else
            {
                for (int i = history.Count - 1; i >= 0; i--)
                {
                    SubtitleItem item = history[i];
                    if (item == null)
                    {
                        continue;
                    }

                    string speaker = string.IsNullOrEmpty(item.Speaker) ? item.SpeakerRole.ToString() : item.Speaker;
                    string text = SubtitleQueueManager.ResolveDisplayText(item, _language);

                    GUILayout.BeginHorizontal();
                    if (_styles.CircleTexture != null)
                    {
                        Rect dotRect = GUILayoutUtility.GetRect(10.0f, 14.0f, GUILayout.Width(10.0f), GUILayout.Height(14.0f));
                        Color prev = GUI.color;
                        GUI.color = ZThemeStyles.GetCommNetColor(item.CommNetState);
                        GUI.DrawTexture(new Rect(dotRect.x + 1.0f, dotRect.y + 4.0f, 6.0f, 6.0f), _styles.CircleTexture);
                        GUI.color = prev;
                    }

                    GUILayout.Label(speaker, _styles.SpeakerStyle, GUILayout.ExpandWidth(true));
                    GUILayout.Label(item.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"), _styles.LogTimeStyle);
                    GUILayout.EndHorizontal();

                    GUILayout.Label(text, _styles.LogEntryStyle, GUILayout.MaxWidth(WindowWidth - 42.0f));
                }
            }

            GUILayout.EndScrollView();
        }

        private void MarkDirtyAndFlushImmediate(float unscaledTime)
        {
            _configDirty = true;
            FlushConfig(unscaledTime);
        }

        private void FlushConfig(float unscaledTime)
        {
            _configDirty = false;
            _lastConfigSyncTime = unscaledTime;
            if (_onApplyConfig != null)
            {
                _onApplyConfig(new CompanionConfigUpdate
                {
                    Language = _language.ToCode(),
                    IdleChatterEnabled = _idleChatterEnabled,
                    ChatterFrequencySeconds = _chatterFrequencySeconds,
                    AmbienceEnabled = _ambienceEnabled,
                    MasterVolume = _masterVolume,
                    VoiceVolume = _voiceVolume
                });
            }
        }
    }
}

using System;
using System.Threading;
using KspMissionControl.Bridge.Core;
using KspMissionControl.Bridge.UI;
using KspMissionControl.Contracts;
using KSP.UI.Screens;
using ToolbarControl_NS;
using UnityEngine;

namespace KspMissionControl.Bridge
{
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public sealed class KmcToolbarRegistrar : MonoBehaviour
    {
        public const string ModNamespace = "KerbalMissionControl_NS";
        public const string ModDisplayName = "Kerbal Mission Control";

        private void Start()
        {
            try
            {
                ToolbarControl.RegisterMod(ModNamespace, ModDisplayName);
                Debug.Log("[KspMissionControl] Registered ToolbarControl mod: " + ModNamespace);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[KspMissionControl] ToolbarControl.RegisterMod failed: " + ex.Message);
            }
        }
    }

    [KSPAddon(KSPAddon.Startup.AllGameScenes, false)]
    public sealed class KmcSceneToolbar : MonoBehaviour
    {
        private const string ToolbarId = "KmcToolbarButton";
        private const string LargeIconPath = "KerbalMissionControl/PluginData/Textures/kmc_icon_38";
        private const string SmallIconPath = "KerbalMissionControl/PluginData/Textures/kmc_icon_24";

        private ToolbarControl _toolbarControl;

        private void Start()
        {
            if (HighLogic.CurrentGame == null || HighLogic.LoadedScene == GameScenes.MAINMENU)
            {
                return;
            }

            try
            {
                _toolbarControl = gameObject.AddComponent<ToolbarControl>();
                _toolbarControl.AddToAllToolbars(
                    OnToolbarTrue,
                    OnToolbarFalse,
                    ApplicationLauncher.AppScenes.FLIGHT |
                    ApplicationLauncher.AppScenes.MAPVIEW |
                    ApplicationLauncher.AppScenes.SPACECENTER |
                    ApplicationLauncher.AppScenes.TRACKSTATION |
                    ApplicationLauncher.AppScenes.VAB |
                    ApplicationLauncher.AppScenes.SPH,
                    KmcToolbarRegistrar.ModNamespace,
                    ToolbarId,
                    LargeIconPath,
                    SmallIconPath,
                    KmcToolbarRegistrar.ModDisplayName);

                if (KmcPlugin.Instance != null)
                {
                    KmcPlugin.Instance.BindSceneToolbar(_toolbarControl);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[KspMissionControl] AddToAllToolbars failed: " + ex.Message);
            }
        }

        private void OnToolbarTrue()
        {
            if (KmcPlugin.Instance != null)
            {
                KmcPlugin.Instance.SetRadioLogVisible(true);
            }
        }

        private void OnToolbarFalse()
        {
            if (KmcPlugin.Instance != null)
            {
                KmcPlugin.Instance.SetRadioLogVisible(false);
            }
        }

        private void OnDestroy()
        {
            if (_toolbarControl != null)
            {
                Destroy(_toolbarControl);
                _toolbarControl = null;
            }
        }
    }

    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public sealed class KmcPlugin : MonoBehaviour
    {
        private const float PollIntervalSeconds = 0.35f;
        private const float HealthIntervalSeconds = 3.0f;

        private static KmcPlugin _instance;

        private readonly SubtitleQueueManager _subtitleQueue = new SubtitleQueueManager();
        private readonly MainThreadUpdateBuffer _pendingUpdates = new MainThreadUpdateBuffer();
        private readonly ZThemeStyles _styles = new ZThemeStyles();

        private CompanionLauncher _launcher;
        private LocalhostClient _client;
        private TelemetryMonitor _telemetryMonitor;
        private SubtitleOverlayWindow _subtitleOverlay;
        private RadioLogWindow _radioLogWindow;
        private ToolbarControl _activeToolbar;

        private HealthStatus _latestHealth;
        private string _settingsPath;
        private float _lastPollTime;
        private float _lastHealthTime;
        private int _shuttingDown;
        private bool _loggedHealthReady;

        public static KmcPlugin Instance
        {
            get { return _instance; }
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(this);
        }

        private void Start()
        {
            Debug.Log("[KspMissionControl] Initializing Kerbal Mission Control Bridge...");

            _launcher = new CompanionLauncher();
            int port;
            if (_launcher.Start(out port))
            {
                _client = new LocalhostClient(port);
                _telemetryMonitor = new TelemetryMonitor(_client);
                _client.RequestHealthAsync(OnHealthUpdated);
            }
            else
            {
                Debug.LogWarning("[KspMissionControl] Companion unavailable; Bridge running in passive standby.");
            }

            _settingsPath = BridgeUiSettings.ResolveSettingsPath(KSPUtil.ApplicationRootPath);
            BridgeUiSettings savedSettings = BridgeUiSettings.LoadOrDefault(_settingsPath);

            _subtitleOverlay = new SubtitleOverlayWindow(_styles, _subtitleQueue, ToggleLanguage)
            {
                SubtitlesEnabled = savedSettings.SubtitlesEnabled
            };

            DisplayLanguage savedLang;
            if (DisplayLanguageExtensions.TryParse(savedSettings.Language, out savedLang))
            {
                _subtitleOverlay.ActiveLanguage = savedLang;
            }

            _radioLogWindow = new RadioLogWindow(
                _styles,
                _subtitleQueue,
                ApplyConfig,
                TriggerManualTest,
                () =>
                {
                    if (_activeToolbar != null)
                    {
                        _activeToolbar.SetFalse(false);
                    }
                });
            _radioLogWindow.LoadFromSettings(savedSettings);
            _radioLogWindow.OnSubtitlesChanged = enabled =>
            {
                if (_subtitleOverlay != null)
                {
                    _subtitleOverlay.SubtitlesEnabled = enabled;
                }
                SaveCurrentSettings();
            };
        }

        internal void BindSceneToolbar(ToolbarControl toolbar)
        {
            _activeToolbar = toolbar;
            if (_activeToolbar != null && _radioLogWindow != null)
            {
                if (_radioLogWindow.IsVisible)
                {
                    _activeToolbar.SetTrue(false);
                }
                else
                {
                    _activeToolbar.SetFalse(false);
                }
            }
        }

        internal void SetRadioLogVisible(bool visible)
        {
            if (_radioLogWindow != null)
            {
                _radioLogWindow.IsVisible = visible;
            }
        }

        private void Update()
        {
            float now = Time.unscaledTime;

            _pendingUpdates.DrainAndApply(
                _subtitleQueue,
                now,
                health =>
                {
                    _latestHealth = health;
                    if (!_loggedHealthReady && health != null && health.Ready)
                    {
                        _loggedHealthReady = true;
                        Debug.Log(string.Format(
                            "[KspMissionControl] Companion health Ready (LLM={0}, TTS={1}); telemetry exchange active.",
                            health.LlmDevice,
                            health.TtsDevice));

                        if (_client != null && _radioLogWindow != null)
                        {
                            BridgeUiSettings current = _radioLogWindow.ExportToSettings();
                            _client.PostConfigAsync(new CompanionConfigUpdate
                            {
                                Language = current.Language,
                                IdleChatterEnabled = current.IdleChatterEnabled,
                                ChatterFrequencySeconds = current.ChatterFrequencySeconds,
                                AmbienceEnabled = current.AmbienceEnabled,
                                MasterVolume = current.MasterVolume,
                                VoiceVolume = current.VoiceVolume
                            });
                        }
                    }
                },
                commState =>
                {
                    if (_subtitleOverlay != null)
                    {
                        _subtitleOverlay.CurrentCommNetState = commState;
                    }
                });

            if (_radioLogWindow != null)
            {
                _radioLogWindow.SyncHistorySnapshot();
            }

            if (_telemetryMonitor != null)
            {
                if (_radioLogWindow != null)
                {
                    _telemetryMonitor.MasterVolume = _radioLogWindow.MasterVolume;
                    _telemetryMonitor.VoiceVolume = _radioLogWindow.VoiceVolume;
                }
                _telemetryMonitor.Tick(now);
            }

            if (_client != null)
            {
                if (now - _lastPollTime >= PollIntervalSeconds)
                {
                    _lastPollTime = now;
                    long afterId = _subtitleQueue.LastPollId;
                    _client.PollChatterAsync(afterId, OnChatterPolled);
                }

                if (now - _lastHealthTime >= HealthIntervalSeconds)
                {
                    _lastHealthTime = now;
                    _client.RequestHealthAsync(OnHealthUpdated);
                }
            }
        }

        private void OnGUI()
        {
            float now = Time.unscaledTime;
            if (_subtitleOverlay != null)
            {
                _subtitleOverlay.Draw(now);
            }

            if (_radioLogWindow != null && HighLogic.LoadedScene != GameScenes.MAINMENU)
            {
                TelemetrySnapshot latest = _telemetryMonitor != null ? _telemetryMonitor.LatestSnapshot : null;
                bool reachable = _client != null && _client.IsCompanionReachable;
                _radioLogWindow.Draw(now, _latestHealth, latest, reachable);
            }
        }

        private void OnHealthUpdated(HealthStatus status)
        {
            _pendingUpdates.PostHealthStatus(status);
        }

        private void OnChatterPolled(ChatterPollResponse poll)
        {
            _pendingUpdates.PostChatterPoll(poll);
        }

        private void ToggleLanguage()
        {
            DisplayLanguage next = _subtitleOverlay != null && _subtitleOverlay.ActiveLanguage == DisplayLanguage.De
                ? DisplayLanguage.En
                : DisplayLanguage.De;

            if (_subtitleOverlay != null)
            {
                _subtitleOverlay.ActiveLanguage = next;
            }

            if (_radioLogWindow != null)
            {
                _radioLogWindow.Language = next;
            }

            if (_client != null)
            {
                _client.PostConfigAsync(new CompanionConfigUpdate
                {
                    Language = next.ToCode()
                });
            }

            SaveCurrentSettings();
        }

        private void ApplyConfig(CompanionConfigUpdate update)
        {
            if (update == null)
            {
                return;
            }

            if (_subtitleOverlay != null && !string.IsNullOrEmpty(update.Language))
            {
                _subtitleOverlay.ActiveLanguage = update.GetDisplayLanguage(_subtitleOverlay.ActiveLanguage);
            }

            if (_client != null)
            {
                _client.PostConfigAsync(update);
            }

            SaveCurrentSettings();
        }

        private void SaveCurrentSettings()
        {
            if (_radioLogWindow != null && !string.IsNullOrEmpty(_settingsPath))
            {
                _radioLogWindow.ExportToSettings().Save(_settingsPath);
            }
        }

        private void TriggerManualTest()
        {
            if (_telemetryMonitor != null)
            {
                _telemetryMonitor.TriggerManualTest();
            }
        }

        private void OnApplicationQuit()
        {
            ShutdownInternal();
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                ShutdownInternal();
                _instance = null;
            }
        }

        private void ShutdownInternal()
        {
            if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            {
                return;
            }

            Debug.Log("[KspMissionControl] Shutting down Kerbal Mission Control Bridge...");

            if (_telemetryMonitor != null)
            {
                _telemetryMonitor.Dispose();
                _telemetryMonitor = null;
            }

            if (_subtitleOverlay != null)
            {
                _subtitleOverlay.Dispose();
                _subtitleOverlay = null;
            }

            if (_launcher != null)
            {
                _launcher.Shutdown(_client);
                _launcher.Dispose();
                _launcher = null;
            }

            if (_client != null)
            {
                _client.Dispose();
                _client = null;
            }

            _styles.Dispose();
        }
    }
}

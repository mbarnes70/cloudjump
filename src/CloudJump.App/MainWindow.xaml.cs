using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App.Confirmations;
using CloudJump.App.Onboarding;
using CloudJump.App.Overlay;
using CloudJump.App.Tray;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Logging;
using CloudJump.Core.Settings;
using CloudJump.Core.Timeline;
using CloudJump.InstantCmds;
using CloudJump.Safety;
using CloudJump.Voice;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace CloudJump.App
{
    public sealed partial class MainWindow : Window
    {
        // === UI State ===
        private readonly ConfigStore _configStore;
        private readonly ProviderSidecar _sidecar;
        private readonly ObservableCollection<StepRow> _steps = [];
        // P2-33: six-clock timing log rows (loaded from the CloudJump runs folder; see RunTimelineStore).
        // Row type (not the Core record) because the XAML source generator cannot
        // emit reflection metadata for required/init members — see RunTimelineRow.
        private readonly ObservableCollection<RunTimelineRow> _runTimelineEntries = [];
        private readonly ObservableCollection<ConfirmationPillViewModel> _pills = [];
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiQueue;
        private Microsoft.UI.Xaml.DispatcherTimer? _timer;
        private DateTime _phaseStartTime;
        private CancellationTokenSource? _cts;
        private Task? _runningTask;
        private bool _running;
        private string? _replayPath;

        // === Confirmation pill wiring (P2-6) ===
        private readonly SafetyConfig _safetyConfig = new();
        private readonly ConfirmationGate _gate;
        private readonly ConfirmationPillPresenter _pillPresenter;

        // Phase 2 wiring: real safety composition (SafetyService + InputService + CaptureService).
        private SafetyComposition? _composition;
        private SessionMode _defaultMode = SessionMode.DryRun;
        private AppSettings _settings = AppSettings.CreateDefault()!;

        // Track added steps to prevent duplicates (CallId is unique per action)
        private readonly HashSet<string> _addedCallIds = [];

        // === Settings loaded from Core store + sidecar ===
        private string _endpoint = "http://192.168.5.70:8096/v1";
        private string _model = "Qwen4-35B-A3B";
        private string _apiKeyEnv = "CLOUDJUMP_API_KEY";
        private string _reasoningEffort = "none";
        private string _providerType = "openai-compatible"; // "fake" or "openai-compatible"

        // === P2-10: capture exclusion list (sidecar-persisted, live) ===
        private readonly CaptureExclusionStore _exclusionStore = CaptureExclusionStore.Load();
        private readonly MutableExcludeListCapturePolicy _capturePolicy = new();

        // === P2-10: task panel ===
        private readonly ObservableCollection<TaskRow> _tasks = [];
        private TaskRow? _activeTask;
        private Microsoft.UI.Xaml.DispatcherTimer? _taskTimer;

        // Suppresses SelectionChanged handlers while programmatically initializing UI state.
        private bool _suppressModeEvents;
        // Guards the saving settings handlers (OnVoiceSettingsLostFocus / OnUpdateCheckChanged)
        // against PROGRAMMATIC UI updates during InitializeSettingsUi. Without this, the
        // combo's SelectionChanged fires while the window is still constructing, saving
        // settings.json BEFORE the IsFirstRun() check — so first-run onboarding never shows
        // on a clean machine (root cause of the Phase-4 onboarding failure, 2026-12-21).
        private bool _suppressSettingsEvents;

        // === Dev hook: CJ_DEV_FAKE_SCRIPT env var ===
        private List<FakeProviderResponse>? _scriptedResponses;

        // === P2-17: updater (GitHub feed, Ed25519, consent-gated self-update) ===
                private readonly UpdateService _updateService;
                private Microsoft.UI.Xaml.DispatcherTimer? _updateCheckTimer;
                private bool _updateCheckEnabled;

        // === P2-35: App frame provider for the live session ===
        private AppFrameProvider? _appFrameProvider;

        // === P6-1: Real session factory for real action execution ===
        private RealSessionFactory? _realSessionFactory;

        private void StopFrameProvider()
        {
            _appFrameProvider?.Dispose();
            _appFrameProvider = null;
        }

        public MainWindow()
        {
            this.InitializeComponent();

            // Load settings from Core ConfigStore (production default: %APPDATA%\CloudJump\settings.json)
            _configStore = ConfigStore.CreateProductionDefault();
            var loadResult = _configStore.Load();
            _settings = loadResult.Settings;
            ApplyLoadedSettings(_settings);

            // Load provider type from app-owned sidecar (not in Core ConfigStore).
            // On first run (sidecar file missing), default to "fake" for an offline-safe demo.
            _sidecar = ProviderSidecar.Load();
            if (!File.Exists(ProviderSidecar.FilePath))
            {
                // Fresh install: use "fake" provider with built-in demo script.
                _providerType = "fake";
                BootLog.Info("[onboarding] fresh install: defaulting provider to 'fake' for offline demo");
            }
            else if (!string.IsNullOrWhiteSpace(_sidecar.ProviderType))
            {
                _providerType = _sidecar.ProviderType;
            }

            // Load scripted fake responses if dev env var is set
            LoadFakeScriptIfConfigured();

            // Sync UI text boxes
            EndpointBox.Text = _endpoint;
            ModelBox.Text = _model;
            ProviderBox.Text = _providerType;

            // Set data context on the root grid for ListView ItemsSource binding
            // (WinUI 3 Window does not expose DataContext directly)
            RootGrid.DataContext = this;

            _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            // Initialize update service with Ed25519 crypto provider (fail-closed)
            var cryptoProvider = new Ed25519CryptoService();
            _updateService = new UpdateService(httpClient: null, cryptoProvider: cryptoProvider);

            // Start periodic update check if enabled
            if (_updateCheckEnabled)
            {
                StartPeriodicUpdateCheck();
            }

            // Phase 2 wiring: compose the real SafetyService (gate + kill switch +
            // takeover + gated InputService + policy-gated CaptureService). The pill
            // presenter binds to SafetyService.Confirmations, so pills raised by the
            // real safety flow render through the same presenter. The shared
            // _safetyConfig instance keeps the AutoProceedCheck toggle live.
            _composition = SafetyComposition.Create(_settings, _safetyConfig, _defaultMode, _capturePolicy);
            _gate = _composition.PillGate;
            _composition.Safety.Stopped += OnSafetyStopped;
            _composition.Safety.StartMonitoring();
            BootLog.Info(_composition.Safety.HooksActive
                ? $"[safety] composed (mode={_composition.Safety.Mode}); kill-switch hooks active"
                : $"[safety] composed (mode={_composition.Safety.Mode}); kill-switch hooks FAILED: {_composition.Safety.HookFailureDetail}");
            this.Closed += OnWindowClosed;

            _pillPresenter = new ConfirmationPillPresenter(
                _gate,
                _pills,
                _safetyConfig,
                marshal: a => _uiQueue.TryEnqueue(() => a()),
                log: msg =>
                {
                    BootLog.Info($"[confirm] {msg}");
                    _uiQueue.TryEnqueue(() => StatusLine.Text = msg);
                });

            // === P2-10 initialization ===
            InitializeSettingsUi();
            InitializeTaskPanel();

            // === P2-33: load the most recent six-clock timing log (off UI thread). ===
            RefreshRunTimeline();

            // === P2-12: deterministic overlay demo when CJ_DEV_TEST_OVERLAY=1 ===
            // (the orchestrator can verify the overlay without typing anything)
            if (Environment.GetEnvironmentVariable("CJ_DEV_TEST_OVERLAY") == "1")
            {
                var timer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    RunOverlayDemo();
                };
                timer.Start();
            }

            // === P2-11 (§6.10): first-run onboarding — shown when no settings
            // file exists yet, i.e. the user has never completed setup. ===
            // Deferred until the content tree is loaded: a ContentDialog needs a
            // connected XamlRoot, which is null while the window is still in its
            // constructor (root cause of the silent first-run failure, 2026-12-21).
            if (IsFirstRun())
            {
                void OnRootLoaded(object? s, RoutedEventArgs e)
                {
                    RootGrid.Loaded -= OnRootLoaded;
                    _ = ShowOnboardingAsync(firstRun: true);
                }
                RootGrid.Loaded += OnRootLoaded;
            }
        }

        // === P2-12: overlay wiring ===

        private ScreenOverlayWindow Overlay => _overlay ??= ScreenOverlayWindow.GetOrCreate();
        private ScreenOverlayWindow? _overlay;

        /// <summary>
        /// Deterministic overlay demo: state indicator + a highlight rectangle
        /// over the foreground window. Bounds are the foreground window's
        /// PHYSICAL pixel rect (GetWindowRect under a PerMonitorV2 process —
        /// exactly what CloudJump.Uia reports for element bounding rects), so
        /// the placement proves physical-pixel correctness at any DPI.
        /// </summary>
        private void RunOverlayDemo()
        {
            var overlay = Overlay;
            overlay.SetState(OverlayAgentState.Acting);
            var bounds = GetForegroundWindowRect();
            overlay.ShowElementHighlight("#12 Button", bounds);
            overlay.ShowNotice("Overlay demo — no confirmation is pending (pill presenter owns confirmations).");

            var hide = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            hide.Tick += (_, _) =>
            {
                hide.Stop();
                if (!_running) overlay.Hide();
            };
            hide.Start();
        }

        private void OnTestOverlayClicked(object sender, RoutedEventArgs e)
        {
            RunOverlayDemo();
            StatusLine.Text = "Overlay demo: state pill + #12 highlight over the foreground window (auto-hides in 8 s).";
        }

        /// <summary>
        /// Highlight coords source of truth: element bounding rectangles arrive as
        /// physical screen pixels from CloudJump.Uia (IUIAutomationAdapter
        /// .GetBoundingRectangle). This demo uses the foreground window rect, which
        /// is the same coordinate space under a PerMonitorV2 process.
        /// </summary>
        private static System.Drawing.Rectangle GetForegroundWindowRect()
        {
            var hwnd = GetForegroundWindowNative();
            if (hwnd == IntPtr.Zero)
                return new System.Drawing.Rectangle(100, 100, 400, 200);
            return GetWindowRectPhysical(hwnd, out var r) ? r
                            : new System.Drawing.Rectangle(100, 100, 400, 200);
                    }

                    [System.Runtime.InteropServices.DllImport("user32.dll")]
                    private static extern IntPtr GetForegroundWindowNative();

                    [System.Runtime.InteropServices.DllImport("user32.dll")]
                    private static extern IntPtr GetForegroundWindow();

                    [System.Runtime.InteropServices.DllImport("user32.dll")]
                    private static extern IntPtr GetDesktopWindow();

                    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
                    private struct RECTOverlay { public int Left, Top, Right, Bottom; }

                    [System.Runtime.InteropServices.DllImport("user32.dll")]
                    private static extern bool GetWindowRectOverlay(IntPtr hwnd, out RECTOverlay rect);

                    private static bool GetWindowRectPhysical(IntPtr hwnd, out System.Drawing.Rectangle managed)
        {
            managed = default;
            if (!GetWindowRectOverlay(hwnd, out var r)) return false;
            managed = System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            return managed.Width > 0 && managed.Height > 0;
        }

        /// <summary>Overlay follows the phase label: planning→Thinking, executing→Acting.</summary>
        private void UpdateOverlayPhase(string phase)
        {
            var state = phase switch
            {
                "planning" or "starting" => OverlayAgentState.Thinking,
                "executing" => OverlayAgentState.Acting,
                _ => (OverlayAgentState?)null,
            };
            if (state is { } s) Overlay.SetState(s);
        }

        private void HideOverlay() => _overlay?.Hide();

        public ObservableCollection<StepRow> Steps => _steps;
        public ObservableCollection<RunTimelineRow> RunTimelineEntries => _runTimelineEntries;
        public ObservableCollection<ConfirmationPillViewModel> Pills => _pills;
        public ObservableCollection<TaskRow> Tasks => _tasks;
        public ObservableCollection<string> Exclusions { get; } = [];

        private void ApplyLoadedSettings(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.Provider.BaseUrl)) _endpoint = s.Provider.BaseUrl;
            if (!string.IsNullOrWhiteSpace(s.Provider.Model)) _model = s.Provider.Model;
            if (!string.IsNullOrWhiteSpace(s.Provider.ApiKeyEnvVar)) _apiKeyEnv = s.Provider.ApiKeyEnvVar;
            if (!string.IsNullOrWhiteSpace(s.Provider.ReasoningEffort)) _reasoningEffort = s.Provider.ReasoningEffort;
            _defaultMode = s.Mode.DefaultMode;
            _updateCheckEnabled = s.UpdateCheckEnabled;
        }

        private void LoadFakeScriptIfConfigured()
        {
            _scriptedResponses = FakeScriptLoader.LoadFromEnv();
            if (_scriptedResponses != null)
            {
                BootLog.Info($"Loaded fake script ({_scriptedResponses.Count} responses)");
                // DEV HOOK: when CJ_DEV_FAKE_SCRIPT env var is set, auto-switch to fake provider
                if (_providerType != "fake")
                {
                    _providerType = "fake";
                    ProviderBox.Text = "fake";
                    BootLog.Info("Auto-switched provider to 'fake' per CJ_DEV_FAKE_SCRIPT env var");
                }
            }
        }

        // === P2-10: settings surface initialization ===

        private void InitializeSettingsUi()
        {
            _suppressModeEvents = true;
            _suppressSettingsEvents = true;
            try
            {
                // Mode selector from persisted DefaultMode.
                SelectModeItem(_defaultMode.ToString());

                // Drive opt-in from the shared SafetyConfig (in-memory; not persisted).
                DriveOptInCheck.IsChecked = _safetyConfig.DriveOptIn;

                // Safety toggles mirror the shared SafetyConfig instance.
                ConfirmSendCheck.IsChecked = _safetyConfig.ConfirmBeforeSend;
                ConfirmDeleteCheck.IsChecked = _safetyConfig.ConfirmBeforeDelete;
                ConfirmPayCheck.IsChecked = _safetyConfig.ConfirmBeforePay;
                ConfirmCredsCheck.IsChecked = _safetyConfig.ConfirmBeforeCredentials;
                TakeoverEnabledCheck.IsChecked = _safetyConfig.TakeoverEnabled;
                KillSwitchEnabledCheck.IsChecked = _safetyConfig.KillSwitchEnabled;

                // Update check toggle (stub, off by default).
                UpdateCheckEnabledCheck.IsChecked = _updateCheckEnabled;

                // Voice/STT placeholders (CloudJump.Voice is built in parallel; nothing referenced).
                var settings = _configStore.Load().Settings;
                SttLanguageBox.Text = settings.Voice.SttLanguage;
                SttEndpointBox.Text = settings.Voice.SttEndpoint;
                // P2-40: prefill an empty server path with the canonical
                // install location when it exists (stays empty otherwise).
                WhisperServerExeBox.Text = WhisperServerPathResolver.Resolve(settings.Voice.ServerExecutablePath);
                SelectComboByTag(WhisperModelCombo, settings.Voice.Model.ToString());

                // Capture exclusion list: sidecar -> policy + UI.
                _capturePolicy.UpdateExclusions(_exclusionStore.Exclusions);
                Exclusions.Clear();
                foreach (var e in _exclusionStore.Exclusions)
                    Exclusions.Add(e);
                BootLog.Info($"[capture] exclusion list loaded: {Exclusions.Count} user entr{(Exclusions.Count == 1 ? "y" : "ies")} (hard refusals always apply)");
            }
            finally
            {
                _suppressModeEvents = false;
                _suppressSettingsEvents = false;
            }
        }

        private void SelectModeItem(string tag)
        {
            foreach (var item in ModeCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    ModeCombo.SelectedItem = item;
                    return;
                }
            }
        }

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            foreach (var item in combo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
        }

        private static SessionMode? TryParseMode(string? tag) => tag?.ToLowerInvariant() switch
        {
            "dryrun" => SessionMode.DryRun,
            "background" => SessionMode.Background,
            "guide" => SessionMode.Guide,
            "drive" => SessionMode.Drive,
            _ => null,
        };

        private void OnModeSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressModeEvents) return;

            var tag = (ModeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var mode = TryParseMode(tag);
            if (mode is null || mode == _defaultMode) return;

            // Drive is gated behind the existing risk model: SafetyService.SetMode
            // returns false unless SafetyConfig.DriveOptIn is set (fail-closed).
            if (_composition is { } comp)
            {
                if (!comp.Safety.SetMode(mode.Value))
                {
                    // Revert the selector and surface why.
                    _suppressModeEvents = true;
                    try { SelectModeItem(comp.Safety.Mode.ToString()); }
                    finally { _suppressModeEvents = false; }
                    StatusLine.Text = mode == SessionMode.Drive
                        ? "Drive requires the Drive opt-in checkbox (explicit opt-in per DESIGN §6.3)."
                        : "Mode change rejected by SafetyService.";
                    return;
                }
            }

            _defaultMode = mode.Value;
            PersistMode(_defaultMode);
            StatusLine.Text = $"Session mode: {_defaultMode}";
        }

        private void OnDriveOptInChanged(object sender, RoutedEventArgs e)
        {
            if (_suppressModeEvents) return;
            _safetyConfig.DriveOptIn = DriveOptInCheck.IsChecked == true;

            // Unchecking while in Drive drops back to DryRun (fail-safe).
            if (!_safetyConfig.DriveOptIn && _composition is { } comp && comp.Safety.Mode == SessionMode.Drive)
            {
                comp.Safety.SetMode(SessionMode.DryRun);
                _defaultMode = SessionMode.DryRun;
                PersistMode(SessionMode.DryRun);
                _suppressModeEvents = true;
                try { SelectModeItem("DryRun"); }
                finally { _suppressModeEvents = false; }
                StatusLine.Text = "Drive opt-in removed — back to DryRun.";
            }
        }

        private void PersistMode(SessionMode mode)
        {
            try
            {
                var settings = _configStore.Load().Settings;
                settings.Mode.DefaultMode = mode;
                _configStore.Save(settings);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist mode: {Scrub(ex.Message)}");
            }
        }

        // === P2-10: capture exclusion editor ===

        private void OnExclusionKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                AddExclusionFromInput();
            }
        }

        private void OnAddExclusionClicked(object sender, RoutedEventArgs e) => AddExclusionFromInput();

        private void AddExclusionFromInput()
        {
            var name = ExclusionInput.Text.Trim();
            if (name.Length == 0) return;
            // Strip a trailing ".exe" for consistency with the hard-refusal matching.
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];

            _exclusionStore.Add(name);
            _capturePolicy.UpdateExclusions(_exclusionStore.Exclusions);
            if (!Exclusions.Contains(name, StringComparer.OrdinalIgnoreCase))
                Exclusions.Add(name);
            ExclusionInput.Text = string.Empty;
            StatusLine.Text = $"Capture exclusion added: {name}";
        }

        private void OnRemoveExclusionClicked(object sender, RoutedEventArgs e)
        {
            if (ExclusionListView.SelectedItem is not string selected) return;
            _exclusionStore.Remove(selected);
            _capturePolicy.UpdateExclusions(_exclusionStore.Exclusions);
            Exclusions.Remove(selected);
            StatusLine.Text = $"Capture exclusion removed: {selected}";
        }

        // === P2-10: voice/STT placeholder persistence (no CloudJump.Voice reference) ===

        private void OnVoiceSettingsLostFocus(object sender, RoutedEventArgs e)
        {
            if (_suppressSettingsEvents) return; // programmatic init must not persist (see field doc)
            try
            {
                var settings = _configStore.Load().Settings;
                settings.Voice.SttLanguage = SttLanguageBox.Text.Trim();
                settings.Voice.SttEndpoint = SttEndpointBox.Text.Trim();
                settings.Voice.ServerExecutablePath = WhisperServerExeBox?.Text.Trim() ?? "";
                if ((WhisperModelCombo.SelectedItem as ComboBoxItem)?.Tag as string is { } tag)
                    settings.Voice.Model = tag.Equals("Turbo", StringComparison.OrdinalIgnoreCase)
                        ? WhisperModel.Turbo : WhisperModel.Small;
                _configStore.Save(settings);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist voice settings: {Scrub(ex.Message)}");
            }
        }

        // === Voice glue (P3): PTT → mic → local STT → decider → task box ===

        private VoiceComposition? _voice;

        private async void OnEnableVoiceClicked(object sender, RoutedEventArgs e)
        {
            // Tear down any previous composition first (idempotent re-enable).
            if (_voice is not null)
            {
                _ = _voice.DisposeAsync().AsTask();
                _voice = null;
            }

            try
            {
                // Persist whatever is in the boxes before composing.
                // P2-40: an empty server path resolves to the canonical
                // install location when whisper is present there, so a fresh
                // machine enables voice with zero hand-typed paths.
                var settings = _configStore.Load().Settings;
                settings.Voice.SttLanguage = SttLanguageBox.Text.Trim();
                settings.Voice.SttEndpoint = SttEndpointBox.Text.Trim();
                var serverPath = WhisperServerPathResolver.Resolve(WhisperServerExeBox.Text.Trim());
                settings.Voice.ServerExecutablePath = serverPath;
                WhisperServerExeBox.Text = serverPath;
                _configStore.Save(settings);

                var composition = VoiceComposition.TryCreate(settings);
                if (composition.Session is null)
                {
                    VoiceStatusLabel.Text = "voice: unavailable";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    // Missing-whisper case (empty resolved path) deserves a
                    // hint about the canonical location; a configured-but-absent
                    // path already carries the exact path in composition.Error.
                    if (serverPath.Length == 0)
                        SetStatus($"voice: unavailable — no whisper server found (expected {WhisperServerPathResolver.CanonicalServerPath()}); install whisper.cpp or set the server path in settings.");
                    else
                        SetStatus(composition.Error ?? "Voice unavailable.");
                    BootLog.Info($"[voice] enable failed: {Scrub(composition.Error ?? "unknown")}");
                    return;
                }

                // P2-38: start the local whisper server BEFORE relying on
                // transcription. Idempotent (no-op when ready) and bounded by
                // the startup timeout; on failure stay on the
                // "voice: unavailable" path rather than letting PTT fail.
                VoiceStatusLabel.Text = "voice: starting server…";
                if (!await composition.StartServerAsync())
                {
                    VoiceStatusLabel.Text = "voice: unavailable";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    SetStatus(composition.Error ?? "Whisper server failed to start.");
                    BootLog.Info($"[voice] server start failed: {Scrub(composition.Error ?? "unknown")}");
                    await composition.DisposeAsync();
                    return;
                }

                _voice = composition;
                composition.Session.TranscriptReady += OnVoiceTranscriptReady;
                composition.Ptt.Held += () => DispatcherQueue.TryEnqueue(() =>
                    VoiceStatusLabel.Text = "voice: ● listening");
                composition.Ptt.Released += () => DispatcherQueue.TryEnqueue(() =>
                    VoiceStatusLabel.Text = "voice: transcribing…");
                VoiceStatusLabel.Text = "voice: on (Ctrl+Space)";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                SetStatus("Voice enabled. Hold Ctrl+Space, speak, release — the transcript fills the task box.");
            }
            catch (Exception ex)
            {
                VoiceStatusLabel.Text = "voice: error";
                SetStatus($"Voice could not start: {Scrub(ex.Message)}");
                BootLog.Info($"[voice] enable crashed: {Scrub(ex.Message)}");
            }
        }

        private async void OnDownloadServerClicked(object sender, RoutedEventArgs e)
        {
            if (DownloadServerButton.IsEnabled == false) return;

            // Disable the button during download
            DownloadServerButton.IsEnabled = false;
            VoiceStatusLabel.Text = "downloading server…";

            try
            {
                // Determine the destination directory (use the resolver path)
                string destDir = Path.GetDirectoryName(WhisperServerPathResolver.Resolve(WhisperServerExeBox.Text.Trim()))!;
                Directory.CreateDirectory(destDir);

                // Create the downloader
                using var downloader = new WhisperServerDownloader();

                // Check if already present and valid
                if (WhisperServerDownloader.IsServerPresentAndValid(destDir))
                {
                    string existingPath = Path.Combine(destDir, WhisperServerCatalog.ExpectedExeName);
                    WhisperServerExeBox.Text = existingPath;
                    VoiceStatusLabel.Text = "server: installed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus("Voice server already present and verified.");
                    return;
                }

                // Download with progress
                var progress = new Progress<DownloadProgress>(p =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (p.TotalBytes.HasValue)
                        {
                            int pct = (int)(p.Fraction!.Value * 100);
                            VoiceStatusLabel.Text = $"downloading server… {pct}%";
                        }
                        else
                        {
                            VoiceStatusLabel.Text = "downloading server…";
                        }
                    });
                });

                string path = await downloader.DownloadAsync(destDir, progress);

                // Update the UI
                WhisperServerExeBox.Text = path;
                VoiceStatusLabel.Text = "server: installed";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                SetStatus($"Voice server downloaded to {path}. Now click 'Enable Voice' to start.");
            }
            catch (OperationCanceledException)
            {
                VoiceStatusLabel.Text = "download cancelled";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                SetStatus("Voice server download cancelled.");
            }
            catch (Exception ex)
            {
                VoiceStatusLabel.Text = "download failed";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                SetStatus($"Voice server download failed: {Scrub(ex.Message)}");
            }
            finally
            {
                DownloadServerButton.IsEnabled = true;
            }
        }

        private async void OnDownloadModelClicked(object sender, RoutedEventArgs e)
        {
            if (DownloadModelButton.IsEnabled == false) return;

            // Disable the button during download
            DownloadModelButton.IsEnabled = false;
            VoiceStatusLabel.Text = "downloading model…";

            try
            {
                // Determine the selected model from the combo box
                string modelKey = "small"; // default
                if (WhisperModelCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                {
                    modelKey = tag.ToLowerInvariant(); // "small" or "turbo"
                }

                // Get the model info from the catalog
                var modelInfo = WhisperModelCatalog.Get(modelKey);

                // Determine the destination directory (match VoiceComposition.ExpectedModelPath)
                string destDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CloudJump", "models");
                Directory.CreateDirectory(destDir);

                // Create the downloader
                using var downloader = new ModelDownloader();

                // Check if already present and valid
                if (ModelDownloader.IsModelPresentAndValid(modelInfo, destDir))
                {
                    string existingPath = Path.Combine(destDir, modelInfo.FileName);
                    VoiceStatusLabel.Text = "model: installed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus($"Whisper model ({modelInfo.DisplayName}) already present and verified.");
                    return;
                }

                // Download with progress
                var progress = new Progress<DownloadProgress>(p =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (p.TotalBytes.HasValue)
                        {
                            int pct = (int)(p.Fraction!.Value * 100);
                            VoiceStatusLabel.Text = $"downloading model… {pct}%";
                        }
                        else
                        {
                            VoiceStatusLabel.Text = "downloading model…";
                        }
                    });
                });

                string path = await downloader.DownloadAsync(modelInfo, destDir, progress);

                // Update the UI
                VoiceStatusLabel.Text = "model: installed";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                SetStatus($"Whisper model ({modelInfo.DisplayName}) downloaded to {path}. Now click 'Enable Voice' to start.");
            }
            catch (OperationCanceledException)
            {
                VoiceStatusLabel.Text = "download cancelled";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                SetStatus("Whisper model download cancelled.");
            }
            catch (Exception ex)
            {
                VoiceStatusLabel.Text = "download failed";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                SetStatus($"Whisper model download failed: {Scrub(ex.Message)}");
            }
            finally
            {
                DownloadModelButton.IsEnabled = true;
            }
        }

        private void OnVoiceTranscriptReady(string transcript)
        {
            // Speech is intentional input: put it in the task box for review,
            // then run it (same path as typing + Run). Failures surface via
            // ShowStatus; nothing is ever typed into other apps from here.
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    TaskInput.Text = transcript;
                    VoiceStatusLabel.Text = "voice: captured";
                    SetStatus($"Voice captured: “{Scrub(truncate(transcript, 80))}” — starting run.");
                    OnRunClicked(sender: this, e: new RoutedEventArgs());
                }
                catch (Exception ex)
                {
                    SetStatus($"Voice transcript handling failed: {Scrub(ex.Message)}");
                }
            });
        }

        private static string truncate(string s, int max) =>
            s.Length <= max ? s : s[..max] + "…";

        private void SetStatus(string msg)
        {
            try { _uiQueue?.TryEnqueue(() => StatusLine.Text = msg); }
            catch { /* window closing */ }
        }

        // === P2-10: safety toggles -> live shared SafetyConfig ===

        private void OnSafetyToggleChanged(object sender, RoutedEventArgs e)
        {
            // The XAML sets IsChecked="True" on these checkboxes; the BAML parser
            // assigns fields and raises Checked in document order during
            // InitializeComponent, so later siblings are still null when the first
            // handler fires. Guard against that — the authoritative initial sync
            // is InitializeSettingsUi() (constructor, after full construction).
            if (ConfirmSendCheck is null || ConfirmDeleteCheck is null || ConfirmPayCheck is null
                || ConfirmCredsCheck is null || TakeoverEnabledCheck is null || KillSwitchEnabledCheck is null)
                return;

            // All knobs can only make the gate more cautious; mirrors SafetyConfig defaults.
            _safetyConfig.ConfirmBeforeSend = ConfirmSendCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforeDelete = ConfirmDeleteCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforePay = ConfirmPayCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforeCredentials = ConfirmCredsCheck.IsChecked == true;
            _safetyConfig.TakeoverEnabled = TakeoverEnabledCheck.IsChecked == true;
            _safetyConfig.KillSwitchEnabled = KillSwitchEnabledCheck.IsChecked == true;
        }

        // === P2-17: updater toggle ===
        private void OnUpdateCheckChanged(object sender, RoutedEventArgs e)
        {
            if (_suppressSettingsEvents) return; // programmatic init must not persist (see field doc)
            _updateCheckEnabled = UpdateCheckEnabledCheck.IsChecked == true;

            // Persist the setting through ConfigStore.
            try
            {
                var settings = _configStore.Load().Settings;
                settings.UpdateCheckEnabled = _updateCheckEnabled;
                _configStore.Save(settings);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist update check setting: {Scrub(ex.Message)}");
            }

            // Start or stop periodic update check
            if (_updateCheckEnabled)
            {
                StartPeriodicUpdateCheck();
            }
            else
            {
                StopPeriodicUpdateCheck();
            }
        }

        /// <summary>
        /// Called when user clicks "Check Now" button to manually check for updates.
        /// Checks for updates, downloads MSI, verifies, and prompts for install.
        /// </summary>
        private async void OnCheckNowClicked(object sender, RoutedEventArgs e)
        {
            if (CheckNowButton is null) return;

            // Disable button during check
            CheckNowButton.IsEnabled = false;
            StatusLine.Text = "Checking for updates…";

            try
            {
                var update = await _updateService.CheckForCurrentVersionAsync(default).ConfigureAwait(false);

                if (update is not null)
                {
                    StatusLine.Text = $"Update available: {update.Version}";
                    BootLog.Info($"[update] available: {update.Version} at {update.Url}");

                    // Download the MSI (Url is validated as non-null in CheckAsync)
                    StatusLine.Text = "Downloading update…";
                    var msiPath = await _updateService.DownloadMsiAsync(update.Url!, update.Sha256, default).ConfigureAwait(false);

                    if (msiPath != null)
                    {
                        StatusLine.Text = "Update downloaded. Verifying…";
                        // Install and relaunch (with consent prompt)
                        var installed = await _updateService.InstallAndRelaunchAsync(msiPath, update.Sha256, this).ConfigureAwait(false);
                        if (installed)
                        {
                            // Application will exit and relaunch - no further action needed
                            return;
                        }
                        else
                        {
                            StatusLine.Text = "Update installation cancelled or failed";
                        }
                    }
                    else
                    {
                        StatusLine.Text = "Update download failed";
                    }
                }
                else
                {
                    StatusLine.Text = "Up to date";
                }
            }
            catch (Exception ex)
            {
                StatusLine.Text = "Update check failed";
                BootLog.Info($"[update] check failed: {Scrub(ex.Message)}");
            }
            finally
            {
                CheckNowButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// Starts a periodic timer to check for updates in the background.
        /// </summary>
        private void StartPeriodicUpdateCheck()
        {
            _updateCheckTimer?.Stop();
            _updateCheckTimer = new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromHours(4) // Check every 4 hours
            };
            _updateCheckTimer.Tick += async (_, _) =>
            {
                try
                {
                    var update = await _updateService.CheckForCurrentVersionAsync(default).ConfigureAwait(false);
                    if (update is not null)
                    {
                        _uiQueue.TryEnqueue(() =>
                        {
                            StatusLine.Text = $"Update available: {update.Version}";
                            BootLog.Info($"[update] background check found: {update.Version}");
                        });
                    }
                }
                catch
                {
                    // Silently ignore background check failures
                }
            };
            _updateCheckTimer.Start();
        }

        /// <summary>
        /// Stops the periodic update check timer.
        /// </summary>
        private void StopPeriodicUpdateCheck()
        {
            _updateCheckTimer?.Stop();
            _updateCheckTimer = null;
        }

        // === P2-10: task panel ===

        private void InitializeTaskPanel()
        {
            _taskTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _taskTimer.Tick += (_, _) =>
            {
                foreach (var t in _tasks.Where(t => t.Status == "active"))
                    t.PhaseElapsed = $"{t.Phase}… {t.ElapsedSeconds}s";
            };
            _taskTimer.Start();
        }

        private void OnTaskDoneClicked(object sender, RoutedEventArgs e)
        {
            if (TaskListView.SelectedItem is TaskRow row)
            {
                row.Status = "done";
                row.PhaseElapsed = "";
                if (_activeTask == row) _activeTask = null;
            }
        }

        private void OnTaskClearClicked(object sender, RoutedEventArgs e)
        {
            foreach (var row in _tasks.Where(t => t.Status == "done").ToList())
                _tasks.Remove(row);
        }

        private TaskRow BeginTask(string title)
        {
            var row = new TaskRow { Title = title, Phase = "starting", Status = "active" };
            _tasks.Add(row);
            _activeTask = row;
            return row;
        }

        private void UpdateActiveTaskPhase(string phase)
        {
            if (_activeTask is { } t)
            {
                t.Phase = phase;
                t.PhaseElapsed = $"{phase}… {t.ElapsedSeconds}s";
            }
        }

        private void FinishActiveTask(string status)
        {
            if (_activeTask is { } t)
            {
                t.Status = status;
                t.PhaseElapsed = "";
                _activeTask = null;
            }
        }

        // === Event handlers ===

        // === P2-11: onboarding flow + guide mode narration (§6.10) ===

        /// <summary>
        /// First run = no settings file yet (%APPDATA%\CloudJump\CloudJump\settings.json),
        /// i.e. the user has never persisted any config. Once the onboarding
        /// Finish persists provider settings through OnSettingsLostFocus, this
        /// turns false and later launches open the normal console directly.
        /// </summary>
        private bool IsFirstRun()
            => !File.Exists(Path.Combine(_configStore.BasePath, "settings.json"));

        private void OnOnboardingClicked(object sender, RoutedEventArgs e)
            => _ = ShowOnboardingAsync(firstRun: false);

        /// <summary>
        /// Three-step onboarding dialog (welcome/privacy → provider pick →
        /// capture-exclusion primer + sample task). On Finish the picked
        /// provider fields flow through the same persistence path as manual
        /// edits, and the console is seeded with a first dry-run sample task
        /// the user can Run immediately ("onboarding reaches dry-run without
        /// hand-holding").
        /// </summary>
        private async System.Threading.Tasks.Task ShowOnboardingAsync(bool firstRun)
        {
            BootLog.Info($"[onboarding] ShowOnboardingAsync(firstRun={firstRun}) entered; XamlRoot={(Content.XamlRoot is null ? "NULL" : "ok")}");
            try
            {
                var dialog = new Onboarding.OnboardingDialog(_endpoint, _model, _providerType);
                dialog.Finished += () => _uiQueue.TryEnqueue(() =>
                {
                    // Persist through the exact path a manual settings edit uses.
                    EndpointBox.Text = dialog.EndpointText;
                    ModelBox.Text = dialog.ModelText;
                    ProviderBox.Text = dialog.ProviderText;
                    OnSettingsLostFocus(EndpointBox, new RoutedEventArgs());

                    if (firstRun && string.IsNullOrWhiteSpace(TaskInput.Text))
                        TaskInput.Text = "Open Notepad and type Hello";
                    StatusLine.Text = firstRun
                        ? "Onboarding complete — press Run to try the sample dry-run task."
                        : "Onboarding reviewed.";
                    // Surface the capture-exclusion primer's landing place.
                    SettingsExpander.IsExpanded = true;
                    BootLog.Info("[onboarding] finished; provider settings persisted");

                    // First-run auto-start: when ready for dry-run, start immediately
                    // (achieving "onboarding reaches dry-run without hand-holding")
                    if (firstRun && DryRunReadiness.Ready(_providerType, _endpoint, _model, TaskInput.Text, _defaultMode))
                    {
                        BootLog.Info("[onboarding] auto-starting dry-run for first-run");
                        // Small delay to let the status line update, then run
                        _ = Task.Delay(100).ContinueWith(_ =>
                        {
                            _uiQueue.TryEnqueue(() => OnRunClicked(EndpointBox, new RoutedEventArgs()));
                        });
                    }
                });

                var root = Content.XamlRoot;
                if (root is null)
                {
                    // XamlRoot can lag the Loaded event by a frame; wait briefly.
                    for (var i = 0; i < 50 && root is null; i++)
                    {
                        await System.Threading.Tasks.Task.Delay(100);
                        root = Content.XamlRoot;
                    }
                }
                if (root is null)
                {
                    BootLog.Info("[onboarding] failed to show: XamlRoot still null after 5s wait");
                    return;
                }
                await dialog.ShowAsync(root);
                BootLog.Info("[onboarding] dialog dismissed");
            }
            catch (Exception ex)
            {
                BootLog.Info($"[onboarding] failed to show: {Scrub(ex.ToString())}");
            }
        }

        /// <summary>
        /// Guide mode (§6.10): presentation layer over the existing planner
        /// step events. In Guide mode each step row is tagged [guide] and the
        /// narration strip explains what the step will do and why. Dry-run
        /// behavior is unchanged.
        /// </summary>
        private void UpdateGuideNarration(DryRunAction action, StepRow row)
        {
            if (_defaultMode != SessionMode.Guide)
                return;

            row.Status = "[guide]";
            GuideNarration.Text = $"#{action.TurnNumber} — {Onboarding.GuideNarrations.For(action.ActionType)}";
        }

        private void OnSettingsLostFocus(object sender, RoutedEventArgs e)
        {
            // Persist endpoint, model, provider type to Core ConfigStore + sidecar.
            // For "fake" provider, don't overwrite Core settings (keep defaults that pass validation
            // but aren't functionally needed for the offline demo).
            _endpoint = EndpointBox.Text.Trim();
            _model = ModelBox.Text.Trim();
            _providerType = ProviderBox.Text.Trim().ToLowerInvariant();

            // Only persist Core settings when NOT using fake (fake provider doesn't need endpoint/model)
            if (_providerType != "fake")
            {
                var settings = _configStore.Load().Settings;
                settings.Provider.BaseUrl = _endpoint;
                settings.Provider.Model = _model;
                settings.Provider.ReasoningEffort = _reasoningEffort;
                _configStore.Save(settings);
            }
            else if (!File.Exists(Path.Combine(_configStore.BasePath, "settings.json")))
            {
                // First run with the offline demo provider: persist the validated
                // defaults so IsFirstRun() (which watches settings.json) does not
                // re-trigger onboarding on every subsequent launch. The sidecar —
                // not Core settings — records that the provider is 'fake'.
                _configStore.Save(_configStore.Load().Settings);
                BootLog.Info("[onboarding] fake provider: persisted default settings so first-run does not re-trigger");
            }

            // Always save sidecar (provider type)
            _sidecar.ProviderType = _providerType;
            _sidecar.Save();
        }

        private void OnRunClicked(object sender, RoutedEventArgs e)
        {
            if (_running) return;

            // If a kill switch / takeover stopped the safety service earlier,
            // restart it so the new session isn't vetoed at the gate.
            if (_composition is { } comp && comp.Safety.IsStopped)
            {
                comp.Safety.Restart(_defaultMode);
                BootLog.Info($"[safety] restarted for new session (mode={comp.Safety.Mode})");
            }

            var taskText = TaskInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(taskText)) return;

            // Build UI initial state
            _steps.Clear();
            _addedCallIds.Clear(); // Reset duplicate tracking
            PhaseLabel.Text = "starting…";
            StatusLine.Text = "running…";
            CopyButton.IsEnabled = false;
            RunButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            _running = true;
            SetPhase("starting", 0);
            _replayPath = null;
            UpdateOverlayPhase("starting"); // P2-12: overlay shown while a session runs

            // P2-10: register the task in the task panel
            BeginTask(taskText);

            // Build PlannerConfig from UI + settings
            var config = BuildPlannerConfig(taskText);

            // Create provider
            IPlannerClient provider;
            if (_providerType == "fake")
            {
                provider = new FakeProvider();
                if (_scriptedResponses != null)
                {
                    foreach (var resp in _scriptedResponses)
                        ((FakeProvider)provider).PushResponse(resp);
                }
                else
                {
                    // No custom script: use built-in demo for first-run offline experience
                    foreach (var resp in FakeScriptLoader.BuiltInDemoScript())
                        ((FakeProvider)provider).PushResponse(resp);
                }
            }
            else
            {
                var options = new OpenAiCompatibleClientOptions
                {
                    BaseUrl = _endpoint,
                    ApiKeyEnvironmentVariable = _apiKeyEnv,
                    DefaultTimeoutSeconds = 120
                };
                provider = new OpenAiPlannerClientAdapter(new OpenAiCompatibleClient(options));
            }

            // Create planner session
            var replayDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "replay");
            Directory.CreateDirectory(replayDir);
            var replayFile = Path.Combine(replayDir, $"session_{DateTime.UtcNow:yyyyMMdd_HHmmss}.jsonl");
            _replayPath = replayFile; // P2-34: available to stop/fail projection paths

            // P2-35: Create AppFrameProvider for real frames from the CaptureService
            // When private mode is off, frames flow directly from CaptureService
            if (_composition is null)
            {
                // Safety: composition should always be available; fall back to empty provider
                _appFrameProvider = null;
            }
            else
            {
                _appFrameProvider = new AppFrameProvider(
                    _composition.Capture,
                    privateModeEnabled: false, // P2-35: private mode toggle is a follow-up
                    rectProvider: null);
            }

            // Determine if we should use the real action-execution path.
            // Real execution is enabled for Background mode, or Drive mode with opt-in.
            // DryRun and Guide modes always use the recording-only executor.
            var currentMode = _composition?.Safety.Mode ?? _defaultMode;
            var useRealExecution = currentMode == SessionMode.Background
                || (currentMode == SessionMode.Drive && _safetyConfig.DriveOptIn);

            IElementProvider elementProvider;
            IDryRunExecutor executor;

            if (useRealExecution && _composition is not null)
            {
                // Real execution path: create factory with the gated InputService and SafetyService
                var realFactory = new RealSessionFactory(_composition.Input, _composition.Safety);

                // Get the foreground window as the target (user's active window)
                // In Background mode, we act on whatever is in focus
                // In Drive mode with opt-in, we act on the foreground window
                IntPtr targetHwnd = GetForegroundWindow();
                if (targetHwnd == IntPtr.Zero)
                {
                    // Fallback to desktop if no foreground window
                    targetHwnd = GetDesktopWindow();
                }

                elementProvider = realFactory.CreateElementProvider(targetHwnd);
                executor = realFactory.CreateExecutor(targetHwnd);

                // Store factory for disposal after session
                _realSessionFactory = realFactory;
                BootLog.Info($"[session] Real execution enabled (mode={currentMode}, hwnd=0x{targetHwnd:X})");
            }
            else
            {
                // Dry-run / recording-only path (existing behavior)
                elementProvider = new EmptyElementProvider();
                executor = new RecordingDryRunExecutor();
                _realSessionFactory = null;
                BootLog.Info($"[session] Dry-run execution (mode={currentMode})");
            }

            var session = new PlannerSession(
                config,
                provider,
                elementProvider,
                _appFrameProvider is not null ? _appFrameProvider : (IFrameProvider)new EmptyFrameProvider(),
                new InstantCommandMatcherAdapter(new InstantCommandMatcher()),
                executor,
                replayFile);

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            // Run on background task, marshal UI updates via DispatcherQueue
            _runningTask = Task.Run(async () =>
            {
                try
                {
                    var result = await session.RunAsync(taskText, targetApp: null, ct);

                    _uiQueue.TryEnqueue(() => OnSessionFinished(result));
                }
                catch (OperationCanceledException)
                {
                    _uiQueue.TryEnqueue(() => OnSessionStopped());
                }
                catch (Exception ex)
                {
                    var scrubbed = Scrub(ex.Message);
                    _uiQueue.TryEnqueue(() => ReportFailure("session", scrubbed));
                }
            }, ct);

            // Start live tail of replay log
            StartReplayTail(replayFile, ct);
        }

        private PlannerConfig BuildPlannerConfig(string taskText)
        {
            // Provider string format: "fake:model" or "openai-compatible:baseUrl"
            string providerString;
            if (_providerType == "fake")
            {
                providerString = $"fake:{_model}";
            }
            else
            {
                providerString = $"openai-compatible:{_endpoint}";
            }

            return new PlannerConfig
            {
                Provider = providerString,
                ModelOverride = _model,
                MaxTurns = 25,
                ReasoningEffort = _reasoningEffort,
                Temperature = 0.1f,
                MaxTokens = 2048
            };
        }

        private void OnSessionFinished(PlannerSessionResult result)
        {
            _running = false;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            _timer?.Stop();
            _timer = null;
            
            // P6-1: Dispose real session factory
            _realSessionFactory?.Dispose();
            _realSessionFactory = null;
            
            // P2-35: Stop frame capture on session end
            StopFrameProvider();

            // Update UI with final status
            var statusText = result.Status switch
            {
                SessionStatus.Completed => "Completed",
                SessionStatus.Failed => "Failed",
                SessionStatus.MaxTurnsExceeded => "MaxTurnsExceeded",
                SessionStatus.Cancelled => "Cancelled",
                _ => result.Status.ToString()
            };

            PhaseLabel.Text = statusText;
            StatusLine.Text = $"Status: {statusText} | Turns: {result.TotalTurns} | Replay: {result.ReplayLogPath}";
            _replayPath = result.ReplayLogPath;
            CopyButton.IsEnabled = true;

            FinishActiveTask(statusText == "Completed" ? "done" : "failed");
            HideOverlay(); // P2-12: overlay hidden on session end

            // Log actions from result for completeness (some may not have been tailed yet)
            foreach (var action in result.Actions)
            {
                AddStep(action);
            }

            ProjectRunsAndRefresh(result.ReplayLogPath); // P2-34: project this session's replay -> runs\ first, then reload the timing view
        }

        private void OnSessionStopped()
        {
            _running = false;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            _timer?.Stop();
            _timer = null;
            
            // P6-1: Dispose real session factory
            _realSessionFactory?.Dispose();
            _realSessionFactory = null;
            
            // P2-35: Stop frame capture on session stop
            StopFrameProvider();

            PhaseLabel.Text = "stopped";
            StatusLine.Text = "Status: Stopped by user";
            CopyButton.IsEnabled = false;
            FinishActiveTask("stopped");
            HideOverlay(); // P2-12: overlay hidden on stop/kill
            ProjectRunsAndRefresh(_replayPath); // P2-34: project partial replay -> runs\, then reload the timing view
        }

        private void ReportFailure(string context, string message)
        {
            BootLog.Info($"{context}: {message}");
            StatusLine.Text = $"{context} — {message}";
            PhaseLabel.Text = "failed";
            _running = false;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            _timer?.Stop();
            _timer = null;
            
            // P6-1: Dispose real session factory
            _realSessionFactory?.Dispose();
            _realSessionFactory = null;
            
            // P2-35: Stop frame capture on failure
            StopFrameProvider();
            FinishActiveTask("failed");
            HideOverlay(); // P2-12: overlay hidden on failure
            if (context == "session")
                ProjectRunsAndRefresh(_replayPath); // P2-34: project partial replay -> runs\, then reload the timing view
        }

        private void OnStopClicked(object sender, RoutedEventArgs e)
        {
            if (!_running) return;
            _cts?.Cancel();
            // Also cancel any pending confirmations so nothing is left in flight.
            _pillPresenter.CancelAllPending();
        }

        // === P2-33: six-clock timing log (DESIGN.md §4.2 item 4, §6.4) ===

        /// <summary>
        /// P2-34: projects this session's replay log (%LOCALAPPDATA%\CloudJump\
        /// replay\session_&lt;ts&gt;.jsonl) into %LOCALAPPDATA%\CloudJump\runs\
        /// run_&lt;ts&gt;.jsonl on a background thread, THEN reloads the
        /// six-clock view so the session that just ended/stopped/failed is
        /// displayed. Never throws: projection failure degrades to a plain
        /// refresh (previous run file or empty state still shown).
        /// </summary>
        private void ProjectRunsAndRefresh(string? replayPath)
        {
            _ = Task.Run(async () =>
            {
                var projected = await RunTimelineProjector.ProjectAsync(
                    replayPath ?? string.Empty, RunTimelineStore.RunsDirectory);
                BootLog.Info($"[timeline] replay->runs: {projected.RecordsWritten} record(s), " +
                             $"{projected.SkippedReplayLines} malformed line(s) skipped -> {projected.RunFile ?? "(no run file)"}");
                RefreshRunTimeline();
            });
        }

        /// <summary>
        /// Reloads the most recent run file from %LOCALAPPDATA%\CloudJump\runs\
        /// on a background thread and applies the result on the UI thread.
        /// Never throws: a missing/empty/malformed log shows the empty state.
        /// </summary>
        private void RefreshRunTimeline()
        {
            _ = Task.Run(() =>
            {
                var result = RunTimelineStore.LoadLatest();
                _uiQueue.TryEnqueue(() => ApplyRunTimeline(result));
            });
        }

        private void ApplyRunTimeline(RunTimelineStore.LoadResult result)
        {
            _runTimelineEntries.Clear();
            foreach (var entry in result.ViewModel.Entries)
                _runTimelineEntries.Add(RunTimelineRow.From(entry));

            RunTimelineEmptyText.Visibility = result.ViewModel.Entries.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (result.SourceFile is null)
            {
                RunTimelineStatus.Text = "no timing log yet";
            }
            else
            {
                var name = Path.GetFileName(result.SourceFile);
                RunTimelineStatus.Text = result.ViewModel.SkippedCount > 0
                    ? $"{name} ({result.ViewModel.SkippedCount} malformed line(s) skipped)"
                    : name;
            }
        }

        private void OnRefreshTimelineClicked(object sender, RoutedEventArgs e) => RefreshRunTimeline();

        /// <summary>
        /// SafetyService stopped everything (Esc×2 kill switch or takeover).
        /// The service is already stopped and input released by the facade;
        /// tear down the running demo session and surface the reason.
        /// </summary>
        private void OnSafetyStopped(object? sender, SafetyStoppedEventArgs e)
        {
            BootLog.Info($"[safety] stopped: {e.Reason}");
            _cts?.Cancel();
            // Cancel pills BEFORE queuing the status message, so the presenter's
            // "cancelling all pending" doesn't overwrite our final status line.
            _pillPresenter.CancelAllPending();
            _uiQueue.TryEnqueue(() =>
            {
                _running = false;
                RunButton.IsEnabled = true;
                StopButton.IsEnabled = false;
                _timer?.Stop();
                _timer = null;
                
                // P6-1: Dispose real session factory
                _realSessionFactory?.Dispose();
                _realSessionFactory = null;
                
                // P2-35: Stop frame capture on safety stop
                StopFrameProvider();
                
                PhaseLabel.Text = "stopped";
                StatusLine.Text = $"Stopped by safety ({e.Reason}) — press Run to restart";
                FinishActiveTask("stopped");
                HideOverlay(); // P2-12: overlay hidden on kill switch
            });
        }

        private void OnWindowClosed(object sender, WindowEventArgs e)
        {
            // Stop periodic update check
            StopPeriodicUpdateCheck();
            
            // Dispose update service
            _updateService?.Dispose();

            // P6-1: Dispose real session factory
            _realSessionFactory?.Dispose();
            _realSessionFactory = null;
            
            // P2-35: Stop frame capture before composition disposal
            StopFrameProvider();
            
            // Stop kill-switch hooks and release anything held before the process exits.
            _composition?.Dispose();
            _composition = null;
            _overlay?.Dispose(); // P2-12: tear down the overlay thread
            _overlay = null;
            if (_voice is not null) // Voice glue: release mic + PTT hooks
            {
                _ = _voice.DisposeAsync().AsTask();
                _voice = null;
            }
        }

        private void OnTestConfirmation(object sender, RoutedEventArgs e)
        {
            // Apply the current AutoProceedCheck state to the shared SafetyConfig.
            _safetyConfig.CountdownAutoProceeds = AutoProceedCheck.IsChecked == true;

            var request = new ConfirmationRequest(
                ConfirmId: Guid.NewGuid().ToString("N"),
                Category: RiskCategory.Send,
                Prompt: "Send test email?",
                CountdownMs: 20_000);

            _ = _gate.RequestAsync(request);
        }

        private void OnPillCancel(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is ConfirmationPillViewModel vm)
            {
                vm.Cancel();
            }
        }

        private void OnPillNow(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is ConfirmationPillViewModel vm)
            {
                vm.Now();
            }
        }

        private void OnTaskKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            // In WinUI 3 TextBox, Shift+Enter inserts a newline natively;
            // any Enter that reaches this handler is a plain Enter — run the task.
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                OnRunClicked(sender, new RoutedEventArgs());
            }
        }

        private void OnCopyReplayPath(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_replayPath))
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(_replayPath);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            }
        }

        // === Phase timer (elapsed seconds while a turn is in flight) ===

        private void SetPhase(string phase, int turnNumber)
        {
            _phaseStartTime = DateTime.UtcNow;
            if (turnNumber == 0)
                PhaseLabel.Text = $"{phase}…";
            else
                PhaseLabel.Text = $"turn {turnNumber} ({phase}…)";

            _timer?.Stop();
            _timer = new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _timer.Tick += (_, _) =>
            {
                var elapsed = (int)(DateTime.UtcNow - _phaseStartTime).TotalSeconds;
                if (turnNumber == 0)
                    PhaseLabel.Text = $"{phase}… {elapsed}s";
                else
                    PhaseLabel.Text = $"turn {turnNumber} ({phase}… {elapsed}s)";
            };
            _timer.Start();
        }

        // === Live replay tail ===

        private ReplayTailReader? _tailReader;

        private void StartReplayTail(string replayFile, CancellationToken ct)
        {
            try
            {
                _tailReader = new ReplayTailReader(replayFile);
            }
            catch (IOException)
            {
                return; // file not yet created
            }

            // Poll for new lines every 500 ms while the session is running
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var events = await _tailReader.ReadNewLinesAsync(ct);
                        if (events != null)
                        {
                            foreach (var evt in events)
                            {
                                _uiQueue.TryEnqueue(() => HandleReplayEvent(evt));
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (IOException) { break; }

                    await Task.Delay(500, ct).ContinueWith(_ => { });
                }
            }, CancellationToken.None);
        }

        private void HandleReplayEvent(ReplayEvent evt)
        {
            switch (evt)
            {
                case DryRunActionEvent a:
                    AddStep(new DryRunAction
                    {
                        TurnNumber = a.TurnNumber,
                        ActionType = a.ActionType,
                        Parameters = JsonNode.Parse(a.ArgumentsJson) as JsonObject ?? new JsonObject(),
                        ElementRef = a.ElementRef,
                        TimestampMs = a.TimestampMs,
                        CallId = a.CallId
                    });
                    break;

                case TurnRequestEvent t:
                    SetPhase("planning", t.TurnNumber);
                    UpdateActiveTaskPhase("planning");
                    break;

                case ToolCallEvent tc:
                    SetPhase("executing", tc.TurnNumber);
                    UpdateActiveTaskPhase("executing");
                    break;

                case SessionEndEvent e:
                    // Final event; OnSessionFinished will overwrite with full result
                    var status = e.Status switch
                    {
                        SessionStatus.Completed => "Completed",
                        SessionStatus.Failed => "Failed",
                        SessionStatus.MaxTurnsExceeded => "MaxTurnsExceeded",
                        SessionStatus.Cancelled => "Cancelled",
                        _ => e.Status.ToString()
                    };
                    PhaseLabel.Text = status;
                    if (!string.IsNullOrEmpty(e.Error))
                        StatusLine.Text = $"Status: {status} | Error: {Scrub(e.Error)}";
                    FinishActiveTask(status == "Completed" ? "done" : "failed");
                    break;
            }
        }

        private void AddStep(DryRunAction action)
        {
            // Guard against duplicates: session finish may add actions already tailed.
            // Dedupe on ALL CallIds, not just "call_" prefixed ones (instant_/line_ also exist).
            if (_addedCallIds.Add(action.CallId))
            {
                var row = new StepRow
                {
                    TurnPrefix = $"#{action.TurnNumber}",
                    Detail = $"[{action.ActionType}] {FormatParams(action.Parameters)}",
                    Status = "[dry-run]"
                };
                _steps.Add(row);
                // Auto-scroll
                Timeline.ScrollIntoView(row);
            }
        }

        private static string FormatParams(JsonObject? obj)
        {
            if (obj == null || obj.Count == 0) return "";
            var parts = new List<string>();
            foreach (var kv in obj)
            {
                var val = kv.Value?.ToString() ?? "null";
                if (val.Length > 60) val = val[..57] + "…";
                parts.Add($"{kv.Key}={val}");
            }
            return string.Join(", ", parts);
        }

        // === Secret scrubbing ===
        private static string Scrub(string input)
            => CloudJump.Brain.SecretScrubbber.Scrub(input);

        // === Sidecar for provider type (not in Core ConfigStore) ===

        private sealed class ProviderSidecar
        {
            public string ProviderType { get; set; } = "openai-compatible";

            /// <summary>Full path to the sidecar file (for first-run detection).</summary>
            public static string FilePath => System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "provider_sidecar.json");

            private static string Path => FilePath;

            public static ProviderSidecar Load()
            {
                try
                {
                    if (File.Exists(Path))
                    {
                        var json = File.ReadAllText(Path);
                        return JsonSerializer.Deserialize<ProviderSidecar>(json) ?? new ProviderSidecar();
                    }
                }
                catch { }
                return new ProviderSidecar();
            }

            public void Save()
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(Path, json);
                }
                catch { }
            }
        }
    }

    // === StepRow for timeline ===
    public sealed class StepRow
    {
        public string TurnPrefix { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Status { get; set; } = "";
    }

    // === TaskRow for the P2-10 task panel (§6.6 / §6.10 item 7) ===
    public sealed class TaskRow : INotifyPropertyChanged
    {
        private string _title = "";
        private string _phase = "";
        private string _phaseElapsed = "";
        private string _status = "";
        private readonly DateTime _startedUtc = DateTime.UtcNow;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Title
        {
            get => _title;
            set { _title = value; Raise(nameof(Title)); }
        }

        /// <summary>Current phase, e.g. "planning" / "executing".</summary>
        public string Phase
        {
            get => _phase;
            set { _phase = value; Raise(nameof(Phase)); }
        }

        /// <summary>"planning… 8 s" style composite label (§6.10 item 7).</summary>
        public string PhaseElapsed
        {
            get => _phaseElapsed;
            set { _phaseElapsed = value; Raise(nameof(PhaseElapsed)); }
        }

        public string Status
        {
            get => _status;
            set { _status = value; Raise(nameof(Status)); }
        }

        public int ElapsedSeconds => (int)(DateTime.UtcNow - _startedUtc).TotalSeconds;

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
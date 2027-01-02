using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App.Confirmations;
using CloudJump.App.Onboarding;
using CloudJump.App.Overlay;
using CloudJump.App.Security;
using CloudJump.App.Services;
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
using Microsoft.UI.Xaml.Media;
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
        private string _model = "qwen4-35b";
        private string _apiKeyEnv = "CLOUDJUMP_API_KEY";
        private string _reasoningEffort = "none";
        // Provider type is fixed to "openai-compatible" (V1.1: free-text provider entry removed).

        // === P2-10: capture exclusion list (sidecar-persisted, live) ===
        private readonly CaptureExclusionStore _exclusionStore = CaptureExclusionStore.Load();
        private readonly MutableExcludeListCapturePolicy _capturePolicy = new();

        // === P2-10: task panel ===
        private readonly ObservableCollection<TaskRow> _tasks = [];
        private TaskRow? _activeTask;
        private Microsoft.UI.Xaml.DispatcherTimer? _taskTimer;

        // Suppresses SelectionChanged handlers while programmatically initializing UI state.
        private bool _suppressModeEvents;
        // Guards the LLM provider combo against firing during initialization.
        private bool _suppressLlmProviderEvents;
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

        // === FB-9: clean shutdown sequence ===
        private const int ShutdownTimeoutMs = 5000;
        private int _shutdownStarted; // Interlocked guard for idempotency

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

            // V1.1: provider is fixed to "openai-compatible"; the user-typed provider
            // entry (and the 'fake' offline demo default) was removed. The sidecar
            // remains only as a first-run marker (file created below by callers of
            // Save()) and is no longer read for provider selection.
            _sidecar = ProviderSidecar.Load();

            // Load scripted fake responses if dev env var is set (unused unless a
            // dev explicitly opts in; provider construction no longer consults it).
            LoadFakeScriptIfConfigured();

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

            // === FB-18 F2: surface the active mode in the main UI from startup ===
            UpdateModeIndicator();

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
            if (!string.IsNullOrWhiteSpace(s.Connections.LlmEndpoint)) _endpoint = s.Connections.LlmEndpoint;
            if (!string.IsNullOrWhiteSpace(s.Connections.LlmModel)) _model = s.Connections.LlmModel;
            if (!string.IsNullOrWhiteSpace(s.Connections.ApiKeyEnvVar)) _apiKeyEnv = s.Connections.ApiKeyEnvVar;
            if (!string.IsNullOrWhiteSpace(s.Connections.ReasoningEffort)) _reasoningEffort = s.Connections.ReasoningEffort;
            _defaultMode = s.Mode.DefaultMode;
            _updateCheckEnabled = s.UpdateCheckEnabled;
        }

        private void LoadFakeScriptIfConfigured()
        {
            _scriptedResponses = FakeScriptLoader.LoadFromEnv();
            // V1.1: Provider is fixed to "openai-compatible"; the fake/dev path is disabled.
            // Devs can still use the CJ_DEV_FAKE_SCRIPT env var to inject scripted
            // responses locally, but provider remains "openai-compatible".
            if (_scriptedResponses != null && _scriptedResponses.Count > 0)
            {
                BootLog.Info($"Loaded fake script ({_scriptedResponses.Count} responses) for local testing");
            }
        }

        // === P2-10: settings surface initialization ===

        private void InitializeSettingsUi()
        {
            _suppressModeEvents = true;
            _suppressSettingsEvents = true;
            try
            {
                // Connections UI (V1.1 FB-4/FB-6, F5 provider dropdown)
                PopulateLlmProviderCombo();
                
                // Apply preset defaults for model and API key (if provided and not already set)
                var preset = LlmProviderPreset.FindByUrl(_endpoint);
                if (preset is not null)
                {
                    if (!string.IsNullOrWhiteSpace(preset.Model) && string.IsNullOrWhiteSpace(LlmModelCombo.Text))
                    {
                        LlmModelCombo.Text = preset.Model;
                    }
                    if (!string.IsNullOrWhiteSpace(preset.ApiKey) && string.IsNullOrWhiteSpace(LlmApiKeyBox.Password))
                    {
                        LlmApiKeyBox.Password = preset.ApiKey;
                        DpapiKeyStore.StoreKey("llm", preset.ApiKey);
                    }
                }

                LlmModelCombo.Text = _model;
                TtsEndpointBox.Text = _settings.Connections.TtsEndpoint;

                // Load API keys from DPAPI (never from settings file)
                LlmApiKeyBox.Password = DpapiKeyStore.RetrieveKey("llm") ?? "";
                TtsApiKeyBox.Password = DpapiKeyStore.RetrieveKey("tts") ?? "";

                // Restore last connection-test results (status dots)
                var testResults = _settings.Connections.LastTestResults;
                UpdateLlmConnectionStatus(testResults.LlmStatus, testResults.LlmError);
                UpdateTtsConnectionStatus(testResults.TtsStatus, testResults.TtsError);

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
                // FB-16c: language is now a dropdown of spelled-out names; the
                // combo tags hold the ISO-639-1 codes ("" = Auto-detect) that
                // are persisted, so stored values round-trip unchanged.
                SelectComboByTag(SttLanguageCombo, settings.Voice.SttLanguage);
                SttEndpointBox.Text = settings.Voice.SttEndpoint;
                // P2-40: prefill an empty server path with the canonical
                // install location when it exists (stays empty otherwise).
                // FB-16b-A: the MSI-bundled copy (App-computed) is the
                // additive third fallback — check order configured ->
                // canonical -> bundled; downloads still beat bundled.
                WhisperServerExeBox.Text = WhisperServerPathResolver.Resolve(settings.Voice.ServerExecutablePath, bundledPath: BundledWhisperServerPath());
                UpdateServerPathLabel();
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

        /// <summary>
        /// Populates the LLM provider ComboBox with built-in presets.
        /// Selects the preset matching the current endpoint URL, or falls back
        /// to "Custom..." and prefills the custom TextBox.
        /// </summary>
        private void PopulateLlmProviderCombo()
        {
            _suppressLlmProviderEvents = true;
            try
            {
                LlmProviderCombo.Items.Clear();
                foreach (var preset in LlmProviderPreset.BuiltInPresets)
                {
                    LlmProviderCombo.Items.Add(new ComboBoxItem
                    {
                        Content = preset.Name,
                        Tag = preset.Url,
                    });
                }

                // Select the preset that matches the current endpoint, or "Custom..."
                string currentEndpoint = _endpoint;
                bool found = false;
                foreach (var item in LlmProviderCombo.Items.OfType<ComboBoxItem>())
                {
                    if (string.Equals(item.Tag as string, currentEndpoint, StringComparison.OrdinalIgnoreCase))
                    {
                        LlmProviderCombo.SelectedItem = item;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    // Select "Custom..." and prefill the text box
                    foreach (var item in LlmProviderCombo.Items.OfType<ComboBoxItem>())
                    {
                        if (string.Equals(item.Content as string, "Custom...", StringComparison.OrdinalIgnoreCase))
                        {
                            LlmProviderCombo.SelectedItem = item;
                            break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(currentEndpoint))
                    {
                        LlmEndpointBox.Text = currentEndpoint;
                    }
                    LlmEndpointBox.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _suppressLlmProviderEvents = false;
            }
        }

        /// <summary>
        /// Handles selection changes in the LLM provider dropdown.
        /// When a built-in preset is selected, hides the custom TextBox.
        /// When "Custom..." is selected, shows the custom TextBox for
        /// free-text endpoint entry.
        /// </summary>
        private void OnLlmProviderSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressLlmProviderEvents) return;

            var selected = LlmProviderCombo.SelectedItem as ComboBoxItem;
            string? url = selected?.Tag as string;

            if (string.IsNullOrEmpty(url))
            {
                // "Custom..." selected — show the free-text box
                LlmEndpointBox.Visibility = Visibility.Visible;
                LlmEndpointBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            }
            else
            {
                // Built-in preset selected — hide the free-text box
                LlmEndpointBox.Visibility = Visibility.Collapsed;
                LlmEndpointBox.Text = "";
                _endpoint = url;
                SaveLlmEndpoint();

                // Apply preset defaults for model and API key (if provided)
                var preset = LlmProviderPreset.FindByUrl(url);
                if (preset is not null)
                {
                    if (!string.IsNullOrWhiteSpace(preset.Model))
                    {
                        LlmModelCombo.Text = preset.Model;
                    }
                    if (!string.IsNullOrWhiteSpace(preset.ApiKey))
                    {
                        LlmApiKeyBox.Password = preset.ApiKey;
                        // Store to DPAPI so ResolveLlmApiKey() finds it
                        DpapiKeyStore.StoreKey("llm", preset.ApiKey);
                    }
                }
            }
        }

        private void SaveLlmEndpoint()
        {
            _suppressSettingsEvents = true;
            try
            {
                if (!string.IsNullOrWhiteSpace(_endpoint))
                {
                    _settings.Connections.LlmEndpoint = _endpoint.Trim();
                    _configStore.Save(_settings);
                }
            }
            finally
            {
                _suppressSettingsEvents = false;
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
                        ? $"{SessionModeDescriptions.Label(SessionMode.Drive)} requires the Drive opt-in checkbox (explicit opt-in per DESIGN §6.3)."
                        : "Mode change rejected by SafetyService.";
                    return;
                }
            }

            _defaultMode = mode.Value;
            PersistMode(_defaultMode);
            StatusLine.Text = $"Session mode: {SessionModeDescriptions.Label(_defaultMode)}" + (SessionModeDescriptions.IsNoOp(_defaultMode) ? " (plan-only — nothing executes)" : " (executes)");
            UpdateModeIndicator();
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
                StatusLine.Text = $"Drive opt-in removed — back to {SessionModeDescriptions.Label(SessionMode.DryRun)} (plans only, nothing runs).";
            }
            UpdateModeIndicator();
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

        // === FB-18 F2: persistent mode indicator ===

        /// <summary>
        /// Returns the effective session mode for display: the live composition mode
        /// if a session is active, otherwise the stored default mode. Also factors
        /// in the Drive opt-in gate.
        /// </summary>
        private SessionMode CurrentLiveMode()
        {
            var liveMode = _composition?.Safety.Mode ?? _defaultMode;
            // In Drive mode the safety config gate determines whether it's truly executing.
            return liveMode == SessionMode.Drive && !_safetyConfig.DriveOptIn
                ? SessionMode.DryRun
                : liveMode;
        }

        /// <summary>
        /// Updates the always-visible mode indicator with honest, user-facing words.
        /// Called on startup, mode change, and drive-opt-in change.
        /// </summary>
        private void UpdateModeIndicator()
        {
            var mode = CurrentLiveMode();
            var executing = mode == SessionMode.Background
                || (mode == SessionMode.Drive && _safetyConfig.DriveOptIn);

            ModeIndicator.Text = $"Mode: {SessionModeDescriptions.Indicator(mode)}";
            ToolTipService.SetToolTip(ModeIndicator, executing
                ? "Active mode — plans execute and send input to apps."
                : $"{SessionModeDescriptions.Describe(mode)}{Environment.NewLine}{SessionModeDescriptions.SwitchHint(mode)}");

            ChangeModeButton.Visibility = executing ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        }

        private void OnChangeModeButtonClicked(object sender, RoutedEventArgs e)
        {
            SettingsExpander.IsExpanded = true;
            ModeCombo?.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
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
                // FB-16c: language read from the dropdown tag (ISO code, "" =
                // auto-detect); STT endpoint is free text; server path stays
                // display-prefilled (P2-40) — persist only the user's value.
                settings.Voice.SttLanguage = CurrentSttLanguageCode();
                settings.Voice.SttEndpoint = SttEndpointBox.Text.Trim();
                var rawServerPath = WhisperServerExeBox?.Text.Trim() ?? "";
                settings.Voice.ServerExecutablePath = rawServerPath;
                if ((WhisperModelCombo.SelectedItem as ComboBoxItem)?.Tag as string is { } tag)
                    settings.Voice.Model = tag.Equals("Turbo", StringComparison.OrdinalIgnoreCase)
                        ? WhisperModel.Turbo : WhisperModel.Small;
                PersistVoiceSettings(settings);
                UpdateServerPathLabel();
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist voice settings: {Scrub(ex.Message)}");
            }
        }

        // FB-16c: combo handlers (SelectionChanged needs SelectionChangedEventArgs,
        // which the RoutedEventArgs-based LostFocus handler cannot bind).
        private void OnSttLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSettingsEvents) return;
            try
            {
                var settings = _configStore.Load().Settings;
                settings.Voice.SttLanguage = CurrentSttLanguageCode();
                PersistVoiceSettings(settings);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist voice settings: {Scrub(ex.Message)}");
            }
        }

        private void OnVoiceSettingsSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSettingsEvents) return;
            try
            {
                var settings = _configStore.Load().Settings;
                if ((WhisperModelCombo.SelectedItem as ComboBoxItem)?.Tag as string is { } tag)
                    settings.Voice.Model = tag.Equals("Turbo", StringComparison.OrdinalIgnoreCase)
                        ? WhisperModel.Turbo : WhisperModel.Small;
                PersistVoiceSettings(settings);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[settings] failed to persist voice settings: {Scrub(ex.Message)}");
            }
        }

        /// <summary>FB-16c: current STT language code from the dropdown ("" = auto-detect).</summary>
        private string CurrentSttLanguageCode()
            => ((SttLanguageCombo.SelectedItem as ComboBoxItem)?.Tag as string) ?? string.Empty;

        /// <summary>FB-16c: shared voice-settings persistence (single code path).</summary>
        private void PersistVoiceSettings(AppSettings settings)
        {
            _configStore.Save(settings);
        }

        /// <summary>FB-16c: refresh the read-only server path label in the
        /// default voice view (collapsed when the resolved path is empty).</summary>
        private void UpdateServerPathLabel()
        {
            var path = WhisperServerPathResolver.Resolve(
                _configStore.Load().Settings.Voice.ServerExecutablePath);
            if (string.IsNullOrWhiteSpace(path))
            {
                WhisperServerPathLabel.Visibility = Visibility.Collapsed;
            }
            else
            {
                WhisperServerPathLabel.Text = "Voice server: " + path;
                ToolTipService.SetToolTip(WhisperServerPathLabel, path);
                WhisperServerPathLabel.Visibility = Visibility.Visible;
            }
        }

        // === Voice glue (P3): PTT → mic → local STT → decider → task box ===

        private VoiceComposition? _voice;

        /// <summary>FB-16b-A: full path of the MSI-bundled whisper server
        /// copy (staged under <c>whisper\</c> in the install dir by
        /// packaging/build-installer.ps1; absent on dev/ZIP builds, where
        /// the resolver simply falls through to the canonical check).
        /// Computed here in the App layer and injected into the pure Core
        /// resolver — Core never inspects its own base directory.</summary>
        private static string BundledWhisperServerPath()
            => Path.Combine(AppContext.BaseDirectory, "whisper", "whisper-server.exe");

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
                // FB-16c: language from the dropdown tag (ISO code, "" = auto).
                settings.Voice.SttLanguage = CurrentSttLanguageCode();
                settings.Voice.SttEndpoint = SttEndpointBox.Text.Trim();
                var serverPath = WhisperServerPathResolver.Resolve(WhisperServerExeBox.Text.Trim(), bundledPath: BundledWhisperServerPath());
                settings.Voice.ServerExecutablePath = serverPath;
                WhisperServerExeBox.Text = serverPath;
                _configStore.Save(settings);
                UpdateServerPathLabel();

                var composition = VoiceComposition.TryCreate(settings);
                if (composition.Session is null)
                {
                    VoiceStatusLabel.Text = "voice: unavailable";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    // Missing-whisper case (empty resolved path) deserves a
                    // hint about the canonical location; a configured-but-absent
                    // path already carries the exact path in composition.Error.
                    if (serverPath.Length == 0)
                        SetStatus($"voice: unavailable — no whisper server found (expected {WhisperServerPathResolver.CanonicalServerPath()}). Download it with 'Download Voice Server' below, or install whisper.cpp manually, then click 'Enable Voice' again.");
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
                    _uiQueue.TryEnqueue(() =>
                    {
                        VoiceStatusLabel.Text = "voice: unavailable";
                        VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                        SetStatus($"Whisper server failed to start: {Scrub(composition.Error ?? "unknown start error")}. Make sure the download is complete and nothing is blocking 127.0.0.1:8080, then click 'Enable Voice' again.");
                    });
                    BootLog.Info($"[voice] server start failed: {Scrub(composition.Error ?? "unknown")}");
                    await composition.DisposeAsync();
                    return;
                }

                // t_3aa15ceb fix 1: "Enable Voice" ALSO runs the STT health
                // check — the SAME /health + transcription probe the Test
                // button uses (shared SttHealthCheck helper) — and lights the
                // STT dot green/red immediately, so the user gets real
                // feedback instead of a silent server.
                VoiceStatusLabel.Text = "voice: health check…";
                VoiceComposition.TryParseLoopbackPort(settings.Voice.SttEndpoint, out var sttPort, out _);
                var sttTarget = new Uri($"http://127.0.0.1:{sttPort}/");
                var modelFileName = WhisperModelCatalog.Get(
                    settings.Voice.Model == WhisperModel.Turbo ? "turbo" : "small").FileName;
                var check = await SttHealthCheck.CheckAsync(sttTarget, modelFileName);
                _uiQueue.TryEnqueue(() =>
                {
                    if (check.IsHealthy)
                    {
                        SetSttEndpointDot(SttEndpointStatus, healthy: true, detail: "transcription OK (auto-checked on enable)");
                    }
                    else
                    {
                        SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: check.Error ?? "unhealthy");
                    }
                });
                if (!check.IsHealthy)
                {
                    BootLog.Info($"[voice] enable health check flagged a problem: {Scrub(check.Error ?? "unknown")}");
                }

                _voice = composition;
                composition.Session.TranscriptReady += OnVoiceTranscriptReady;

                composition.Ptt.Held += () => DispatcherQueue.TryEnqueue(() =>
                    VoiceStatusLabel.Text = "voice: ● listening");
                composition.Ptt.Released += () => DispatcherQueue.TryEnqueue(() =>
                    VoiceStatusLabel.Text = "voice: transcribing…");
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "voice: on (Ctrl+Space)";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus("Voice enabled. Hold Ctrl+Space, speak, release — the transcript fills the task box.");
                });
            }
            catch (Exception ex)
            {
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "voice: error";
                    SetStatus($"Voice could not start: {Scrub(ex.Message)}. Check Settings → Voice, then click 'Enable Voice' again.");
                });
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
                // Determine the destination directory (use the resolver path).
                // FB-16a: fresh installs have an empty server box, and the
                // canonical exe does not exist yet — ResolveDownloadDirectory
                // falls back to the canonical install location so destDir is
                // never null (the old Path.GetDirectoryName(...)! crashed here).
                string destDir = WhisperServerPathResolver.ResolveDownloadDirectory(WhisperServerExeBox.Text.Trim());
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
                    UpdateServerPathLabel();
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
                _uiQueue.TryEnqueue(() =>
                {
                    WhisperServerExeBox.Text = path;
                    UpdateServerPathLabel();
                    VoiceStatusLabel.Text = "server: installed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus($"Voice server downloaded to {path}. Now click 'Enable Voice' to start.");
                });
            }
            catch (OperationCanceledException)
            {
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "download cancelled";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                    SetStatus("Voice server download cancelled.");
                });
            }
            catch (Exception ex)
            {
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "download failed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    SetStatus($"Voice server download failed ({Scrub(ex.Message)}). Check your internet connection, then click 'Download Voice Server' again.");
                });
            }
            finally
            {
                _uiQueue.TryEnqueue(() => DownloadServerButton.IsEnabled = true);
            }
        }

        private async void OnDownloadModelClicked(object sender, RoutedEventArgs e)
        {
            if (DownloadModelButton.IsEnabled == false) return;

            // Disable the button during download
            DownloadModelButton.IsEnabled = false;
            VoiceStatusLabel.Text = "downloading model…";

            // Determine the selected model from the combo box (FB-16c: hoisted
            // before the try so the catch block can name the model in its
            // status message).
            string modelKey = "small"; // default
            if (WhisperModelCombo.SelectedItem is ComboBoxItem selItem && selItem.Tag is string selTag)
            {
                modelKey = selTag.ToLowerInvariant(); // "small" or "turbo"
            }
            var modelInfo = WhisperModelCatalog.Get(modelKey);

            try
            {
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

                BootLog.Info($"[voice] model downloaded: {modelInfo.Key} ({modelInfo.FileName}) -> {path}");

                // Update the UI
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "model: installed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus($"Whisper model ({modelInfo.DisplayName}) downloaded to {path}. Now click 'Enable Voice' to start.");
                });
            }
            catch (OperationCanceledException)
            {
                BootLog.Info($"[voice] model download cancelled: {modelInfo.Key}");
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "download cancelled";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                    SetStatus("Whisper model download cancelled.");
                });
            }
            catch (Exception ex)
            {
                // FB-16b-B: log download failures to boot.log (fail-closed: no
                // partial files — ModelDownloader deletes the temp file itself).
                BootLog.Info($"[voice] model download failed: {modelInfo.Key}: {Scrub(ex.Message)}");
                _uiQueue.TryEnqueue(() =>
                {
                    VoiceStatusLabel.Text = "download failed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    SetStatus($"Whisper model ({modelInfo.DisplayName}) download failed ({Scrub(ex.Message)}). Check your internet connection, then click 'Download Voice Model' again.");
                });
            }
            finally
            {
                _uiQueue.TryEnqueue(() => DownloadModelButton.IsEnabled = true);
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
                    var updateText = update.IsForced
                        ? $"Update required: {update.Version} (minimum version enforced)"
                        : $"Update available: {update.Version}";
                    _uiQueue.TryEnqueue(() =>
                    {
                        StatusLine.Text = updateText;
                        StatusLine.Text = update.IsForced
                            ? "Update required — downloading…"
                            : "Downloading update…";
                    });
                    BootLog.Info($"[update] available: {update.Version} at {update.Url} (forced={update.IsForced})");

                    // Download the MSI (Url is validated as non-null in CheckAsync)
                    var msiPath = await _updateService.DownloadMsiAsync(update.Url!, update.Sha256, default).ConfigureAwait(false);

                    if (msiPath != null)
                    {
                        _uiQueue.TryEnqueue(() => StatusLine.Text = "Update downloaded. Verifying…");
                        // Install and relaunch (with consent prompt)
                        var installed = await _updateService.InstallAndRelaunchAsync(msiPath, update.Sha256, this, update.IsForced).ConfigureAwait(false);
                        if (installed)
                        {
                            // Application will exit and relaunch - no further action needed
                            return;
                        }
                        else
                        {
                            _uiQueue.TryEnqueue(() => StatusLine.Text = "Update installation cancelled or failed");
                        }
                    }
                    else
                    {
                        _uiQueue.TryEnqueue(() => StatusLine.Text = "Update download failed");
                    }
                }
                else
                {
                    _uiQueue.TryEnqueue(() => StatusLine.Text = "Up to date");
                }
            }
            catch (Exception ex)
            {
                _uiQueue.TryEnqueue(() => StatusLine.Text = "Update check failed");
                BootLog.Info($"[update] check failed: {Scrub(ex.Message)}");
            }
            finally
            {
                _uiQueue.TryEnqueue(() => CheckNowButton.IsEnabled = true);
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
        /// Four-step onboarding dialog (welcome/privacy → provider pick →
        /// session modes → capture-exclusion primer + sample task). On Finish
        /// the picked provider fields flow through the same persistence path as
        /// manual edits, and the console is seeded with a first dry-run sample
        /// task the user can Run immediately ("onboarding reaches dry-run
        /// without hand-holding"). FB-18 F1: the modes step states plainly that
        /// DryRun is the default and executes nothing.
        /// </summary>
        private async System.Threading.Tasks.Task ShowOnboardingAsync(bool firstRun)
        {
            BootLog.Info($"[onboarding] ShowOnboardingAsync(firstRun={firstRun}) entered; XamlRoot={(Content.XamlRoot is null ? "NULL" : "ok")}");
            try
            {
                // FB-16b-B: pass current voice model + server presence so the
                // new voice step pre-selects the persisted model and surfaces
                // the "Download Voice Server" hint when the server is absent.
                var settingsForVoice = _configStore.Load().Settings;
                var currentVoiceModelId = settingsForVoice.Voice.Model.ToString().ToLowerInvariant();
                // RM-0.2.0 follow-up (t_fc7d265f): inject the bundled path
                // (whisper\whisper-server.exe under the install dir, staged
                // x64-only) so a fresh MSI install with the shipped whisper
                // copy is correctly reported as present. The resolver's
                // precedence rules (configured > canonical > bundled, empty
                // when nothing exists) are unchanged and unit-tested in
                // CloudJump.Core.Tests; the check remains honest — when no
                // location has the exe, Resolve returns "" and the onboarding
                // hint still tells the user to install it.
                var voiceServerPresent = !string.IsNullOrWhiteSpace(
                    WhisperServerPathResolver.Resolve(
                        settingsForVoice.Voice.ServerExecutablePath,
                        bundledPath: BundledWhisperServerPath()));

                // Provider is fixed to "openai-compatible" (V1.1)
                var dialog = new Onboarding.OnboardingDialog(
                    _endpoint, _model, "openai-compatible",
                    currentVoiceModelId, voiceServerPresent);
                dialog.Finished += () => _uiQueue.TryEnqueue(() =>
                {
                    // Persist through the exact path a manual settings edit uses.
                    // Provider is fixed to "openai-compatible" (V1.1: no user-provider field).
                    // Update the provider combo to reflect the onboarding endpoint,
                    // then persist via the standard settings path.
                    _endpoint = dialog.EndpointText;
                    LlmModelCombo.Text = dialog.ModelText;
                    PopulateLlmProviderCombo();

                    // FB-16b-B: persist the selected voice model to settings.Voice.Model
                    var settings = _configStore.Load().Settings;
                    settings.Voice.Model = dialog.VoiceModelId switch
                    {
                        "turbo" => CloudJump.Core.Settings.WhisperModel.Turbo,
                        _ => CloudJump.Core.Settings.WhisperModel.Small,
                    };
                    _configStore.Save(settings);
                    BootLog.Info($"[onboarding] voice model persisted: {dialog.VoiceModelId}");

                    OnSettingsLostFocus(LlmEndpointBox, new RoutedEventArgs());

                    if (firstRun && string.IsNullOrWhiteSpace(TaskInput.Text))
                        TaskInput.Text = "Open Notepad and type Hello";
                    StatusLine.Text = firstRun
                        ? $"Onboarding complete — press Run to try the sample {SessionModeDescriptions.Label(SessionMode.DryRun)} task."
                        : "Onboarding reviewed.";
                    // Surface the capture-exclusion primer's landing place.
                    SettingsExpander.IsExpanded = true;
                    BootLog.Info("[onboarding] finished; connection settings persisted");

                    // First-run auto-start: when ready for dry-run, start immediately
                    // (achieving "onboarding reaches dry-run without hand-holding")
                    // Provider is "openai-compatible" (fixed), so pass that.
                    if (firstRun && DryRunReadiness.Ready("openai-compatible", _endpoint, _model, TaskInput.Text, _defaultMode))
                    {
                        BootLog.Info("[onboarding] auto-starting dry-run for first-run");
                        // Small delay to let the status line update, then run
                        _ = Task.Delay(100).ContinueWith(_ =>
                        {
                            _uiQueue.TryEnqueue(() => OnRunClicked(LlmEndpointBox, new RoutedEventArgs()));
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
            // Persist LLM endpoint, model and TTS endpoint to the Core ConfigStore
            // (Connections section). Provider type is fixed to "openai-compatible"
            // (V1.1: no user-typed provider; the sidecar is no longer used for it).
            
            // Determine the LLM endpoint: if "Custom..." is selected in the provider
            // dropdown, use the free-text box value; otherwise use the preset URL.
            var selectedPreset = LlmProviderCombo.SelectedItem as ComboBoxItem;
            string? presetUrl = selectedPreset?.Tag as string;
            if (string.IsNullOrEmpty(presetUrl))
            {
                // "Custom..." selected — use the free-text box
                _endpoint = LlmEndpointBox.Text.Trim();
            }
            else
            {
                // Built-in preset selected — use the preset URL
                _endpoint = presetUrl;
            }
            
            _model = LlmModelCombo.Text.Trim();

            var settings = _configStore.Load().Settings;
            settings.Connections.LlmEndpoint = _endpoint;
            settings.Connections.LlmModel = _model;
            settings.Connections.TtsEndpoint = TtsEndpointBox.Text.Trim();
            settings.Connections.ReasoningEffort = _reasoningEffort;
            _configStore.Save(settings);
        }

        // === V1.1 Connections: key storage, model refresh, connection tests ===

        private void OnLlmApiKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_suppressSettingsEvents) return;
            var key = LlmApiKeyBox.Password;
            if (string.IsNullOrWhiteSpace(key))
                DpapiKeyStore.DeleteKey("llm");
            else
                DpapiKeyStore.StoreKey("llm", key);
        }

        private void OnTtsApiKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_suppressSettingsEvents) return;
            var key = TtsApiKeyBox.Password;
            if (string.IsNullOrWhiteSpace(key))
                DpapiKeyStore.DeleteKey("tts");
            else
                DpapiKeyStore.StoreKey("tts", key);
        }

        private string? ResolveLlmApiKey()
        {
            // DPAPI-stored key takes precedence; environment variable is the fallback.
            var key = DpapiKeyStore.RetrieveKey("llm");
            if (string.IsNullOrWhiteSpace(key))
                key = Environment.GetEnvironmentVariable(_apiKeyEnv);
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }

        private async void OnRefreshModelsClicked(object sender, RoutedEventArgs e)
        {
            RefreshModelsButton.IsEnabled = false;
            RefreshModelsButton.Content = "…";
            // FB-11 UI wiring: model list uses the TYPED FetchModelsAsync so every
            // failure state (NotConfigured/Timeout/HttpError/NetworkError/
            // UnexpectedError) is surfaced on the status dot + log instead of
            // collapsing into a silently empty combo.
            try
            {
                var client = new ModelsApiClient(_endpoint, ResolveLlmApiKey(), timeoutSeconds: 15);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var fetch = await client.FetchModelsAsync(cts.Token);

                var models = fetch.Models.ToList();
                var current = _model;
                var fetchLabel = ModelFetchStatusUi.Describe(
                    fetch.Status, Scrub(fetch.ErrorMessage ?? string.Empty));
                if (fetch.IsSuccess)
                    BootLog.Info($"[models] refreshed: {models.Count} model(s) from {_endpoint}");
                else
                    BootLog.Info($"[models] refresh failed ({fetch.Status}): {fetchLabel}");

                _uiQueue.TryEnqueue(() =>
                {
                    UpdateModelFetchDot(fetch.Status, fetchLabel);
                    LlmModelCombo.Items.Clear();
                    if (fetch.IsSuccess)
                    {
                        LlmModelCombo.PlaceholderText = "";
                        foreach (var m in models)
                            LlmModelCombo.Items.Add(m);

                        if (models.Contains(current))
                            LlmModelCombo.SelectedItem = current;
                        else if (models.Count > 0)
                        {
                            LlmModelCombo.SelectedItem = models[0];
                            _model = models[0];
                        }
                    }
                    else
                    {
                        // Never-silent: the combo stays empty, but the reason is on
                        // the status dot tooltip and in the log above.
                        LlmModelCombo.PlaceholderText = "Model list unavailable — hover the status dot";
                    }
                });
            }
            catch (Exception ex)
            {
                // Caller-cancelled or unexpected exception from the fetch itself:
                // still never silent (FB-11 contract).
                BootLog.Info($"[models] refresh failed: {Scrub(ex.Message)}");
                var message = Scrub(ex.Message);
                _uiQueue.TryEnqueue(() =>
                {
                    UpdateModelFetchDot(ModelsFetchStatus.UnexpectedError, message);
                    LlmModelCombo.PlaceholderText = "Model list unavailable — hover the status dot";
                });
            }
            finally
            {
                _uiQueue.TryEnqueue(() =>
                {
                    RefreshModelsButton.IsEnabled = true;
                    RefreshModelsButton.Content = "Refresh";
                });
            }
        }

        private async void OnTestLlmConnectionClicked(object sender, RoutedEventArgs e)
        {
            TestLlmConnectionButton.IsEnabled = false;
            UpdateLlmConnectionStatus(ConnectionStatus.Testing, null);
            ConnectionTestResult result;
            try
            {
                var client = new ModelsApiClient(_endpoint, ResolveLlmApiKey(), timeoutSeconds: 15);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                result = await client.TestConnectionAsync(cts.Token);
            }
            catch (Exception ex)
            {
                result = ConnectionTestResult.Failure(Scrub(ex.Message), ConnectionStatus.Failed);
            }
            finally
            {
                _uiQueue.TryEnqueue(() => TestLlmConnectionButton.IsEnabled = true);
            }

            _uiQueue.TryEnqueue(() =>
            {
                UpdateLlmConnectionStatus(result.Status, result.Error);

                // Persist the last test outcome (status + reason; never the key).
                var settings = _configStore.Load().Settings;
                settings.Connections.LastTestResults.LlmStatus = result.Status;
                settings.Connections.LastTestResults.LlmError = result.Error;
                settings.Connections.LastTestResults.LastTestedAt = DateTimeOffset.UtcNow;
                _configStore.Save(settings);
            });
        }

        private async void OnTestTtsConnectionClicked(object sender, RoutedEventArgs e)
        {
            TestTtsConnectionButton.IsEnabled = false;
            UpdateTtsConnectionStatus(ConnectionStatus.Testing, null);
            ConnectionTestResult result;
            try
            {
                var ttsEndpoint = TtsEndpointBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(ttsEndpoint))
                {
                    // t_3aa15ceb fix 2: TTS is optional in v1 (text-only product,
                    // DESIGN.md) — an unset endpoint is "not configured" (neutral),
                    // never a red "Failed". The old default pointed at the whisper
                    // STT server, which 404'd on TTS and showed false red.
                    result = ConnectionTestResult.NotConfigured("TTS is not configured (optional in v1 — text only).");
                }
                else
                {
                    // Whisper/STT convention: TTS endpoints are loopback servers that
                    // usually need no key; try with the TTS key when one is stored.
                    var ttsKey = DpapiKeyStore.RetrieveKey("tts");
                    var client = new ModelsApiClient(ttsEndpoint,
                        string.IsNullOrWhiteSpace(ttsKey) ? null : ttsKey, timeoutSeconds: 15);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    result = await client.TestConnectionAsync(cts.Token);
                }
            }
            catch (Exception ex)
            {
                result = ConnectionTestResult.Failure(Scrub(ex.Message), ConnectionStatus.Failed);
            }
            finally
            {
                _uiQueue.TryEnqueue(() => TestTtsConnectionButton.IsEnabled = true);
            }

            _uiQueue.TryEnqueue(() =>
            {
                UpdateTtsConnectionStatus(result.Status, result.Error);

                var settings = _configStore.Load().Settings;
                settings.Connections.LastTestResults.TtsStatus = result.Status;
                settings.Connections.LastTestResults.TtsError = result.Error;
                settings.Connections.LastTestResults.LastTestedAt = DateTimeOffset.UtcNow;
                _configStore.Save(settings);
            });
        }

        // RM-0.2.0 D2 + UT-C: a "Test" button beside the STT endpoint that
        // distinguishes explicit states and reaches GREEN only on a real
        // transcription-capable probe. When the bundled server is installed but
        // not running, the test auto-starts it and leaves it running (adopted
        // by the next Enable Voice).
        private async void OnTestSttEndpointClicked(object sender, RoutedEventArgs e)
        {
            TestSttEndpointButton.IsEnabled = false;
            SetSttEndpointDot(SttEndpointStatus, healthy: null, detail: "Testing…");

            // Resolve the endpoint to probe: the box value, else the canonical default.
            var endpointText = SttEndpointBox.Text.Trim();
            Uri target;
            try
            {
                target = new Uri(
                    string.IsNullOrWhiteSpace(endpointText) ? $"http://127.0.0.1:{VoiceDefaults.FallbackPort}" : endpointText,
                    UriKind.Absolute);
            }
            catch (UriFormatException)
            {
                _uiQueue.TryEnqueue(() =>
                {
                    SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: "endpoint is not a valid URL");
                    VoiceStatusLabel.Text = "stt: invalid endpoint";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    SetStatus($"STT endpoint test: '{Scrub(endpointText)}' is not a valid URL.");
                    TestSttEndpointButton.IsEnabled = true;
                });
                BootLog.Info($"[stt-test] invalid endpoint: {Scrub(endpointText)}");
                return;
            }

            // Step 1: probe /health (fast, 5s).
            (bool Healthy, string? Error) healthResult;
            try
            {
                healthResult = await WhisperServerManager.ProbeEndpointHealthAsync(target, TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                healthResult = (false, Scrub(ex.Message));
            }

            // Helper: transcription probe (posts a 1-second silence WAV to /v1/audio/transcriptions).
            // t_3aa15ceb fix 1: this is now a thin delegate to the SHARED
            // SttHealthCheck.ProbeTranscriptionAsync in CloudJump.Voice — the
            // exact logic "Enable Voice" runs — instead of a local copy.
            async Task<(bool Ok, string? Error)> ProbeTranscriptionAsync(Uri baseUrl, string modelFileName, CancellationToken ct)
                => await SttHealthCheck.ProbeTranscriptionAsync(baseUrl, modelFileName, "en", cancellationToken: ct);

            // Helper: auto-start bundled server + verify transcription, then detach.
            async Task<(bool Ok, string? Error)> AutoStartAndVerifyAsync(int port, string modelPath, string modelFileName, CancellationToken ct)
            {
                var config = new VoiceConfig
                {
                    ServerExecutablePath = WhisperServerPathResolver.Resolve(string.Empty, bundledPath: BundledWhisperServerPath()),
                    ServerArguments = WhisperServerManager.BuildServerArguments(modelPath, port),
                    Port = port,
                    ModelPath = modelPath,
                    StartupTimeoutSeconds = 180, // generous for auto-start
                };
                var mgr = new WhisperServerManager(config);
                try
                {
                    if (!await mgr.StartAsync(ct).ConfigureAwait(false))
                    {
                        return (false, mgr.LastStartFailure ?? "auto-start failed");
                    }
                    var tx = await ProbeTranscriptionAsync(config.BaseUrl, modelFileName, ct);
                    if (tx.Ok)
                    {
                        mgr.Detach(); // leave server running for the session
                    }
                    return tx;
                }
                finally
                {
                    // If Detach() wasn't called (tx failed), ensure the manager cleans up.
                    if (!mgr.IsReady)
                    {
                        await mgr.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            // Resolve model info for transcription probe.
            var settings = _configStore.Load().Settings;
            var modelKey = settings.Voice.Model == WhisperModel.Turbo ? "turbo" : "small";
            var modelInfo = WhisperModelCatalog.Get(modelKey);
            var modelPath = VoiceComposition.ExpectedModelPath(settings);
            var modelFileName = modelInfo.FileName; // e.g. "ggml-small.bin"

            // Step 2: if /health healthy, run transcription probe.
            if (healthResult.Healthy)
            {
                _uiQueue.TryEnqueue(() => SetSttEndpointDot(SttEndpointStatus, healthy: null, detail: "transcription probe…"));
                var tx = await ProbeTranscriptionAsync(target, modelFileName, CancellationToken.None);

                _uiQueue.TryEnqueue(() =>
                {
                    if (tx.Ok)
                    {
                        SetSttEndpointDot(SttEndpointStatus, healthy: true, detail: "transcription OK");
                        VoiceStatusLabel.Text = "stt: healthy";
                        VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                        SetStatus($"STT endpoint reachable at {target} — transcription probe OK.");
                        BootLog.Info($"[stt-test] {target} healthy — transcription OK");
                    }
                    else
                    {
                        SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: tx.Error);
                        VoiceStatusLabel.Text = "stt: unhealthy";
                        VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                        SetStatus($"STT endpoint reachable but transcription failed: {tx.Error}");
                        BootLog.Info($"[stt-test] {target} healthy but transcription failed: {tx.Error}");
                    }
                    TestSttEndpointButton.IsEnabled = true;
                });
                return;
            }

            // Step 3: /health not healthy. Distinguish states and auto-start if possible.
            var port = target.Port;
            var bundledExe = WhisperServerPathResolver.Resolve(string.Empty, bundledPath: BundledWhisperServerPath());

            if (!File.Exists(bundledExe))
            {
                _uiQueue.TryEnqueue(() =>
                {
                    SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: "no bundled server");
                    VoiceStatusLabel.Text = "stt: no server";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    SetStatus($"STT endpoint not reachable: no whisper server found. Click 'Download Voice Server', then test again.");
                    BootLog.Info($"[stt-test] {target} not healthy: no bundled server at {bundledExe}");
                    TestSttEndpointButton.IsEnabled = true;
                });
                return;
            }

            if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
            {
                _uiQueue.TryEnqueue(() =>
                {
                    SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: "model missing");
                    VoiceStatusLabel.Text = "stt: no model";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                    SetStatus($"STT endpoint not reachable: model ({modelInfo.DisplayName}) not downloaded. Click 'Download Voice Model', then test again.");
                    BootLog.Info($"[stt-test] {target} not healthy: model missing at {VoiceComposition.ExpectedModelPath(settings)}");
                    TestSttEndpointButton.IsEnabled = true;
                });
                return;
            }

            // Both bundled server and model present → auto-start and verify.
            _uiQueue.TryEnqueue(() =>
            {
                SetSttEndpointDot(SttEndpointStatus, healthy: null, detail: "starting server…");
                VoiceStatusLabel.Text = "stt: starting…";
                VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
            });

            var autoStart = await AutoStartAndVerifyAsync(port, modelPath, modelFileName, CancellationToken.None);

            _uiQueue.TryEnqueue(() =>
            {
                if (autoStart.Ok)
                {
                    SetSttEndpointDot(SttEndpointStatus, healthy: true, detail: "auto-started + transcription OK");
                    VoiceStatusLabel.Text = "stt: healthy";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                    SetStatus($"STT endpoint not running — auto-started bundled server and verified transcription at {target}.");
                    BootLog.Info($"[stt-test] {target} auto-started and transcription OK");
                }
                else
                {
                    SetSttEndpointDot(SttEndpointStatus, healthy: false, detail: autoStart.Error);
                    VoiceStatusLabel.Text = "stt: failed";
                    VoiceStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    SetStatus($"STT endpoint not reachable at {target}: {autoStart.Error}. Check BootLog for details.");
                    BootLog.Info($"[stt-test] {target} auto-start failed: {autoStart.Error}");
                }
                TestSttEndpointButton.IsEnabled = true;
            });
        }

        // t_3aa15ceb: the private silence-WAV builder was removed here; the
        // single implementation now lives in the shared
        // CloudJump.Voice SttHealthCheck.BuildSilenceWav16kHz16bitMono (used by
        // both the Test button and Enable Voice).

        /// <summary>
        /// Sets the STT-endpoint status dot (RM-0.2.0 D2): green when reachable,
        /// red when not (with the reason in the tooltip), orange while testing.
        /// </summary>
        private static void SetSttEndpointDot(Microsoft.UI.Xaml.Controls.TextBlock dot, bool? healthy, string? detail)
        {
            var (color, label) = healthy switch
            {
                true => (Microsoft.UI.Colors.Green, "STT endpoint reachable."),
                false => (Microsoft.UI.Colors.Red,
                    string.IsNullOrWhiteSpace(detail) ? "STT endpoint unreachable." : $"STT endpoint unreachable: {detail}"),
                _ => (Microsoft.UI.Colors.Orange, detail ?? "Testing…"),
            };
            dot.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
            ToolTipService.SetToolTip(dot, label);
        }

        private void UpdateLlmConnectionStatus(ConnectionStatus status, string? error)
            => UpdateConnectionStatusDot(LlmConnectionStatus, status, error);

        // FB-11 UI wiring: dedicated status dot for the model-fetch path
        // (LlmModelFetchStatus in MainWindow.xaml) — green on Success, red with
        // the reason in the tooltip on every failure state.
        private void UpdateModelFetchDot(ModelsFetchStatus status, string label)
        {
            var color = ModelFetchStatusUi.IsSuccess(status)
                ? Microsoft.UI.Colors.Green
                : Microsoft.UI.Colors.Red;
            LlmModelFetchStatus.Foreground = new SolidColorBrush(color);
            ToolTipService.SetToolTip(LlmModelFetchStatus, label);
        }

        private void UpdateTtsConnectionStatus(ConnectionStatus status, string? error)
            => UpdateConnectionStatusDot(TtsConnectionStatus, status, error);

        private static void UpdateConnectionStatusDot(Microsoft.UI.Xaml.Controls.TextBlock dot,
            ConnectionStatus status, string? error)
        {
            // Red must show WHY (bad key / timeout / unreachable host) via tooltip.
            var (fgColor, label) = status switch
            {
                ConnectionStatus.Connected => (Microsoft.UI.Colors.Green, "Connected"),
                ConnectionStatus.Testing => (Microsoft.UI.Colors.Orange, "Testing…"),
                ConnectionStatus.Failed => (Microsoft.UI.Colors.Red,
                    string.IsNullOrWhiteSpace(error) ? "Failed" : $"Failed: {error}"),
                ConnectionStatus.NotConfigured => (Microsoft.UI.Colors.Gray,
                    string.IsNullOrWhiteSpace(error) ? "Not configured (optional)" : error),
                _ => (Microsoft.UI.Colors.Gray, "Not tested"),
            };
            dot.Foreground = new SolidColorBrush(fgColor);
            ToolTipService.SetToolTip(dot, label);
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

            // RM-0.2.0 D4: entry diagnostic so a "second command hangs" repro is
            // diagnosable from the log (which run, what mode, what we are about to do).
            BootLog.Info($"[session] run started: mode={(_composition?.Safety.Mode ?? _defaultMode)}, task='{taskText}'");

            // Build PlannerConfig from UI + settings
            var config = BuildPlannerConfig(taskText);

            // Create provider — always openai-compatible (V1.1: fake/free-text removed).
            // Resolve the API key: DPAPI-stored key first, environment variable as
            // fallback (documented policy: entered key wins over env var).
            var apiKey = DpapiKeyStore.RetrieveKey("llm");
            if (string.IsNullOrWhiteSpace(apiKey))
                apiKey = Environment.GetEnvironmentVariable(_apiKeyEnv);

            // OpenAiCompatibleClient reads the key ONLY from an environment variable,
            // so inject the resolved key into the process environment for the duration
            // of the run (previous value restored in the run task's finally block).
            // The key itself is never logged (Scrub covers it).
            var previousEnvValue = Environment.GetEnvironmentVariable(_apiKeyEnv);
            var envWasSet = previousEnvValue != null;
            if (!string.IsNullOrWhiteSpace(apiKey))
                Environment.SetEnvironmentVariable(_apiKeyEnv, apiKey);

            var provider = new OpenAiPlannerClientAdapter(
                new OpenAiCompatibleClient(new OpenAiCompatibleClientOptions
                {
                    BaseUrl = _endpoint,
                    ApiKeyEnvironmentVariable = _apiKeyEnv,
                    DefaultTimeoutSeconds = 120
                }));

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
                finally
                {
                    // Restore the pre-run process environment (API key injected above).
                    Environment.SetEnvironmentVariable(_apiKeyEnv, envWasSet ? previousEnvValue : null);
                }
            }, ct);

            // Start live tail of replay log
            StartReplayTail(replayFile, ct);
        }

        private PlannerConfig BuildPlannerConfig(string taskText)
        {
            // Provider string is always "openai-compatible:baseUrl" (V1.1: no free-text provider)
            var providerString = $"openai-compatible:{_endpoint}";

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
            StopReplayTail(); // RM-0.2.0 D4: close this run's tail loop + reader

            // Build status display, including the scrubbed error message when the
            // session failed (FB-3: a failed/timeout LLM response must never leave
            // "thinking" visible without an explanation and the Run button enabled
            // for retry). FB-18 F3: the status line NAMES the active mode and gives
            // the next action — a no-op turn in DryRun is never a bare "Completed",
            // and a failure never appears without mode + endpoint context.
            var mode = CurrentLiveMode();
            var executing = mode == SessionMode.Background
                || (mode == SessionMode.Drive && _safetyConfig.DriveOptIn);
            // FB-3 invariant: result.Error may contain stored LLM/TTS API keys —
            // scrub ONCE here and only ever pass scrubbed text to the status line,
            // including the FB-18 F3 honest notes below.
            var scrubbedError = result.Error is { } rawError ? Scrub(rawError) : null;
            var (statusText, extraInfo, honestNote) = result.Status switch
            {
                SessionStatus.Completed => (
                    "Completed", (string?)null,
                    executing ? null : SessionModeDescriptions.NoOpNote(mode)),
                SessionStatus.Failed => (
                    "Failed",
                    !string.IsNullOrWhiteSpace(scrubbedError) ? $" — {scrubbedError}" : null,
                    SessionModeDescriptions.FailureNote(mode, scrubbedError, _endpoint)),
                SessionStatus.MaxTurnsExceeded => (
                    "MaxTurnsExceeded", (string?)null,
                    SessionModeDescriptions.MaxTurnsNote(mode, scrubbedError)),
                SessionStatus.Cancelled => ("Cancelled", (string?)null, (string?)null),
                _ => (result.Status.ToString(), (string?)null, (string?)null)
            };

            PhaseLabel.Text = statusText;
            StatusLine.Text = $"Status: {statusText}{extraInfo} | Mode: {mode} | Turns: {result.TotalTurns} | Replay: {result.ReplayLogPath}"
                + (string.IsNullOrWhiteSpace(honestNote) ? string.Empty : $" — {honestNote}");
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
            StopReplayTail(); // RM-0.2.0 D4: close this run's tail loop + reader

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
            StopReplayTail(); // RM-0.2.0 D4: close this run's tail loop + reader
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
                StopReplayTail(); // RM-0.2.0 D4: close this run's tail loop + reader
                
                PhaseLabel.Text = "stopped";
                StatusLine.Text = $"Stopped by safety ({e.Reason}) — press Run to restart";
                FinishActiveTask("stopped");
                HideOverlay(); // P2-12: overlay hidden on kill switch
            });
        }


        // FB-9: Deterministic clean-exit sequence.
        // Cancel + join background loops, kill/await whisper child,
        // dispose composition/overlay/voice, then exit the process.
        // Delegates to ShutdownSequence (single authoritative implementation,
        // covered by headless unit tests). Idempotent: first call runs the
        // sequence, subsequent calls are no-ops. T6b/FB-8 tray rewiring can
        // invoke this same method without redoing the sequence.
        internal async Task ShutdownAsync()
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) == 1)
            {
                return; // Already running the shutdown sequence
            }

            var sequence = new ShutdownSequence(
                cts: _cts,
                runningTask: _runningTask,
                disposeVoice: async () =>
                {
                    if (_voice is null) return;
                    await _voice.DisposeAsync().AsTask().ConfigureAwait(false);
                    _voice = null;
                },
                stopFrameProvider: () => StopFrameProvider(),
                disposeCompositionAndOverlay: () =>
                {
                    _composition?.Dispose();
                    _composition = null;
                    _overlay?.Dispose(); // P2-12: tear down the overlay thread
                    _overlay = null;
                },
                disposeRealSessionFactory: () =>
                {
                    _realSessionFactory?.Dispose();
                    _realSessionFactory = null;
                },
                stopUpdateCheck: () =>
                {
                    StopPeriodicUpdateCheck();
                    _updateService?.Dispose();
                },
                exit: () => Application.Current?.Exit(),
                log: msg => BootLog.Info(msg),
                timeoutMs: ShutdownTimeoutMs);

            try
            {
                await sequence.ExecuteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                BootLog.Info($"[shutdown] shutdown sequence error: {Scrub(ex.Message)}");
                // Still try to exit even if the sequence failed
                Application.Current?.Exit();
            }
        }

        private void OnWindowClosed(object sender, WindowEventArgs e)
        {
            // FB-9: Fire-and-forget the clean shutdown sequence
            // The sequence itself calls Application.Current.Exit() to terminate
            _ = ShutdownAsync();
        }

        private async void OnTestConfirmation(object sender, RoutedEventArgs e)
        {
            // Apply the current AutoProceedCheck state to the shared SafetyConfig.
            _safetyConfig.CountdownAutoProceeds = AutoProceedCheck.IsChecked == true;

            var request = new ConfirmationRequest(
                ConfirmId: Guid.NewGuid().ToString("N"),
                Category: RiskCategory.Send,
                Prompt: "Send test email?",
                CountdownMs: 20_000);

            // RM-0.2.0 D3: actually await the gate's decision and report it. This is
            // a gate-BEHAVIOR test — nothing is sent; the outcome is only surfaced.
            // Bounded so a stuck pill can never hang the handler: the pill's own
            // 20 s countdown resolves first; this 30 s bound is just a safety net.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConfirmationResult result;
            try
            {
                result = await _gate.RequestAsync(request, cts.Token);
            }
            catch (Exception ex)
            {
                // Could not read the result (gate disposed, etc.) — still report it.
                SetStatus($"Confirmation test: could not read the result ({Scrub(ex.Message)}).");
                BootLog.Info($"[confirm] test gate: request failed: {Scrub(ex.Message)}");
                return;
            }

            var when = DateTime.Now.ToString("HH:mm:ss");
            var summary = result.Outcome switch
            {
                ConfirmationOutcome.Allowed when !result.TimedOut => $"approved at {when} (user clicked Yes)",
                ConfirmationOutcome.Allowed => $"approved at {when} (auto-proceed countdown)",
                ConfirmationOutcome.Denied when !result.TimedOut => $"denied at {when} (user clicked No)",
                _ => $"denied at {when} (countdown expired)",
            };

            // SetStatus enqueues to StatusLine; the pill presenter's own "confirm
            // resolved" log already fired first, so this final line wins and gives
            // the user the explicit outcome they were waiting for.
            SetStatus($"Confirmation test: {summary}. No email was sent — this only exercises the gate.");
            BootLog.Info($"[confirm] test gate: {summary} (ShouldProceed={result.ShouldProceed}, TimedOut={result.TimedOut})");
        }

        // === User#1 (t_d7ddaa4b): "Reset app data" (destructive) ===

        /// <summary>
        /// Settings → Onboarding &amp; data → "Reset app data…". After an
        /// explicit ContentDialog confirmation, deletes
        /// %APPDATA%\CloudJump and %LOCALAPPDATA%\CloudJump (settings, models,
        /// replay, runs) and restarts the app, so the next launch is a genuine
        /// first run (IsFirstRun sees no settings.json → onboarding shows).
        /// The uninstaller offers the same cleanup (D1, packaging/Product.wxs).
        /// </summary>
        private async void OnResetAppDataClicked(object sender, RoutedEventArgs e)
        {
            var root = Content.XamlRoot;
            if (root is null)
            {
                return;
            }

            var confirm = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                XamlRoot = root,
                Title = "Reset app data?",
                Content = "This deletes ALL CloudJump settings and data "
                    + "(%APPDATA%\\CloudJump and %LOCALAPPDATA%\\CloudJump — settings, "
                    + "models, replay, runs). The app will restart and the onboarding "
                    + "tour will show again. This cannot be undone.",
                PrimaryButtonText = "Delete & restart",
                CloseButtonText = "Cancel",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
            };
            var choice = await confirm.ShowAsync();
            if (choice != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                return;
            }

            var removed = UserDataReset.DeleteDataDirs();
            BootLog.Info($"[reset] app data reset requested; deleted: {(removed.Count == 0 ? "(nothing)" : string.Join(", ", removed))}");

            // Relaunch a fresh instance BEFORE exiting: SingleInstanceGuard's
            // mutex would make an immediately-started instance bail out, so
            // the relaunch is detached via cmd with a delay long enough for
            // this instance's shutdown to release it. Best effort: if the
            // relaunch fails, still exit (the user can start the app again).
            try
            {
                var exe = System.Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                {
                    var dir = System.IO.Path.GetDirectoryName(exe) ?? ".";
                    // Detached launcher: wait ~6 s, then start the app.
                    var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "cmd.exe",
                        $"/C ping -n 7 127.0.0.1 >nul & start \"\" \"{exe}\"")
                    {
                        UseShellExecute = true,
                        CreateNoWindow = true,
                        WorkingDirectory = dir,
                    });
                    _ = launcher;
                }
            }
            catch (Exception ex)
            {
                BootLog.Info($"[reset] relaunch failed: {Scrub(ex.Message)}");
            }

            StatusLine.Text = "App data reset — restarting…";
            await ShutdownAsync();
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
        // RM-0.2.0 D4: the tail loop's own lifetime token, separate from the run's
        // _cts. A finished/stopped session must stop this loop and close its reader
        // (otherwise a dangling 500 ms poll + open file handle from run #1 keeps
        // referencing the shared _tailReader field and entangles run #2).
        private CancellationTokenSource? _tailCts;

        private void StartReplayTail(string replayFile, CancellationToken ct)
        {
            // D4: never let a previous run's loop/reader entangle this one.
            StopReplayTail();

            ReplayTailReader reader;
            try
            {
                reader = new ReplayTailReader(replayFile);
            }
            catch (IOException)
            {
                BootLog.Info("[session] replay tail: file not yet created; live step tail disabled");
                return;
            }

            // A dedicated token (linked to the run's ct) so the loop can be stopped
            // on ANY session end without touching the run's own _cts (which the
            // shutdown sequence still needs). Capture locals so the loop never
            // dereferences the (possibly cleared) fields.
            var tailCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _tailCts = tailCts;
            _tailReader = reader;
            BootLog.Info($"[session] replay tail started: {replayFile}");

            _ = Task.Run(async () =>
            {
                while (!tailCts.IsCancellationRequested)
                {
                    try
                    {
                        var events = await reader.ReadNewLinesAsync(tailCts.Token);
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
                    catch (ObjectDisposedException) { break; } // reader disposed by StopReplayTail

                    await Task.Delay(500, tailCts.Token).ContinueWith(_ => { });
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// RM-0.2.0 D4: stops this session's tail poll and closes its reader.
        /// Safe to call repeatedly (finish/stop/fail/safety all call it) and from
        /// the start of the next run, so a completed or manually-closed session
        /// never leaves a background loop that would race the next run's reader.
        /// </summary>
        private void StopReplayTail()
        {
            if (_tailCts is not null)
            {
                try { _tailCts.Cancel(); }
                catch { /* already disposed */ }
                _tailCts.Dispose();
                _tailCts = null;
            }

            if (_tailReader is not null)
            {
                try { _tailReader.Dispose(); }
                catch { /* best effort */ }
                _tailReader = null;
            }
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
        // Extends the Brain scrubber with the DPAPI-stored keys so transcripts,
        // timelines, status text and logs never contain the entered API key.
        private static string Scrub(string input)
        {
            var llmKey = DpapiKeyStore.RetrieveKey("llm");
            var ttsKey = DpapiKeyStore.RetrieveKey("tts");
            var known = new[] { llmKey, ttsKey }
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Cast<string>();
            return CloudJump.App.Security.SecretScrubber.Scrub(input, known);
        }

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
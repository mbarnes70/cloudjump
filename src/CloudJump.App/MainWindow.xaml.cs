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
using CloudJump.App.Tray;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Logging;
using CloudJump.Core.Settings;
using CloudJump.InstantCmds;
using CloudJump.Safety;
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

        // === Dev hook: CJ_DEV_FAKE_SCRIPT env var ===
        private List<FakeProviderResponse>? _scriptedResponses;

        public MainWindow()
        {
            this.InitializeComponent();

            // Load settings from Core ConfigStore (production default: %APPDATA%\CloudJump\settings.json)
            _configStore = ConfigStore.CreateProductionDefault();
            var loadResult = _configStore.Load();
            ApplyLoadedSettings(loadResult.Settings);

            // Load provider type from app-owned sidecar (not in Core ConfigStore)
            _sidecar = ProviderSidecar.Load();
            if (!string.IsNullOrWhiteSpace(_sidecar.ProviderType))
                _providerType = _sidecar.ProviderType;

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

            // Phase 2 wiring: compose the real SafetyService (gate + kill switch +
            // takeover + gated InputService + policy-gated CaptureService). The pill
            // presenter binds to SafetyService.Confirmations, so pills raised by the
            // real safety flow render through the same presenter. The shared
            // _safetyConfig instance keeps the AutoProceedCheck toggle live.
            _composition = SafetyComposition.Create(_safetyConfig, _defaultMode, _capturePolicy);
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
        }

        public ObservableCollection<StepRow> Steps => _steps;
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

                // Voice/STT placeholders (CloudJump.Voice is built in parallel; nothing referenced).
                var settings = _configStore.Load().Settings;
                SttLanguageBox.Text = settings.Voice.SttLanguage;
                SttEndpointBox.Text = settings.Voice.SttEndpoint;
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
            try
            {
                var settings = _configStore.Load().Settings;
                settings.Voice.SttLanguage = SttLanguageBox.Text.Trim();
                settings.Voice.SttEndpoint = SttEndpointBox.Text.Trim();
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

        // === P2-10: safety toggles -> live shared SafetyConfig ===

        private void OnSafetyToggleChanged(object sender, RoutedEventArgs e)
        {
            // All knobs can only make the gate more cautious; mirrors SafetyConfig defaults.
            _safetyConfig.ConfirmBeforeSend = ConfirmSendCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforeDelete = ConfirmDeleteCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforePay = ConfirmPayCheck.IsChecked == true;
            _safetyConfig.ConfirmBeforeCredentials = ConfirmCredsCheck.IsChecked == true;
            _safetyConfig.TakeoverEnabled = TakeoverEnabledCheck.IsChecked == true;
            _safetyConfig.KillSwitchEnabled = KillSwitchEnabledCheck.IsChecked == true;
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

        private void OnSettingsLostFocus(object sender, RoutedEventArgs e)
        {
            // Persist endpoint, model, provider type to Core ConfigStore + sidecar
            _endpoint = EndpointBox.Text.Trim();
            _model = ModelBox.Text.Trim();
            _providerType = ProviderBox.Text.Trim().ToLowerInvariant();

            var settings = _configStore.Load().Settings;
            settings.Provider.BaseUrl = _endpoint;
            settings.Provider.Model = _model;
            settings.Provider.ReasoningEffort = _reasoningEffort;
            _configStore.Save(settings);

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

            var session = new PlannerSession(
                config,
                provider,
                new EmptyElementProvider(),
                new EmptyFrameProvider(),
                new InstantCommandMatcherAdapter(new InstantCommandMatcher()),
                new RecordingDryRunExecutor(),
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

            // Log actions from result for completeness (some may not have been tailed yet)
            foreach (var action in result.Actions)
            {
                AddStep(action);
            }
        }

        private void OnSessionStopped()
        {
            _running = false;
            RunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            _timer?.Stop();
            _timer = null;

            PhaseLabel.Text = "stopped";
            StatusLine.Text = "Status: Stopped by user";
            CopyButton.IsEnabled = false;
            FinishActiveTask("stopped");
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
            FinishActiveTask("failed");
        }

        private void OnStopClicked(object sender, RoutedEventArgs e)
        {
            if (!_running) return;
            _cts?.Cancel();
            // Also cancel any pending confirmations so nothing is left in flight.
            _pillPresenter.CancelAllPending();
        }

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
                PhaseLabel.Text = "stopped";
                StatusLine.Text = $"Stopped by safety ({e.Reason}) — press Run to restart";
                FinishActiveTask("stopped");
            });
        }

        private void OnWindowClosed(object sender, WindowEventArgs e)
        {
            // Stop kill-switch hooks and release anything held before the process exits.
            _composition?.Dispose();
            _composition = null;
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

            private static string Path => System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "provider_sidecar.json");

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
using System;
using System.Threading.Tasks;
using CloudJump.Core.Settings;
using CloudJump.Voice;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudJump.App.Onboarding;

/// <summary>
/// P2-11 first-run onboarding (§6.10): a five-step ContentDialog built in
/// code (welcome → provider pick → voice model → session modes → capture-exclusion
/// primer + sample task). Pure UI: the caller owns persistence; this dialog
/// only reports what the user picked via its properties and the Finished event.
/// FB-18 F1: the modes step states plainly that the default is DryRun
/// (plan-only, executes nothing) and what each mode does.
/// FB-16b-B: the voice-model step lets the user pick which whisper.cpp model
/// to install (small is the default) and, when the voice server is absent,
/// surfaces the existing "Download Voice Server" path.
/// </summary>
public sealed class OnboardingDialog
{
    private const string SampleTask = "Open Notepad and type Hello";

    private readonly ContentDialog _dialog = new()
    {
        Title = "Welcome to CloudJump",
        // Navigation lives inside the content; keep dialog chrome buttons empty.
        PrimaryButtonText = "",
        SecondaryButtonText = "",
        CloseButtonText = "",
    };

    private readonly TextBlock _stepTitle = new() { FontWeight = FontWeights.SemiBold, FontSize = 16, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightBlue) };
    private readonly StackPanel _content = new() { Spacing = 12 };
    private readonly Button _back = new() { Content = "Back" };
    private readonly Button _next = new() { Content = "Next", MinWidth = 90 };
    private readonly Button _cancel = new() { Content = "Skip for now" };

    private readonly TextBox _endpointBox = new() { Header = "Planner endpoint (OpenAI-compatible base URL)" };
    private readonly TextBox _modelBox = new() { Header = "Planner model" };
    private readonly TextBox _providerBox = new() { Header = "Provider type (\"fake\" for a scripted demo, \"openai-compatible\" for a real server)" };

    private readonly ComboBox _voiceModelCombo = new() { Header = "Voice model (whisper.cpp)" };
    private readonly TextBlock _voiceServerHint = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };

    private readonly StackPanel[] _panels;
    private int _index;

    /// <summary>Persisted by the caller through the normal settings path.</summary>
    public string EndpointText => _endpointBox.Text.Trim();
    public string ModelText => _modelBox.Text.Trim();
    public string ProviderText => _providerBox.Text.Trim().ToLowerInvariant();

    /// <summary>Selected voice model key ("small", "turbo").</summary>
    public string VoiceModelId
    {
        get
        {
            var item = _voiceModelCombo.SelectedItem as ComboBoxItem;
            return item?.Tag as string ?? WhisperModelCatalog.Small.Key;
        }
    }

    /// <summary>Raised when the user finishes the flow (Finish on the last step).</summary>
    public event Action? Finished;

    /// <param name="endpoint">Planner endpoint.</param>
    /// <param name="model">Planner model.</param>
    /// <param name="provider">Provider type.</param>
    /// <param name="currentVoiceModelId">Currently persisted voice model id (default "small").</param>
    /// <param name="voiceServerPresent">True if the whisper-server executable is already on disk.</param>
    public OnboardingDialog(string endpoint, string model, string provider,
                           string currentVoiceModelId = "small",
                           bool voiceServerPresent = false)
    {
        _endpointBox.Text = endpoint;
        _modelBox.Text = model;
        _providerBox.Text = provider;

        // Step 0 — welcome: what CloudJump does, privacy first. FB-18 F1: state
        // plainly that the default is Rehearse (DryRun) and that a typed command
        // will NOT run. FB-14: plain-language labels from SessionModeDescriptions.
        var welcome = new StackPanel { Spacing = 8 };
        welcome.Children.Add(MakeText("CloudJump is a screen assistant: it watches your screen and helps you drive your apps from a task you type or say."));
        welcome.Children.Add(MakeText("Privacy: everything runs locally by default — capture, planning and history stay on your machine. Nothing is sent to the cloud unless you point the planner at a server you choose."));
        welcome.Children.Add(MakeText($"Important: the default mode is {SessionModeDescriptions.Label(SessionMode.DryRun)}, which is plan-only — it plans and narrates every step but executes NOTHING on your machine. A typed command such as \"open notepad\" will be recorded, not run. The next step shows the four modes and how to switch to one that actually acts."));

        // Step 1 — minimal setup: pick a provider.
        var setup = new StackPanel { Spacing = 8 };
        setup.Children.Add(MakeText("Pick a planner provider. You can change this any time in Settings."));
        setup.Children.Add(_endpointBox);
        setup.Children.Add(_modelBox);
        setup.Children.Add(_providerBox);

        // Step 2 — voice model selection (FB-16b-B).
        // The user picks which whisper.cpp model to install; "small" is the
        // default. If the voice server is absent, surface the existing
        // "Download Voice Server" path rather than assuming bundling.
        var voice = new StackPanel { Spacing = 8 };
        voice.Children.Add(MakeText("Voice input uses a local whisper.cpp model. Pick which model to install — you can change this later in Settings → Voice."));

        var smallItem = new ComboBoxItem
        {
            Content = $"{WhisperModelCatalog.Small.DisplayName} (~{FormatSize(WhisperModelCatalog.Small.SizeBytes)})",
            Tag = WhisperModelCatalog.Small.Key,
        };
        var turboItem = new ComboBoxItem
        {
            Content = $"{WhisperModelCatalog.Turbo.DisplayName} (~{FormatSize(WhisperModelCatalog.Turbo.SizeBytes)})",
            Tag = WhisperModelCatalog.Turbo.Key,
        };
        _voiceModelCombo.Items.Add(smallItem);
        _voiceModelCombo.Items.Add(turboItem);
        // Pre-select the persisted model (default "small").
        _voiceModelCombo.SelectedIndex = currentVoiceModelId == WhisperModelCatalog.Turbo.Key ? 1 : 0;
        voice.Children.Add(_voiceModelCombo);

        if (voiceServerPresent)
        {
            _voiceServerHint.Text = "Voice server is installed. The selected model will be downloaded and verified on first use.";
            _voiceServerHint.Opacity = 0.75;
        }
        else
        {
            // RM-0.2.0 follow-up (t_fc7d265f): keep the absence message honest
            // and name every location the presence check consulted, so the
            // user can verify (or drop a binary into) one of them.
            _voiceServerHint.Text = "Voice server is not installed yet — checked your configured path (if any), %LOCALAPPDATA%\\CloudJump\\whisper\\whisper-server.exe, and the whisper\\ folder in this app's install directory. You can download it later from Settings → Voice → \"Download Voice Server\". The model download happens in the background with progress and SHA-256 verification.";
            _voiceServerHint.Opacity = 0.75;
        }
        voice.Children.Add(_voiceServerHint);
        voice.Children.Add(MakeText("Voice is optional — you can skip it and enable it later."));

        // Step 3 — session modes: what each does (FB-18 F1) + how to switch (F2).
        // FB-14 §4.1: each row carries the approved label + subtitle + best-for
        // line verbatim (SessionModeDescriptions is the single source), Rehearse
        // is the pre-selected default, plus the §3 default-mode recommendation.
        var modes = new StackPanel { Spacing = 8 };
        modes.Children.Add(MakeText($"CloudJump works in one of four session modes. The default, {SessionModeDescriptions.Label(SessionMode.DryRun)}, plans and records steps but executes nothing on your machine — it is the safe starting point. Change the mode any time in Settings → Session Mode."));
        modes.Children.Add(MakeText(SessionModeDescriptions.ModeRow(SessionMode.DryRun)));
        modes.Children.Add(MakeText(SessionModeDescriptions.ModeRow(SessionMode.Guide)));
        modes.Children.Add(MakeText(SessionModeDescriptions.ModeRow(SessionMode.Background)));
        modes.Children.Add(MakeText(SessionModeDescriptions.ModeRow(SessionMode.Drive)));
        modes.Children.Add(MakeText(SessionModeDescriptions.DefaultModeRecommendation()));
        modes.Children.Add(MakeText(SessionModeDescriptions.SwitchHint(SessionMode.DryRun)));

        // Step 4 — capture-exclusion primer + first sample task.
        var last = new StackPanel { Spacing = 8 };
        last.Children.Add(MakeText("Capture exclusions: any process you list (e.g. a password manager) is never captured or sent to the planner. Terminals are always excluded. Manage the list in Settings → Capture Exclusions."));
        last.Children.Add(MakeText($"Ready for a first {SessionModeDescriptions.Label(SessionMode.DryRun)} run: on Finish we fill the console with a sample task — \"{SampleTask}\". Press Run and watch each step narrated, with nothing sent to your apps. Remember it only records — to actually run it, open Settings → Session Mode and switch to {SessionModeDescriptions.Label(SessionMode.Background)}."));

        _panels = [welcome, setup, voice, modes, last];

        _back.Click += (_, _) => ShowStep(_index - 1);
        _next.Click += (_, _) =>
        {
            if (_index < _panels.Length - 1) ShowStep(_index + 1);
            else { Finished?.Invoke(); _dialog.Hide(); }
        };
        _cancel.Click += (_, _) => _dialog.Hide();

        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        nav.Children.Add(_back);
        nav.Children.Add(_next);
        nav.Children.Add(_cancel);

        _content.Children.Add(_stepTitle);
        // Add ALL step panels up front and toggle Visibility in ShowStep.
        // (WinAppSDK 2.7.x: swapping collection members via the UIElementCollection
        // indexer throws COMException 0x800F1000 "No installed components were
        // detected" through the CsWinRT IList interop path — Add/Remove work, the
        // indexer set does not. Root cause of the silent first-run failure, fixed 2026-12-21.)
        foreach (var panel in _panels)
            _content.Children.Add(panel);
        _content.Children.Add(nav);

        _dialog.Content = new ScrollViewer { Content = _content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        ShowStep(0);
    }

    public Task ShowAsync(XamlRoot root)
    {
        _dialog.XamlRoot = root;
        return _dialog.ShowAsync().AsTask();
    }

    private void ShowStep(int index)
    {
        _index = Math.Clamp(index, 0, _panels.Length - 1);
        _stepTitle.Text = _index switch
        {
            0 => OnboardingStepNames.GetTitle(OnboardingStep.Welcome),
            1 => OnboardingStepNames.GetTitle(OnboardingStep.Provider),
            2 => OnboardingStepNames.GetTitle(OnboardingStep.VoiceModel),
            3 => OnboardingStepNames.GetTitle(OnboardingStep.Modes),
            _ => OnboardingStepNames.GetTitle(OnboardingStep.DryRunPrimer),
        };
        for (var i = 0; i < _panels.Length; i++)
            _panels[i].Visibility = i == _index ? Visibility.Visible : Visibility.Collapsed;
        _back.IsEnabled = _index > 0;
        _next.Content = _index == _panels.Length - 1 ? "Finish" : "Next";
    }

    private static TextBlock MakeText(string text)
        => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };

    /// <summary>Formats a byte count as a human-readable size ("~488 MB", "~1.6 GB").</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes >= 1_000_000_000)
            return "~" + (bytes / 1_000_000_000.0).ToString("0.#") + " GB";
        return "~" + (bytes / 1_000_000).ToString("0") + " MB";
    }
}

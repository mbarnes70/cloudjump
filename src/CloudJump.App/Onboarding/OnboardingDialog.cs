using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudJump.App.Onboarding;

/// <summary>
/// P2-11 first-run onboarding (§6.10): a three-step ContentDialog built in
/// code (welcome → provider pick → capture-exclusion primer + sample task).
/// Pure UI: the caller owns persistence; this dialog only reports what the
/// user picked via its properties and the Finished event.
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

    private readonly StackPanel[] _panels;
    private int _index;

    /// <summary>Persisted by the caller through the normal settings path.</summary>
    public string EndpointText => _endpointBox.Text.Trim();
    public string ModelText => _modelBox.Text.Trim();
    public string ProviderText => _providerBox.Text.Trim().ToLowerInvariant();

    /// <summary>Raised when the user finishes the flow (Finish on the last step).</summary>
    public event Action? Finished;

    public OnboardingDialog(string endpoint, string model, string provider)
    {
        _endpointBox.Text = endpoint;
        _modelBox.Text = model;
        _providerBox.Text = provider;

        // Step 0 — welcome: what CloudJump does, privacy first.
        var welcome = new StackPanel { Spacing = 8 };
        welcome.Children.Add(MakeText("CloudJump is a screen assistant: it watches your screen and helps you drive your apps from a task you type or say."));
        welcome.Children.Add(MakeText("Privacy: everything runs locally by default — capture, planning and history stay on your machine. Nothing is sent to the cloud unless you point the planner at a server you choose."));
        welcome.Children.Add(MakeText("Sessions start in DryRun: the agent plans and narrates every step but sends no input until you opt in."));

        // Step 1 — minimal setup: pick a provider.
        var setup = new StackPanel { Spacing = 8 };
        setup.Children.Add(MakeText("Pick a planner provider. You can change this any time in Settings."));
        setup.Children.Add(_endpointBox);
        setup.Children.Add(_modelBox);
        setup.Children.Add(_providerBox);

        // Step 2 — capture-exclusion primer + first sample task.
        var last = new StackPanel { Spacing = 8 };
        last.Children.Add(MakeText("Capture exclusions: any process you list (e.g. a password manager) is never captured or sent to the planner. Terminals are always excluded. Manage the list in Settings → Capture Exclusions."));
        last.Children.Add(MakeText("Ready for a first dry-run: on Finish we fill the console with a sample task — \"" + SampleTask + "\". Press Run and watch each step narrated, with nothing sent to your apps."));

        _panels = [welcome, setup, last];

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
        _stepTitle.Text = (_index switch
        {
            0 => "What CloudJump does",
            1 => "Pick a planner",
            _ => "Privacy & your first dry-run",
        });
        for (var i = 0; i < _panels.Length; i++)
            _panels[i].Visibility = i == _index ? Visibility.Visible : Visibility.Collapsed;
        _back.IsEnabled = _index > 0;
        _next.Content = _index == _panels.Length - 1 ? "Finish" : "Next";
    }

    private static TextBlock MakeText(string text)
        => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 };
}

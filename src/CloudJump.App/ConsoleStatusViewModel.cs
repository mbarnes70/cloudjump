using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CloudJump.App;

/// <summary>View-model for the status line + settings row bindings.</summary>
public sealed class ConsoleStatusViewModel : INotifyPropertyChanged
{
    private string _statusLineText = "idle — no session yet";
    private bool _canCopyReplayPath;
    private string _settingsEndpoint = "http://192.168.5.70:8096/v1";
    private string _settingsModel = "qwen4-35b";
    // TTS is optional in v1 (text-only product): unset by default, shown as
    // "not configured" (neutral) rather than failing red on Test.
    private string _settingsTtsEndpoint = "";

    /// <summary>Bottom status line: session status, scrubbed error, replay path, elapsed.</summary>
    public string StatusLineText
    {
        get => _statusLineText;
        set { _statusLineText = value; OnPropertyChanged(); }
    }

    /// <summary>Enables the "Copy replay path" button once a session produced a log.</summary>
    public bool CanCopyReplayPath
    {
        get => _canCopyReplayPath;
        set { _canCopyReplayPath = value; OnPropertyChanged(); }
    }

    // --- settings row (two-way bound to the window's text boxes) -----------
    public string SettingsEndpoint
    {
        get => _settingsEndpoint;
        set { _settingsEndpoint = value; OnPropertyChanged(); }
    }

    public string SettingsModel
    {
        get => _settingsModel;
        set { _settingsModel = value; OnPropertyChanged(); }
    }

    public string SettingsTtsEndpoint
    {
        get => _settingsTtsEndpoint;
        set { _settingsTtsEndpoint = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

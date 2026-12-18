using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CloudJump.App;

/// <summary>View-model for the status line + settings row bindings.</summary>
public sealed class ConsoleStatusViewModel : INotifyPropertyChanged
{
    private string _statusLineText = "idle — no session yet";
    private bool _canCopyReplayPath;
    private string _settingsEndpoint = "";
    private string _settingsModel = "";
    private string _settingsProvider = "";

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

    public string SettingsProvider
    {
        get => _settingsProvider;
        set { _settingsProvider = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

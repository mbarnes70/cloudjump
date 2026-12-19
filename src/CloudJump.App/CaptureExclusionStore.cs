using System.Text.Json;

namespace CloudJump.App;

/// <summary>
/// Persists the user's capture exclusion list (process names to exclude from screen capture).
/// Stored in a sidecar JSON file next to the provider sidecar (%LOCALAPPDATA%\CloudJump\capture_exclusions.json).
/// </summary>
public sealed class CaptureExclusionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public IReadOnlyList<string> Exclusions { get; private set; } = [];

    private string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudJump", "capture_exclusions.json");

    public static CaptureExclusionStore Load()
    {
        var store = new CaptureExclusionStore();
        try
        {
            if (File.Exists(store.Path))
            {
                var json = File.ReadAllText(store.Path);
                var list = JsonSerializer.Deserialize<List<string>>(json, JsonOptions);
                if (list is not null)
                {
                    store.Exclusions = list.AsReadOnly();
                }
            }
        }
        catch { }
        return store;
    }

    public void Add(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        var trimmed = processName.Trim();
        var list = Exclusions.ToList();
        if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(trimmed);
            Exclusions = list.AsReadOnly();
            Save();
        }
    }

    public void Remove(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        var list = Exclusions.ToList();
        if (list.RemoveAll(s => s.Equals(processName, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Exclusions = list.AsReadOnly();
            Save();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var json = JsonSerializer.Serialize(Exclusions, JsonOptions);
            File.WriteAllText(Path, json);
        }
        catch { }
    }
}

/// <summary>
/// A mutable capture policy that wraps the user's exclusion list and the hard-refusal floor.
/// Exposes <see cref="UpdateExclusions"/> so the UI can make changes live without restarting.
/// Implements <see cref="CloudJump.Capture.ICapturePolicy"/> so it can be passed to CaptureService.
/// </summary>
public sealed class MutableExcludeListCapturePolicy : CloudJump.Capture.ICapturePolicy
{
    private readonly HashSet<string> _excludeList = [];
    private readonly object _gate = new();

    public IReadOnlyList<string> CurrentExclusions
    {
        get
        {
            lock (_gate)
            {
                return _excludeList.ToList().AsReadOnly();
            }
        }
    }

    public void UpdateExclusions(IEnumerable<string> exclusions)
    {
        lock (_gate)
        {
            _excludeList.Clear();
            foreach (var e in exclusions)
            {
                if (!string.IsNullOrWhiteSpace(e))
                    _excludeList.Add(e.Trim());
            }
        }
    }

    public bool ShouldCapture(string processName)
    {
        // Hard refusal applies even when not on the user's exclude list.
        if (CloudJump.Capture.HardRefusals.IsRefused(processName))
        {
            return false;
        }

        lock (_gate)
        {
            return !_excludeList.Contains(processName, StringComparer.OrdinalIgnoreCase);
        }
    }
}
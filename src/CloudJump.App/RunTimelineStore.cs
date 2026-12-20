using CloudJump.Core.Timeline;

namespace CloudJump.App;

/// <summary>
/// Supply seam for the six-clock timing log (DESIGN.md §4.2 item 4, §6.4):
/// picks the most recent run file from %LOCALAPPDATA%\CloudJump\runs\ and
/// projects it into a <see cref="TimelineViewModel"/> via
/// <see cref="TimelineViewModel.FromFile"/> (whose reader — TimelineLog.ReadAll —
/// matches TimelineLog's JSONL write format exactly: snake_case fields,
/// string enums, null clocks omitted).
///
/// Lenient by contract (ReplayTailReader discipline): a missing directory,
/// an empty directory, or malformed lines yield an empty view-model.
/// <see cref="LoadLatest"/> never throws.
/// </summary>
internal static class RunTimelineStore
{
    /// <summary>Result of a load: the view-model plus the file it came from (null = none found).</summary>
    public sealed record LoadResult(TimelineViewModel ViewModel, string? SourceFile);

    /// <summary>%LOCALAPPDATA%\CloudJump\runs\ — created on first access.</summary>
    public static string RunsDirectory
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "runs");
            try { Directory.CreateDirectory(dir); }
            catch { /* tolerate: load degrades to empty state */ }
            return dir;
        }
    }

    /// <summary>
    /// Loads the most recently written run file (newest LastWriteTimeUtc wins;
    /// *.jsonl preferred, any file accepted as a fallback). Never throws.
    /// </summary>
    public static LoadResult LoadLatest()
    {
        try
        {
            var dir = RunsDirectory;
            if (!Directory.Exists(dir))
                return new LoadResult(TimelineViewModel.Empty, null);

            var jsonl = Directory.EnumerateFiles(dir, "*.jsonl").ToList();
            var files = jsonl.Count > 0 ? jsonl : Directory.EnumerateFiles(dir).ToList();
            var latest = files
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is null)
                return new LoadResult(TimelineViewModel.Empty, null);

            // FromFile is itself tolerant (missing file / IO errors -> Empty;
            // malformed lines skipped and counted in SkippedCount). The broad
            // catch below keeps any exotic failure from ever reaching the UI.
            var vm = TimelineViewModel.FromFile(latest.FullName);
            return new LoadResult(vm, latest.FullName);
        }
        catch
        {
            return new LoadResult(TimelineViewModel.Empty, null);
        }
    }
}

/// <summary>
/// Binding row for the six-clock timing ListView. Mirrors the preformatted
/// strings of <see cref="TimelineEntryViewModel"/> verbatim (no clock is
/// re-formatted in the UI). Exists because the WinUI 3 XAML source generator
/// emits reflection metadata (activator + getters/setters) for every public
/// property type graph of a XAML type, and Core's record uses required/init
/// members that cannot compile under it (Core is frozen for this task).
/// Same pattern as StepRow / TaskRow in MainWindow.xaml.cs.
/// </summary>
public sealed class RunTimelineRow
{
    public int StepIndex { get; set; }
    public string Status { get; set; } = "";
    public string Observation { get; set; } = "";
    public string Transport { get; set; } = "";
    public string Inference { get; set; } = "";
    public string Dispatch { get; set; } = "";
    public string AppResponse { get; set; } = "";
    public string Feedback { get; set; } = "";
    public string Bottleneck { get; set; } = "";

    /// <summary>Projects a display entry into a binding row, strings verbatim.</summary>
    public static RunTimelineRow From(TimelineEntryViewModel e) => new()
    {
        StepIndex = e.StepIndex,
        Status = e.Status.ToString(),
        Observation = e.Observation,
        Transport = e.Transport,
        Inference = e.Inference,
        Dispatch = e.Dispatch,
        AppResponse = e.AppResponse,
        Feedback = e.Feedback,
        Bottleneck = e.Bottleneck,
    };
}
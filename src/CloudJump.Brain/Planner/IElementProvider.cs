namespace CloudJump.Brain.Planner;

/// <summary>
/// Provides UI Automation element lists for the planner.
/// Phase 1 ships an EMPTY implementation — UIA is Phase 2; this interface establishes the seam.
/// </summary>
public interface IElementProvider
{
    /// <summary>
    /// Gets the current element list as a formatted string for the planner prompt.
    /// Each element is listed as "#N <role> \"<name>\"" per DESIGN.md §6.6.
    /// </summary>
    Task<string> GetElementListAsync(CancellationToken ct);

    /// <summary>
    /// Gets the count of available elements.
    /// </summary>
    Task<int> GetElementCountAsync(CancellationToken ct);
}

/// <summary>
/// Empty implementation of <see cref="IElementProvider"/> for Phase 1 (no UIA yet).
/// </summary>
public sealed class EmptyElementProvider : IElementProvider
{
    public Task<string> GetElementListAsync(CancellationToken ct) => Task.FromResult(string.Empty);
    public Task<int> GetElementCountAsync(CancellationToken ct) => Task.FromResult(0);
}
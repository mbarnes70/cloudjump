using CloudJump.InstantCmds;

namespace CloudJump.Brain.Planner;

public interface IInstantCommandMatcher
{
    bool TryMatch(string text, out InstantCommand? cmd);
    void Reset();
}

public sealed class InstantCommandMatcherAdapter : IInstantCommandMatcher
{
    private readonly InstantCommandMatcher _matcher;
    public InstantCommandMatcherAdapter(InstantCommandMatcher matcher) => _matcher = matcher ?? throw new ArgumentNullException(nameof(matcher));
    public bool TryMatch(string text, out InstantCommand? cmd) => _matcher.TryMatch(text, out cmd);
    public void Reset() => _matcher.Reset();
}
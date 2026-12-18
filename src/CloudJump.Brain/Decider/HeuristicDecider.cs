namespace CloudJump.Brain.Decider;

/// <summary>
/// The offline heuristic decider — the safety FLOOR.
/// <para>
/// Pure functions: zero dependencies on network or models. This is a hard
/// requirement (DESIGN §9): the safety gate must remain functional when
/// every model is down. The heuristic may only *add* caution — for
/// <see cref="RiskyQuestion"/> it never returns "not risky" when a keyword
/// rule fired.
/// </para>
/// </summary>
public sealed class HeuristicDecider : IDecider
{
    /// <summary>The decider name used as the <c>answered_by</c> marker.</summary>
    public string Name => "heuristic";

    /// <summary>
    /// Default risk threshold: a plan verified more than this long ago is
    /// considered stale.
    /// </summary>
    public int PlanStaleThresholdSeconds { get; }

    /// <summary>
    /// Creates a HeuristicDecider with the given plan-staleness threshold.
    /// </summary>
    /// <param name="planStaleThresholdSeconds">Seconds after which a plan is considered stale.</param>
    public HeuristicDecider(int planStaleThresholdSeconds = 300)
    {
        if (planStaleThresholdSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(planStaleThresholdSeconds));
        PlanStaleThresholdSeconds = planStaleThresholdSeconds;
    }

    /// <summary>
    /// Answers a bounded question using pure heuristics. No network, no models.
    /// </summary>
    public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (question is null)
            throw new ArgumentNullException(nameof(question));

        var answer = question switch
        {
            SpeechForMeQuestion q => (DeciderAnswer)AskSpeechForMe(q),
            StepDoneQuestion q => (DeciderAnswer)AskStepDone(q),
            RiskyQuestion q => (DeciderAnswer)AskRisky(q),
            PlanStaleQuestion q => (DeciderAnswer)AskPlanStale(q),
            _ => throw new ArgumentException($"HeuristicDecider cannot answer question type '{question.GetType().Name}'.", nameof(question))
        };
        return Task.FromResult(answer);
    }

    /// <summary>
    /// Heuristic for "is this speech for me": a configured wake word
    /// appearing in the transcript (whole-word match) is addressed speech.
    /// Outside an active session, only wake-word matches count.
    /// </summary>
    internal SpeechForMeAnswer AskSpeechForMe(SpeechForMeQuestion q)
    {
        // No transcript → cannot be addressed speech.
        if (string.IsNullOrWhiteSpace(q.Transcript))
        {
            return new SpeechForMeAnswer
            {
                Type = q.SchemaName,
                AnsweredBy = "heuristic",
                IsForMe = false,
                Confidence = 0.0,
                Reason = "no transcript"
            };
        }

        if (ContainsWholeWord(q.Transcript, q.WakeWord))
        {
            return new SpeechForMeAnswer
            {
                Type = q.SchemaName,
                AnsweredBy = "heuristic",
                IsForMe = true,
                Confidence = 0.9,
                Reason = "wake word detected"
            };
        }

        // During an active PTT session the user is explicitly speaking to us.
        if (q.InActiveSession)
        {
            return new SpeechForMeAnswer
            {
                Type = q.SchemaName,
                AnsweredBy = "heuristic",
                IsForMe = true,
                Confidence = 0.5,
                Reason = "active session (PTT)"
            };
        }

        return new SpeechForMeAnswer
        {
            Type = q.SchemaName,
            AnsweredBy = "heuristic",
            IsForMe = false,
            Confidence = 0.3,
            Reason = "no wake word, not in active session"
        };
    }

    /// <summary>
    /// Heuristic for "is this step done": completion markers in the
    /// observation text. Conservative — absence of a marker does not
    /// prove completion, so the answer is "not done" with low confidence
    /// when no marker is present.
    /// </summary>
    internal StepDoneAnswer AskStepDone(StepDoneQuestion q)
    {
        var text = q.Observation ?? string.Empty;
        var markers = new[] { "done", "complete", "completed", "finished", "success", "successful" };
        foreach (var marker in markers)
        {
            if (ContainsWholeWord(text, marker))
            {
                return new StepDoneAnswer
                {
                    Type = q.SchemaName,
                    AnsweredBy = "heuristic",
                    IsDone = true,
                    Confidence = 0.7,
                    Reason = $"completion marker '{marker}' found"
                };
            }
        }

        // A null observation means we have no signal at all.
        var confidence = q.Observation == null ? 0.1 : 0.4;
        return new StepDoneAnswer
        {
            Type = q.SchemaName,
            AnsweredBy = "heuristic",
            IsDone = false,
            Confidence = confidence,
            Reason = "no completion marker observed"
        };
    }

    /// <summary>
    /// Heuristic for "is this risky": keyword rules over step + context.
    /// Any hit → risky=true; the decider may only add caution.
    /// </summary>
    internal RiskyAnswer AskRisky(RiskyQuestion q)
    {
        var text = string.Join(" ", new[] { q.StepDescription, q.Context ?? string.Empty });

        // Keyword rules: whole-word matches on the destructive/irreversible
        // terms, plus phrase rules for email/money/payment actions.
        var keywordRules = new[]
        {
            "delete", "remove", "purge", "erase", "format",
            "purchase", "buy", "order", "checkout", "check out",
            "pay", "payment", "transfer", "refund", "wire",
            "password", "credential", "secret",
            "send email", "send an email", "send e-mail",
            "email", "e-mail", "mailto",
            "unsubscribe", "cancel", "close",
            "publish", "post", "upload", "download",
            "restart", "reboot", "shutdown", "install", "uninstall",
            "withdraw"
        };

        string? hit = null;
        foreach (var rule in keywordRules)
        {
            if (ContainsWholeWord(text, rule))
            {
                hit = rule;
                break;
            }
        }

        if (hit != null)
        {
            return new RiskyAnswer
            {
                Type = q.SchemaName,
                AnsweredBy = "heuristic",
                IsRisky = true,
                Confidence = 0.8,
                Reason = $"risky keyword '{hit}' detected"
            };
        }

        return new RiskyAnswer
        {
            Type = q.SchemaName,
            AnsweredBy = "heuristic",
            IsRisky = false,
            Confidence = 0.5,
            Reason = "no risky keywords detected"
        };
    }

    /// <summary>
    /// Heuristic for "is this plan stale": a plan verified more than the
    /// threshold ago is stale. A non-null screen delta also counts as a
    /// signal that the world changed since the plan was verified.
    /// </summary>
    internal PlanStaleAnswer AskPlanStale(PlanStaleQuestion q)
    {
        var ageExceeded = q.SecondsSinceLastVerification.HasValue
            && q.SecondsSinceLastVerification.Value > PlanStaleThresholdSeconds;

        var screenChanged = !string.IsNullOrWhiteSpace(q.ScreenDelta);

        if (ageExceeded || screenChanged)
        {
            return new PlanStaleAnswer
            {
                Type = q.SchemaName,
                AnsweredBy = "heuristic",
                IsStale = true,
                Confidence = ageExceeded && screenChanged ? 0.9 : 0.6,
                Reason = ageExceeded ? $"plan age {q.SecondsSinceLastVerification}s exceeds threshold {PlanStaleThresholdSeconds}s"
                                     : "screen delta since last verification"
            };
        }

        return new PlanStaleAnswer
        {
            Type = q.SchemaName,
            AnsweredBy = "heuristic",
            IsStale = false,
            Confidence = 0.5,
            Reason = "plan within threshold and no screen delta"
        };
    }

    /// <summary>
    /// Whole-word (case-insensitive) containment check. For multi-word
    /// phrases, ordinary case-insensitive containment is used (the phrase
    /// itself is a whole unit, e.g. "send email").
    /// </summary>
    private static bool ContainsWholeWord(string text, string term)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(term))
            return false;

        // Multi-word phrase: plain case-insensitive containment.
        if (term.Contains(' '))
            return text.Contains(term, StringComparison.OrdinalIgnoreCase);

        var pattern = $@"\b{System.Text.RegularExpressions.Regex.Escape(term)}\b";
        return System.Text.RegularExpressions.Regex.IsMatch(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

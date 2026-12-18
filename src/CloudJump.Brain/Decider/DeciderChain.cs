namespace CloudJump.Brain.Decider;

/// <summary>
/// The bounded decider chain: local model → planner structured → heuristics,
/// in that order, with a per-hop timeout and graceful degradation.
/// <para>
/// Hop semantics:
/// <list type="bullet">
/// <item><see cref="RiskyQuestion"/>: the heuristic floor is <i>always</i>
/// consulted and merged into the model answer — a decider may only
/// <i>add</i> caution (DESIGN §9: the safety gate must never depend on
/// model availability). If every model hop fails, the floor answer
/// stands on its own.</item>
/// <item>All other question types: heuristics are the last-resort hop,
/// consulted only when both model hops fail (timeout or provider error).</item>
/// </list>
/// </para>
/// </summary>
public sealed class DeciderChain : IDecider
{
    private readonly IDecider? _local;
    private readonly IDecider? _planner;
    private readonly HeuristicDecider _heuristics;
    private readonly int _hopTimeoutMilliseconds;

    /// <summary>The chain's name, used as the <c>answered_by</c> marker.</summary>
    public string Name => "decider-chain";

    /// <summary>
    /// Creates a decider chain. Model hops may be null (skipped); the
    /// heuristic floor is always present.
    /// </summary>
    /// <param name="local">Hop 1: a LocalModelDecider (or null to skip).</param>
    /// <param name="planner">Hop 2: a PlannerStructuredDecider (or null to skip).</param>
    /// <param name="heuristics">The offline floor — required.</param>
    /// <param name="hopTimeoutMilliseconds">Per-model-hop timeout in milliseconds.</param>
    public DeciderChain(
        IDecider? local,
        IDecider? planner,
        HeuristicDecider heuristics,
        int hopTimeoutMilliseconds = 5000)
    {
        _local = local;
        _planner = planner;
        _heuristics = heuristics ?? throw new ArgumentNullException(nameof(heuristics));
        if (hopTimeoutMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(hopTimeoutMilliseconds), hopTimeoutMilliseconds, "Must be > 0.");
        _hopTimeoutMilliseconds = hopTimeoutMilliseconds;
    }

    /// <summary>
    /// Asks a bounded question, walking the chain and degrading gracefully.
    /// </summary>
    public async Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
    {
        if (question is null)
            throw new ArgumentNullException(nameof(question));

        // The risk floor is consulted unconditionally for RiskyQuestion —
        // even when the models answer, it can only add caution.
        if (question is RiskyQuestion risky)
        {
            var floor = (RiskyAnswer)await _heuristics.AskAsync(risky, ct);
            var modelAnswer = await TryModelHops(risky, ct);
            return modelAnswer is RiskyAnswer modelRisk
                ? RiskyAnswer.MergeCautiously(modelRisk, floor)
                : floor;
        }

        var answer = await TryModelHops(question, ct);
        if (answer is not null)
            return answer;

        // Both model hops failed (down/timeout/bad JSON): the floor answers.
        return await _heuristics.AskAsync(question, ct);
    }

    /// <summary>
    /// Tries each model hop in order with its own per-hop timeout. A hop
    /// failure (timeout, provider unreachable, bad response, malformed or
    /// type-mismatched JSON) falls through to the next hop. An outer
    /// cancellation propagates.
    /// </summary>
    private async Task<DeciderAnswer?> TryModelHops(DeciderQuestion question, CancellationToken outerCt)
    {
        foreach (var hop in new IDecider?[] { _local, _planner })
        {
            if (hop is null)
                continue;

            try
            {
                using var hopCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                hopCts.CancelAfter(_hopTimeoutMilliseconds);
                return await hop.AskAsync(question, hopCts.Token);
            }
            catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
            {
                // Per-hop timeout (or the hop's own cancellation) → next hop.
            }
            catch (ProviderUnreachableException)
            {
                // Hop unreachable → next hop.
            }
            catch (ProviderBadResponseException)
            {
                // Hop returned a bad response → next hop.
            }
            catch (ModelNotAvailableException)
            {
                // Hop's model missing → next hop.
            }
            catch (System.Text.Json.JsonException)
            {
                // Hop returned unparseable JSON → next hop.
            }
            catch (InvalidOperationException)
            {
                // Hop answered the wrong question type → next hop.
            }
        }

        return null;
    }
}

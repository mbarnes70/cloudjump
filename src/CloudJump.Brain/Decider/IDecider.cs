namespace CloudJump.Brain.Decider;

/// <summary>
/// The decider interface — bounded question in, structured answer out.
/// <para>
/// Deciders answer ONLY the four bounded question types
/// (<see cref="SpeechForMeQuestion"/>, <see cref="StepDoneQuestion"/>,
/// <see cref="RiskyQuestion"/>, <see cref="PlanStaleQuestion"/>).
/// Open-ended generation is out of scope: the answer schema is a
/// bool + confidence + capped reason, and there is no room for essays.
/// </para>
/// </summary>
public interface IDecider
{
    /// <summary>
    /// The decider's name, used as the <c>answered_by</c> provenance marker
    /// on answers (e.g. "local-model", "planner-structured", "heuristic").
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Asks a bounded question.
    /// </summary>
    /// <param name="question">One of the four bounded question types.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// A structured <see cref="DeciderAnswer"/> whose <c>type</c>
    /// discriminator matches the question's <c>SchemaName</c>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="question"/> is null, or when a
    /// decider is asked a question type it cannot answer.
    /// </exception>
    Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default);
}

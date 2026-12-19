namespace CloudJump.Voice;

/// <summary>One transcription result delivered by an STT provider.</summary>
/// <param name="Text">The recognized text.</param>
/// <param name="IsPartial">
/// True while the utterance is still being streamed (partial transcript
/// toward the brain, DESIGN.md §6.5); false for the final result.
/// </param>
public sealed record SttTranscription(string Text, bool IsPartial);

/// <summary>
/// Everything an STT turn needs. Kept deliberately free of whisper-specific
/// detail so cloud STT adapters can slot behind the same consent gate later
/// (DESIGN.md §6.5 — design only, no cloud adapter in this task).
/// </summary>
public sealed record SttOptions
{
    /// <summary>ISO-639-1 language code, or "auto" for detection.</summary>
    public string Language { get; init; } = SttLanguages.Auto;
}

/// <summary>
/// Contract every STT backend implements. <see cref="IsLocal"/> drives the
/// "what leaves your computer" consent surface (DESIGN.md §6.4/§6.5): local
/// providers are always allowed; cloud providers must additionally pass the
/// user's cloud-consent gate before audio leaves the machine. The gate itself
/// lives in the App/Safety layer — this interface only reports which side of
/// it a provider sits on.
/// </summary>
public interface ISttProvider : IAsyncDisposable
{
    /// <summary>Provider name for the consent/status UI (e.g. "whisper.cpp (local)").</summary>
    string Name { get; }

    /// <summary>True when audio never leaves this machine.</summary>
    bool IsLocal { get; }

    /// <summary>
    /// Transcribes a complete WAV utterance. Partial-transcript streaming
    /// toward the brain is layered on top of this contract later; the brain
    /// bridge is explicitly out of scope for the harness.
    /// </summary>
    Task<SttTranscription> TranscribeAsync(ReadOnlyMemory<byte> wavAudio, SttOptions options, CancellationToken cancellationToken);
}

/// <summary>
/// The production <see cref="ISttProvider"/>: posts audio to the local
/// whisper.cpp server's OpenAI-compatible
/// <c>POST /v1/audio/transcriptions</c> endpoint. Loopback is asserted on
/// every request; redirects and proxying are disabled at the client level.
/// </summary>
public sealed class WhisperSttClient : ISttProvider
{
    private static readonly Uri TranscriptionsPath = new("/v1/audio/transcriptions", UriKind.Relative);

    private readonly HttpClient _client;
    private readonly string _modelPath;

    /// <summary>Creates a client for the server managed by <paramref name="manager"/>.</summary>
    public WhisperSttClient(WhisperServerManager manager, HttpClient client, string modelPath)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _modelPath = modelPath ?? throw new ArgumentNullException(nameof(modelPath));
        BaseUrl = manager.BaseUrl;
    }

    /// <summary>Creates a standalone client bound to <paramref name="baseUrl"/> (must be loopback).</summary>
    public WhisperSttClient(Uri baseUrl, HttpClient client, string modelPath)
    {
        LoopbackGuard.EnsureLoopback(baseUrl, "STT client creation");
        BaseUrl = baseUrl;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _modelPath = modelPath ?? throw new ArgumentNullException(nameof(modelPath));
    }

    /// <inheritdoc/>
    public string Name => "whisper.cpp (local)";

    /// <inheritdoc/>
    public bool IsLocal => true;

    /// <summary>The loopback base URL every request is asserted against.</summary>
    public Uri BaseUrl { get; }

    /// <inheritdoc/>
    public async Task<SttTranscription> TranscribeAsync(
        ReadOnlyMemory<byte> wavAudio, SttOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Assert before anything leaves the process.
        var target = new Uri(BaseUrl, TranscriptionsPath);
        LoopbackGuard.EnsureLoopback(target, "audio transcription");

        using var content = new MultipartFormDataContent();
        var audioContent = new ByteArrayContent(wavAudio.ToArray());
        audioContent.Headers.ContentType = new("audio/wav");
        content.Add(audioContent, "file", "audio.wav");
        content.Add(new StringContent(Path.GetFileName(_modelPath)), "model");
        if (!string.Equals(options.Language, SttLanguages.Auto, StringComparison.Ordinal))
        {
            content.Add(new StringContent(options.Language), "language");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, TranscriptionsPath) { Content = content };
        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return new SttTranscription(ExtractTextField(text), IsPartial: false);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Pulls the "text" field out of the OpenAI-compatible JSON response with a
    /// minimal parser — the harness avoids a JSON dependency and only ever
    /// needs this one field.
    /// </summary>
    public static string ExtractTextField(string json)
    {
        // Robust enough for the OpenAI transcription schema: {"text": "..."}
        const string key = "\"text\"";
        int keyIndex = json.IndexOf(key, StringComparison.Ordinal);
        if (keyIndex < 0)
        {
            return string.Empty;
        }

        int colon = json.IndexOf(':', keyIndex + key.Length);
        if (colon < 0)
        {
            return string.Empty;
        }

        int start = colon + 1;
        while (start < json.Length && char.IsWhiteSpace(json[start]))
        {
            start++;
        }

        if (start >= json.Length || json[start] != '"')
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder();
        for (int i = start + 1; i < json.Length; i++)
        {
            char c = json[i];
            if (c == '"' && json[i - 1] != '\\')
            {
                return sb.ToString();
            }

            if (c == '\\' && i + 1 < json.Length)
            {
                i++;
                sb.Append(json[i] switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    var other => other,
                });
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}

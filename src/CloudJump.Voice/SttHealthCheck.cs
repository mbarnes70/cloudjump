using System.Text;

namespace CloudJump.Voice;

/// <summary>Outcome of the shared STT health check.</summary>
/// <param name="Health">Whether <c>GET /health</c> answered 2xx.</param>
/// <param name="TranscriptionOk">
/// Whether the transcription probe succeeded. Null when never run
/// (health failed, so transcription was skipped).
/// </param>
/// <param name="Error">Human-readable failure reason; null when healthy.</param>
public sealed record SttHealthCheckResult(
    bool Health,
    bool? TranscriptionOk,
    string? Error)
{
    /// <summary>True only when the endpoint is healthy AND can transcribe.</summary>
    public bool IsHealthy => Health && TranscriptionOk == true;
}

/// <summary>
/// Shared STT endpoint health check (task t_3aa15ceb, fix 1): the same
/// <c>GET /health</c> + silence-WAV transcription probe the Connection
/// "Test" button runs, factored out so "Enable Voice" can reuse it verbatim
/// instead of duplicating the logic. Loopback-only: every request goes
/// through <see cref="LoopbackHttpClientFactory"/> and
/// <see cref="LoopbackGuard.EnsureLoopback"/> — speech audio never leaves the
/// box (DESIGN.md §6.5). Never throws: every failure mode is returned as a
/// human-readable error on the result.
/// </summary>
public static class SttHealthCheck
{
    /// <summary>
    /// Full check against a loopback whisper endpoint: health probe first
    /// (fast, 5 s), then — only when health answered — the transcription
    /// probe (bounded, default 60 s; whisper model load can be slow).
    /// </summary>
    /// <param name="baseUrl">Loopback base URL (e.g. http://127.0.0.1:8080/).</param>
    /// <param name="modelFileName">Model file name posted as the "model" field.</param>
    /// <param name="language">Language code for the probe ("en" is fine for silence).</param>
    /// <param name="transcriptionTimeout">Whole-transcription-probe bound.</param>
    /// <param name="cancellationToken">Caller cancellation (probe stages guard their own timeouts).</param>
    public static async Task<SttHealthCheckResult> CheckAsync(
        Uri baseUrl,
        string modelFileName,
        string language = "en",
        TimeSpan? transcriptionTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);

        // Step 1: /health (the manager's bounded, loopback-guarded probe).
        var (healthy, healthError) = await WhisperServerManager
            .ProbeEndpointHealthAsync(baseUrl, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        if (!healthy)
        {
            return new SttHealthCheckResult(false, null, healthError ?? "health probe failed.");
        }

        // Step 2: transcription probe with a bounded timeout.
        var (ok, txError) = await ProbeTranscriptionAsync(
            baseUrl, modelFileName, language, transcriptionTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!ok)
        {
            return new SttHealthCheckResult(true, false, txError ?? "transcription probe failed.");
        }

        return new SttHealthCheckResult(true, true, null);
    }

    /// <summary>
    /// Posts a 1-second silence WAV (16 kHz mono 16-bit PCM) to
    /// <see cref="WhisperEndpoints.Transcriptions"/> and requires a 2xx whose
    /// body parses to a text field. Never throws.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> ProbeTranscriptionAsync(
        Uri baseUrl,
        string modelFileName,
        string language,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        try
        {
            // Fail-closed: refuse to send speech audio anywhere but loopback.
            LoopbackGuard.EnsureLoopback(baseUrl, "STT transcription probe");

            var wav = BuildSilenceWav16kHz16bitMono(seconds: 1);
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent(wav), "file", "silence.wav");
            content.Add(new StringContent(modelFileName), "model");
            content.Add(new StringContent(language), "language");

            using var client = LoopbackHttpClientFactory.Create(baseUrl);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60)); // transcription can take ~10-30s on slow VMs
            using var request = new HttpRequestMessage(HttpMethod.Post, WhisperEndpoints.Transcriptions)
            {
                Content = content,
            };
            using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return WhisperSttClient.ExtractTextField(json) is not null
                    ? (true, null)
                    : (false, "transcription response had no text field.");
            }

            var errBody = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return (false, $"HTTP {(int)response.StatusCode}: {errBody}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "transcription probe timed out (model load or inference took >60s).");
        }
        catch (OperationCanceledException)
        {
            return (false, "transcription probe cancelled.");
        }
        catch (InvalidOperationException ex)
        {
            return (false, ex.Message); // non-loopback target (the guard)
        }
        catch (Exception ex)
        {
            return (false, $"transcription probe failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds a minimal 16 kHz mono 16-bit PCM WAV containing
    /// <paramref name="seconds"/> of silence (RIFF header + PCM data).
    /// </summary>
    public static byte[] BuildSilenceWav16kHz16bitMono(int seconds)
    {
        const int sampleRate = 16000;
        const int channels = 1;
        const int bitsPerSample = 16;
        int bytesPerSample = bitsPerSample / 8;
        int sampleCount = sampleRate * seconds;
        int dataSize = sampleCount * channels * bytesPerSample;

        using var ms = new MemoryStream(44 + dataSize);
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + dataSize);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16); // PCM chunk size
            writer.Write((short)1); // PCM format
            writer.Write((short)channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * bytesPerSample);
            writer.Write((short)(channels * bytesPerSample));
            writer.Write((short)bitsPerSample);
            writer.Write("data"u8);
            writer.Write(dataSize);
            writer.Write(new byte[dataSize]);
        }

        return ms.ToArray();
    }
}

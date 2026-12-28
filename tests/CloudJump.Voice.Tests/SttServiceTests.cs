using System.Net;

namespace CloudJump.Voice.Tests;

public class SttServiceTests
{
    /// <summary>Fakes the whisper.cpp OpenAI-compatible transcription endpoint.</summary>
    private static async Task<(Dictionary<string, string> Fields, byte[]? Audio)> ReadMultipartAsync(
        HttpListenerRequest request, CancellationToken ct)
    {
        string body = await new StreamReader(request.InputStream).ReadToEndAsync(ct);
        string? contentType = request.ContentType;
        if (contentType is null || !contentType.Contains("boundary=", StringComparison.OrdinalIgnoreCase))
        {
            return (new Dictionary<string, string>(), null);
        }

        string boundary = contentType[(contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase) + 9)..];
        boundary = boundary.Trim('"'); // ContentType may quote the boundary token
        var fields = new Dictionary<string, string>();
        byte[]? audio = null;
        foreach (var rawPart in body.Split($"--{boundary}", StringSplitOptions.RemoveEmptyEntries))
        {
            int headerEnd = rawPart.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0)
            {
                continue;
            }

            string headers = rawPart[..headerEnd];
            string value = rawPart[(headerEnd + 4)..].TrimEnd('\r', '\n', '-', ' ');
            var nameMatch = System.Text.RegularExpressions.Regex.Match(headers, "name=([^\\s;\"']+)");
            if (!nameMatch.Success)
            {
                continue;
            }

            string fieldName = nameMatch.Groups[1].Value.Trim('"');
            if (fieldName == "file")
            {
                audio = System.Text.Encoding.UTF8.GetBytes(value);
            }
            else
            {
                fields[fieldName] = value;
            }
        }

        return (fields, audio);
    }

    [Fact]
    public async Task Transcribe_PostsAudioAndLanguage_ReturnsText()
    {
        string? receivedLanguage = null;
        string? receivedModel = null;
        byte[]? receivedAudio = null;

        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            if (ctx.Request.Url is null || !LoopbackGuard.IsLoopback(ctx.Request.Url))
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                return;
            }

            Assert.Equal("/v1/audio/transcriptions", ctx.Request.Url.AbsolutePath);
            var (fields, audio) = await ReadMultipartAsync(ctx.Request, ct);
            receivedLanguage = fields.TryGetValue("language", out var lang) ? lang : null;
            receivedModel = fields.TryGetValue("model", out var mdl) ? mdl : null;
            receivedAudio = audio;

            ctx.Response.ContentType = "application/json";
            byte[] body = """{"text":"turn off HDR"}"""u8.ToArray();
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body, ct);
            ctx.Response.Close();
        });

        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var stt = new WhisperSttClient(server.BaseAddress, client, @"C:\models\ggml-small.bin");

        byte[] wav = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x01 };
        var result = await stt.TranscribeAsync(wav, new SttOptions { Language = "de" }, CancellationToken.None);

        Assert.Equal("turn off HDR", result.Text);
        Assert.False(result.IsPartial);
        Assert.Equal("de", receivedLanguage);
        Assert.Equal("ggml-small.bin", receivedModel);
        Assert.NotNull(receivedAudio);
        Assert.True(receivedAudio!.Length > 0);
    }

    [Fact]
    public async Task Transcribe_LanguageAuto_OmitsLanguageField()
    {
        string? receivedLanguage = "sentinel";
        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            var (fields, _) = await ReadMultipartAsync(ctx.Request, ct);
            receivedLanguage = fields.TryGetValue("language", out var lang) ? lang : null;
            ctx.Response.ContentType = "application/json";
            byte[] body = """{"text":"hello"}"""u8.ToArray();
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body, ct);
            ctx.Response.Close();
        });

        using var client = LoopbackHttpClientFactory.Create(server.BaseAddress);
        await using var stt = new WhisperSttClient(server.BaseAddress, client, "model.bin");

        var result = await stt.TranscribeAsync(new byte[] { 1 }, new SttOptions(), CancellationToken.None);

        Assert.Equal("hello", result.Text);
        Assert.Null(receivedLanguage); // field absent
    }

    [Fact]
    public void Constructor_RejectsNonLoopbackUrl()
    {
        using var client = new HttpClient();
        Assert.Throws<InvalidOperationException>(
            () => new WhisperSttClient(new Uri("http://cloud.example.com/v1"), client, "model.bin"));
    }

    [Fact]
    public async Task LocalProvider_ReportsItselfLocal()
    {
        await using var stt = new WhisperSttClient(
            new Uri("http://127.0.0.1:8178"), new HttpClient(), "model.bin");
        Assert.True(stt.IsLocal);
        Assert.Contains("local", stt.Name);
    }

    [Theory]
    [InlineData("""{"text":"hi"}""", "hi")]
    [InlineData("""{"text":"say \"ok\" now"}""", """say "ok" now""")]
    [InlineData("""{"text":"café \u00e9\u00fc"}""", "café éü")]
    [InlineData("""{"other":1}""", "")]
    public void ExtractTextField_ParsesOpenAIResponseShape(string json, string expected)
    {
        Assert.Equal(expected, WhisperSttClient.ExtractTextField(json));
    }

    [Fact]
    public void ExtractTextField_DecodesStandardEscapes()
    {
        Assert.Equal("line\nbreak\tand\r", WhisperSttClient.ExtractTextField(
            """{"text":"line\nbreak\tand\r"}"""));
    }

    [Fact]
    public void ExtractTextField_IgnoresNestedObjects_TakesTopLevelText()
    {
        string json = """{"nested":{"text":"inner"},"text":"outer"}""";
        Assert.Equal("outer", WhisperSttClient.ExtractTextField(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("""{"text": 123}""")] // non-string "text" — fail safe to empty
    public void ExtractTextField_FailsSafeOnMalformedOrUnexpectedJson(string json)
    {
        Assert.Equal(string.Empty, WhisperSttClient.ExtractTextField(json));
    }

    [Fact]
    public void ExtractTextField_RoundTripsThroughJsonDocumentParse()
    {
        // Serialize an object through System.Text.Json (which escapes quotes
        // and non-ASCII), then require ExtractTextField to decode it exactly.
        string transcript = "say \"ok\" — café ☕";
        string json = System.Text.Json.JsonSerializer.Serialize(new { text = transcript });
        Assert.Equal(transcript, WhisperSttClient.ExtractTextField(json));

        // And the produced JSON must itself be valid per JsonDocument.Parse.
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(transcript, doc.RootElement.GetProperty("text").GetString());
    }
}

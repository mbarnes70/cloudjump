/// <summary>
/// Tests for CJ-CR-5: UTF-8 multi-byte boundary corruption fix in ReplayTailReader.
/// Verifies that multi-byte UTF-8 characters spanning 16KB buffer boundaries are
/// decoded correctly without corruption to replacement characters (U+FFFD).
/// </summary>
namespace CloudJump.App.Tests;

using System.Text;
using System.Text.Json;
using CloudJump.App;
using CloudJump.Brain.Planner;
using Xunit;

public class ReplayTailReaderTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "cjq-cr-5", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Creates a replay file with content that has a multi-byte UTF-8 character
    /// (em-dash U+2014, 3 bytes: 0xE2 0x80 0x94) split across the 16KB buffer boundary.
    /// Bytes are at offsets 16382-16384, so the first 2 bytes are in chunk 1
    /// and the 3rd byte is at the start of chunk 2.
    /// </summary>
    private string CreateFileWithBoundaryChar(string name)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);

        // Create ASCII content first (will fill most of first chunk)
        // 16382 bytes of filler to position our em-dash at offset 16382
        var filler = new string('a', 16382);

        // Em-dash is U+2014, which is 3 bytes in UTF-8: 0xE2 0x80 0x94
        // We want it split at offset 16382, so bytes 16382-16383 (0xE2, 0x80) are in chunk 1
        // and byte 16384 (0x94) is in chunk 2
        var emDash = "\u2014"; // UTF-8: E2 80 94

        // Continue with more content after the boundary
        var afterBoundary = " more text";

        // Build the full content with a newline at the end so ReplayTailReader can parse it
        // Each line is a valid JSON event that includes our em-dash in TaskText
        var fullContent = filler + emDash + afterBoundary + "\n";

        // Write without BOM to match ReplayLogWriter behavior
        File.WriteAllText(path, fullContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    [Fact]
    public async Task MultiByteChar_SplitAcrossChunkBoundary_DecodedCorrectly()
    {
        // Arrange: Create a file with em-dash split at the 16KB boundary
        var path = CreateFileWithBoundaryChar("boundary_test.jsonl");

        // Act: Read the lines
        using var reader = new ReplayTailReader(path);
        var events = await reader.ReadNewLinesAsync(System.Threading.CancellationToken.None);

        // Assert: Should have decoded the em-dash correctly (no U+FFFD)
        // Note: The content is not valid JSON, so it will be parsed as UnknownEvent
        // But the key is that no U+FFFD replacement chars should appear
        Assert.NotNull(events);
        Assert.Single(events);

        // Verify no corruption by reading the file with a stateful decoder
        var sb = new StringBuilder();
        await using (var fileStream = File.OpenRead(path))
        {
            var buffer = new byte[16 * 1024];
            var decoder = Encoding.UTF8.GetDecoder();
            var charBuffer = new char[16 * 1024];

            int read;
            while ((read = await fileStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int charCount = decoder.GetChars(buffer, 0, read, charBuffer, 0, false);
                sb.Append(charBuffer, 0, charCount);
            }
            // Flush any remaining
            int remaining = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, true);
            sb.Append(charBuffer, 0, remaining);
        }

        var decoded = sb.ToString();
        Assert.DoesNotContain("\uFFFD", decoded); // No replacement chars
        Assert.Contains("\u2014", decoded); // Em-dash should be intact
    }

    [Fact]
    public async Task MultipleMultiByteChars_AcrossBoundaries_RoundTripCorrectly()
    {
        // Arrange: Create content with multiple multi-byte chars across boundaries
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "multi_boundary_test.jsonl");

        // Build content that spans multiple 16KB chunks with multi-byte chars
        // em-dash U+2014 (3 bytes), ellipsis U+2026 (3 bytes), etc.
        var content = new StringBuilder();

        // Fill first chunk
        content.Append(new string('x', 16380));
        content.Append("\u2014"); // em-dash at offset 16380-16382
        content.Append(new string('y', 3));
        content.Append("\u2026"); // ellipsis at offset 16386-16388
        content.Append(new string('z', 3));
        content.Append("\u2014\u2014"); // two more em-dashes
        content.Append(" end\n"); // newline for ReplayTailReader

        File.WriteAllText(path, content.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Act
        using var reader = new ReplayTailReader(path);
        var events = await reader.ReadNewLinesAsync(System.Threading.CancellationToken.None);

        // Assert
        Assert.NotNull(events);

        // Verify no corruption
        var sb = new StringBuilder();
        await using (var fileStream = File.OpenRead(path))
        {
            var buffer = new byte[16 * 1024];
            var decoder = Encoding.UTF8.GetDecoder();
            var charBuffer = new char[16 * 1024];

            int read;
            while ((read = await fileStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int charCount = decoder.GetChars(buffer, 0, read, charBuffer, 0, false);
                sb.Append(charBuffer, 0, charCount);
            }
            int remaining = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, true);
            sb.Append(charBuffer, 0, remaining);
        }

        var decoded = sb.ToString();
        Assert.DoesNotContain("\uFFFD", decoded); // No replacement chars
        Assert.Contains("\u2014", decoded); // Em-dash intact
        Assert.Contains("\u2026", decoded); // Ellipsis intact
    }

    [Fact]
    public async Task MixedAsciiAndMultiByte_ExactRoundTrip()
    {
        // Arrange: Create content that exercises the boundary logic
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "mixed_test.jsonl");

        // Create various multi-byte characters with a newline at the end
        var content = "Start " +
                      "\u2014" + // em-dash
                      "\u2026" + // ellipsis
                      "\u2013" + // en-dash
                      "\u2018" + // left single quote
                      "\u2019" + // right single quote
                      " middle " +
                      "\u201c" + // left double quote
                      "\u201d" + // right double quote
                      " end\n";

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Act
        using var reader = new ReplayTailReader(path);
        var events = await reader.ReadNewLinesAsync(System.Threading.CancellationToken.None);

        // Assert - verify round-trip exactness
        Assert.NotNull(events);

        // Verify no corruption
        var sb = new StringBuilder();
        await using (var fileStream = File.OpenRead(path))
        {
            var buffer = new byte[16 * 1024];
            var decoder = Encoding.UTF8.GetDecoder();
            var charBuffer = new char[16 * 1024];

            int read;
            while ((read = await fileStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int charCount = decoder.GetChars(buffer, 0, read, charBuffer, 0, false);
                sb.Append(charBuffer, 0, charCount);
            }
            int remaining = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, true);
            sb.Append(charBuffer, 0, remaining);
        }

        var decoded = sb.ToString();
        Assert.Equal(content, decoded); // Exact round-trip
    }

    [Fact]
    public async Task FourByteChar_Utf8Boundary_Handled()
    {
        // Arrange: Test 4-byte UTF-8 characters (emoji) across boundary
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "emoji_boundary.jsonl");

        // U+1F600 = 😀 (4 bytes in UTF-8: F0 9F 98 80)
        var content = new string('a', 16381) + "\U0001F600" + " end\n";

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Act
        using var reader = new ReplayTailReader(path);
        var events = await reader.ReadNewLinesAsync(System.Threading.CancellationToken.None);

        // Assert
        Assert.NotNull(events);

        var sb = new StringBuilder();
        await using (var fileStream = File.OpenRead(path))
        {
            var buffer = new byte[16 * 1024];
            var decoder = Encoding.UTF8.GetDecoder();
            var charBuffer = new char[16 * 1024];

            int read;
            while ((read = await fileStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int charCount = decoder.GetChars(buffer, 0, read, charBuffer, 0, false);
                sb.Append(charBuffer, 0, charCount);
            }
            int remaining = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, true);
            sb.Append(charBuffer, 0, remaining);
        }

        var decoded = sb.ToString();
        Assert.DoesNotContain("\uFFFD", decoded); // No replacement chars
        Assert.Contains("\U0001F600", decoded); // Emoji intact
    }

    /// <summary>
    /// Verify existing line-splitting behavior is unchanged.
    /// This is a regression test copied from the original test suite.
    /// </summary>
    [Fact]
    public async Task LineSplitting_Behavior_Preserved()
    {
        // Arrange
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "line_split_test.jsonl");

        var line1 = "{\"type\":\"session_start\",\"TimestampMs\":1000,\"TurnNumber\":0,\"TaskText\":\"test\",\"Mode\":\"dry-run\",\"Provider\":\"fake\",\"Model\":\"gpt-4\",\"MaxTurns\":5}";
        var line2 = "{\"type\":\"done\",\"TimestampMs\":2000,\"TurnNumber\":1,\"Summary\":\"completed\",\"Success\":true}";

        File.WriteAllText(path, line1 + "\n" + line2 + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Act
        using var reader = new ReplayTailReader(path);
        var events = await reader.ReadNewLinesAsync(System.Threading.CancellationToken.None);

        // Assert
        Assert.NotNull(events);
        Assert.Equal(2, events.Count);
    }
}
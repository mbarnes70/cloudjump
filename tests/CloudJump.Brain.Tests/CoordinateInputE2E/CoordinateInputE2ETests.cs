using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CloudJump.Input;
using Xunit;

namespace CloudJump.Brain.Tests.CoordinateInputE2E;

/// <summary>
/// Serialized E2E collection: real SendInput against the live fixture window.
/// Real input is not interleaving-safe, so xunit must never parallelize
/// these tests (one fixture process at a time, all real desktop state).
/// </summary>
[CollectionDefinition("CoordinateInputE2E", DisableParallelization = true)]
public sealed class CoordinateInputE2ECollection
{
    private CoordinateInputE2ECollection()
    {
    }
}

/// <summary>
/// Phase-3 E2E tier (PROPOSAL-coordinate-input-tests.md): the fixture is a
/// real WPF process; InputService drives it through the committed Phase-2
/// coordinate API (RealInputSink + ExecuteCoordinate*Async) with a permissive
/// gate, and results are read back through UIA. The tests self-skip when the
/// fixture cannot be launched or foregrounded on this machine — never when a
/// coordinate lands in the wrong place.
/// </summary>
[Collection("CoordinateInputE2E")]
[Trait("Category", "E2E")]
public class CoordinateInputE2ETests
{
    private static readonly Regex OffsetPattern = new(@"Scroll offset:\s*(-?\d+)", RegexOptions.Compiled);

    /// <summary>
    /// A coordinate click (Move + LeftDown + LeftUp) on the fixture's submit
    /// button triggers its Click handler, which copies the input text into the
    /// output label. The input text itself is set through the UIA Value
    /// pattern (setup), so the ONLY thing that can fill the output label is
    /// the real coordinate click.
    /// </summary>
    [Fact]
    public async Task CoordinateClick_OnSubmit_FillsOutput()
    {
        using E2ETestContext ctx = E2ETestContext.Start();

        string token = "e2e-click-" + Guid.NewGuid().ToString("N")[..8];

        var inputBox = ctx.Find(FixtureAppHelper.IdInput);
        Assert.True(FixtureAppHelper.SetValue(inputBox, token),
            "ValuePattern.SetValue on FixtureInput failed (pattern unavailable on the live fixture).");

        var submit = ctx.Find(FixtureAppHelper.IdSubmit);
        (int x, int y) = CoordinateResolver.CenterOf(submit);

        var result = await ctx.Input.ExecuteCoordinateInputAsync(new[]
        {
            CoordinateInputRecord.Move(x, y, InputService.DefaultTag),
            CoordinateInputRecord.LeftDown(x, y, InputService.DefaultTag),
            CoordinateInputRecord.LeftUp(x, y, InputService.DefaultTag),
        });

        Assert.True(result.Succeeded,
            $"Coordinate click was refused: {result.FailReason} — {result.Detail}");

        string output = ctx.WaitForText(FixtureAppHelper.IdOutput,
            text => text.Contains(token), 5000);
        Assert.True(output.Contains(token),
            "FixtureOutput did not echo the input token after the coordinate click — the click missed the submit button. Output was: '" + output + "'");
    }

    /// <summary>
    /// A wheel record at the fixture's scroll-area center moves the WPF
    /// ScrollViewer's vertical offset: a backward delta increases it, and
    /// scrolling forward returns it to zero.
    /// </summary>
    [Fact]
    public async Task CoordinateScroll_WheelDelta_MovesScrollOffset()
    {
        using E2ETestContext ctx = E2ETestContext.Start();

        var area = ctx.Find(FixtureAppHelper.IdScrollArea);
        (int x, int y) = CoordinateResolver.CenterOf(area);

        int initial = ReadScrollOffset(ctx, out string rawInitial);
        Assert.True(initial == 0,
            $"Expected a fresh fixture to start at scroll offset 0, saw '{rawInitial}'.");

        var down = await ctx.Input.ExecuteCoordinateScrollAsync(x, y, delta: -120);
        Assert.True(down.Succeeded, $"Wheel-down was refused: {down.FailReason} — {down.Detail}");

        string moved = ctx.WaitForText(FixtureAppHelper.IdScrollPosition,
            text => ParseOffset(text) > initial, 5000);
        Assert.True(ParseOffset(moved) > initial,
            $"Scroll offset did not increase after wheel-down (before={rawInitial}, after='{moved}') — the wheel event missed the scroll area.");

        // Scroll back to the top: repeat forward notches until the offset is 0.
        for (int i = 0; i < 60; i++)
        {
            if (ParseOffset(ReadScrollOffsetRaw(ctx)) == 0)
                break;
            var up = await ctx.Input.ExecuteCoordinateScrollAsync(x, y, delta: 120);
            Assert.True(up.Succeeded, $"Wheel-up was refused: {up.FailReason} — {up.Detail}");
        }

        string settled = ctx.WaitForText(FixtureAppHelper.IdScrollPosition,
            text => ParseOffset(text) == 0, 5000);
        Assert.True(ParseOffset(settled) == 0,
            $"Scroll offset did not return to 0 after scrolling back up (saw '{settled}').");
    }

    /// <summary>
    /// A coordinate drag (Move + LeftDown + Move + LeftUp) moves the fixture's
    /// draggable target into the drop zone; the fixture reports the drop in
    /// its status label.
    /// </summary>
    [Fact]
    public async Task CoordinateDrag_TargetIntoDropZone_ReportsDropped()
    {
        using E2ETestContext ctx = E2ETestContext.Start();

        // The fixture's drag target and drop zone are WPF Borders — no UIA
        // peer — so resolve via their centered child texts (test aligns to
        // the fixture's actual UIA surface; AutomationIds stay the contract).
        var target = ctx.Find(FixtureAppHelper.IdDragTarget, FixtureAppHelper.DragTargetFallbackName);
        var zone = ctx.Find(FixtureAppHelper.IdDropZone, FixtureAppHelper.DropZoneFallbackName);
        (int sx, int sy) = CoordinateResolver.CenterOf(target);
        (int ex, int ey) = CoordinateResolver.CenterOf(zone);

        var drag = await ctx.Input.ExecuteDragAsync(sx, sy, ex, ey);
        Assert.True(drag.Succeeded, $"Drag was refused: {drag.FailReason} — {drag.Detail}");

        string status = ctx.WaitForText(FixtureAppHelper.IdDragStatus,
            text => text.StartsWith("Drag: DROPPED"), 5000);
        Assert.True(status.StartsWith("Drag: DROPPED"),
            $"Fixture drag status did not report a drop (saw '{status}') — the drag missed the drop zone or WPF did not receive the move events.");
    }

    /// <summary>
    /// Kill-switch negative path: with CoordinateInputEnabled left at its
    /// default (false), the coordinate entry point refuses without touching
    /// the screen — the safety invariant of the Phase-2 API.
    /// </summary>
    [Fact]
    public async Task Coordinate_KillSwitchOff_RefusesWithoutSending()
    {
        using E2ETestContext ctx = E2ETestContext.Start();
        E2ETestContext.DisableCoordinate(ctx.Input);

        var result = await ctx.Input.ExecuteCoordinateScrollAsync(100, 100, -120);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.True((result.Detail ?? string.Empty).Contains("CoordinateInputEnabled"),
            "Expected the kill-switch refusal detail, got: " + result.Detail);
    }

    private static int ReadScrollOffset(E2ETestContext ctx, out string raw)
    {
        raw = FixtureAppHelper.GetText(ctx.Find(FixtureAppHelper.IdScrollPosition));
        return ParseOffset(raw);
    }

    private static string ReadScrollOffsetRaw(E2ETestContext ctx) =>
        FixtureAppHelper.GetText(ctx.Find(FixtureAppHelper.IdScrollPosition));

    private static int ParseOffset(string text)
    {
        Match m = OffsetPattern.Match(text);
        if (!m.Success)
            return int.MinValue; // label shape changed — assertions fail loudly
        return int.Parse(m.Groups[1].Value);
    }
}

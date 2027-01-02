using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Safety;

namespace CloudJump.Safety.Tests;

public class ConfirmationGateTests
{
    // A delay that completes almost immediately (simulates the countdown expiring).
    private static Task FastDelay(int ms, CancellationToken ct) => Task.Delay(1, ct);

    // A delay that never completes on its own (only via cancellation) so the test
    // can resolve the confirmation manually.
    private static Task InfiniteDelay(int ms, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);

    private static ConfirmationRequest Req(string id = "id1", RiskCategory cat = RiskCategory.Send)
        => new(id, cat, "Proceed?", 30_000);

    // ===== Countdown expiry =====

    [Fact]
    public async Task CountdownExpires_AutoProceeds_Allows()
    {
        var cfg = new SafetyConfig { CountdownAutoProceeds = true };
        var gate = new ConfirmationGate(cfg, FastDelay);
        var result = await gate.RequestAsync(Req());
        Assert.Equal(ConfirmationOutcome.Allowed, result.Outcome);
        Assert.True(result.TimedOut);
        Assert.True(result.ShouldProceed);
        Assert.Equal(0, gate.PendingCount);
    }

    [Fact]
    public async Task CountdownExpires_AutoProceedsOff_Denies()
    {
        var cfg = new SafetyConfig { CountdownAutoProceeds = false };
        var gate = new ConfirmationGate(cfg, FastDelay);
        var result = await gate.RequestAsync(Req());
        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.True(result.TimedOut);
        Assert.False(result.ShouldProceed);
    }

    // ===== User resolution =====

    [Fact]
    public async Task UserResolves_Allows()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var task = gate.RequestAsync(Req());
        Assert.Equal(1, gate.PendingCount);
        Assert.True(gate.Resolve("id1", ConfirmationOutcome.Allowed));
        var result = await task;
        Assert.Equal(ConfirmationOutcome.Allowed, result.Outcome);
        Assert.False(result.TimedOut);
        Assert.True(result.ShouldProceed);
        Assert.Equal(0, gate.PendingCount);
    }

    [Fact]
    public async Task UserResolves_Denies()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var task = gate.RequestAsync(Req());
        Assert.True(gate.Resolve("id1", ConfirmationOutcome.Denied));
        var result = await task;
        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.False(result.ShouldProceed);
    }

    [Fact]
    public async Task Resolve_Twice_SecondReturnsFalse()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var task = gate.RequestAsync(Req());
        Assert.True(gate.Resolve("id1", ConfirmationOutcome.Allowed));
        Assert.False(gate.Resolve("id1", ConfirmationOutcome.Allowed)); // already resolved
        await task;
    }

    [Fact]
    public void Resolve_UnknownId_ReturnsFalse()
    {
        var gate = new ConfirmationGate(new SafetyConfig());
        Assert.False(gate.Resolve("nope", ConfirmationOutcome.Allowed));
    }

    // ===== Validation / lifecycle =====

    [Fact]
    public async Task DuplicateConfirmId_Throws()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        _ = gate.RequestAsync(Req("dup"));
        await Assert.ThrowsAsync<ArgumentException>(() => gate.RequestAsync(Req("dup")));
        gate.CancelAllPending();
    }

    [Fact]
    public async Task EmptyConfirmId_Throws()
    {
        var gate = new ConfirmationGate(new SafetyConfig());
        await Assert.ThrowsAsync<ArgumentException>(() => gate.RequestAsync(Req("")));
    }

    [Fact]
    public async Task NullRequest_Throws()
    {
        var gate = new ConfirmationGate(new SafetyConfig());
        await Assert.ThrowsAsync<ArgumentNullException>(() => gate.RequestAsync(null!));
    }

    [Fact]
    public async Task Events_Fire()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), FastDelay);
        ConfirmationRequest? requested = null;
        ConfirmationResult? resolved = null;
        gate.Requested += r => requested = r;
        gate.Resolved += r => resolved = r;

        await gate.RequestAsync(Req("evt"));

        Assert.NotNull(requested);
        Assert.Equal("evt", requested!.ConfirmId);
        Assert.NotNull(resolved);
        Assert.Equal("evt", resolved!.Request.ConfirmId);
    }

    // P2-5: Stale-pill race — a fast countdown must not resolve before Requested.
    // With the fix, Requested always precedes Resolved for a given request id.
    [Fact]
    public async Task Requested_AlwaysPrecedesResolved_FastCountdown()
    {
        // Use a delay that completes immediately to maximize the race window.
        var gate = new ConfirmationGate(new SafetyConfig(), (ms, ct) => Task.CompletedTask);
        var order = new List<string>();
        gate.Requested += _ => order.Add("requested");
        gate.Resolved += _ => order.Add("resolved");

        await gate.RequestAsync(Req("race"));

        Assert.Equal(new[] { "requested", "resolved" }, order);
    }

    [Fact]
    public async Task Requested_PrecedesResolved_CancelledCaller()
    {
        // An already-cancelled caller's token fires the denial path; even there
        // the pill must be shown before the resolution lands.
        var gate = new ConfirmationGate(new SafetyConfig(), (ms, ct) => Task.CompletedTask);
        var order = new List<string>();
        gate.Requested += _ => order.Add("requested");
        gate.Resolved += _ => order.Add("resolved");

        var cts = new CancellationTokenSource();
        cts.Cancel();
        await gate.RequestAsync(Req("cancel"), cts.Token);

        Assert.Equal(new[] { "requested", "resolved" }, order);
    }

    [Fact]
    public async Task CancelAllPending_ResolvesDenied()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var task = gate.RequestAsync(Req());
        Assert.Equal(1, gate.PendingCount);

        gate.CancelAllPending();

        Assert.Equal(0, gate.PendingCount);
        var result = await task;
        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void CancelAllPending_NothingPending_NoOp()
    {
        var gate = new ConfirmationGate(new SafetyConfig());
        gate.CancelAllPending(); // must not throw
        Assert.Equal(0, gate.PendingCount);
    }

    // ===== CTS disposal (CJ-CORE-7) =====
    //
    // There is no seam exposing Pending.Cts, so disposal is asserted through its
    // observable effect: the countdown token handed to the injected delay IS the
    // linked CTS's token. Once the gate disposes that CTS, reading WaitHandle on
    // that token throws ObjectDisposedException (even though the token is already
    // cancelled, which short-circuits Register); a live CTS would return a handle.

    private static Task CapturingDelay(int ms, CancellationToken ct)
    {
        capturedCountdownTokens.Add(ct);
        return Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    private static readonly List<CancellationToken> capturedCountdownTokens = new();

    [Fact]
    public async Task Resolve_DisposesCts()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), CapturingDelay);
        var task = gate.RequestAsync(Req());

        Assert.True(gate.Resolve("id1", ConfirmationOutcome.Allowed));
        await task;

        Assert.Throws<ObjectDisposedException>(() => capturedCountdownTokens[^1].WaitHandle);;
    }

    [Fact]
    public async Task CancelAllPending_DisposesCts()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), CapturingDelay);
        var task = gate.RequestAsync(Req());

        gate.CancelAllPending();
        await task;

        Assert.Throws<ObjectDisposedException>(() => capturedCountdownTokens[^1].WaitHandle);;
    }

    [Fact]
    public async Task GateDispose_DisposesCtsOfPendingRequests()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), CapturingDelay);
        _ = gate.RequestAsync(Req("d1"));
        _ = gate.RequestAsync(Req("d2"));

        gate.Dispose();

        Assert.Equal(0, gate.PendingCount);
        Assert.Throws<ObjectDisposedException>(() => capturedCountdownTokens[^1].WaitHandle);;
        Assert.Throws<ObjectDisposedException>(() => capturedCountdownTokens[^2].WaitHandle);;
    }

    [Fact]
    public void GateDispose_NothingPending_NoOp()
    {
        var gate = new ConfirmationGate(new SafetyConfig());
        gate.Dispose(); // must not throw
        gate.Dispose(); // and is idempotent
    }

    // ===== CJ-P3-12: throwing Requested subscriber is contained =====

    [Fact]
    public async Task ThrowingRequestedSubscriber_DoesNotLeak_AndRequestStillResolves()
    {
        // "Via Resolve": subscriber throws, but the user can still resolve the request.
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        Exception? faulted = null;
        gate.SubscriberFaulted += ex => faulted = ex;
        gate.Requested += _ => throw new InvalidOperationException("UI pill render failed");

        var task = gate.RequestAsync(Req("throw1"));

        Assert.Equal(1, gate.PendingCount); // pending entry intact, not leaked/lost
        Assert.True(gate.Resolve("throw1", ConfirmationOutcome.Denied));
        var result = await task;
        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.Equal(0, gate.PendingCount);
        Assert.IsType<InvalidOperationException>(faulted);
    }

    [Fact]
    public async Task ThrowingRequestedSubscriber_CountdownStillRuns()
    {
        // "Via countdown": subscriber throws, and the countdown still resolves
        // the request (Denied on timeout here) instead of hanging forever.
        var gate = new ConfirmationGate(
            new SafetyConfig { CountdownAutoProceeds = false }, FastDelay);
        gate.Requested += _ => throw new InvalidOperationException("UI pill render failed");

        var result = await gate.RequestAsync(Req("throw2"));

        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.True(result.TimedOut);
        Assert.Equal(0, gate.PendingCount);
    }

    // ===== (existing) lifecycle =====

    [Fact]
    public async Task GateDispose_DoesNotThrowWhileCountdownInFlight()
    {
        var gate = new ConfirmationGate(new SafetyConfig { CountdownAutoProceeds = true }, FastDelay);
        _ = gate.RequestAsync(Req("race"));
        await Task.Delay(20); // let the countdown resolve (or nearly resolve)
        gate.Dispose(); // must not throw even if a CTS was just disposed by Complete
    }
}
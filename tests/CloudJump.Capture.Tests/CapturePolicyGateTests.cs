/// <summary>
/// Tests for the capture-policy enforcement point (CapturePolicyGate /
/// PolicyGateFrameSource): refused frames are dropped before they are encoded
/// or emitted, and the hard-refusal rule applies regardless of the exclude list.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class CapturePolicyGateTests
{
    /// <summary>Policy that records every consultation for ordering/count assertions.</summary>
    private sealed class CountingPolicy : ICapturePolicy
    {
        public List<string> Consulted { get; } = new();

        public bool ShouldCapture(string processName)
        {
            Consulted.Add(processName);
            return !processName.Contains("excluded", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static FrameData Frame(string processName, byte[]? jpeg = null)
    {
        return new FrameData
        {
            Pixels = new byte[16],
            JpegBytes = jpeg ?? new byte[] { 1, 2, 3 },
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 4, 4)),
            Timestamp = DateTime.UtcNow,
            Width = 4,
            Height = 4,
            Source = new CaptureSourceContext
            {
                Kind = CaptureSourceKind.Window,
                ProcessName = processName
            }
        };
    }

    private static async Task<List<FrameData>> CollectAsync(IFrameSource source)
    {
        var frames = new List<FrameData>();
        await foreach (var frame in source.GetFramesAsync())
        {
            frames.Add(frame);
        }

        return frames;
    }

    [Fact]
    public async Task Gate_DropsExcludedProcessFrame_NeverEmitted()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(new[] { "keepass" });
        var frames = new[] { Frame("notepad"), Frame("keepass"), Frame("chrome") };
        var gate = new PolicyGateFrameSource(new FakeFrameSource(frames), policy);

        // Act
        var emitted = await CollectAsync(gate);

        // Assert: excluded frame never reaches any consumer; others pass.
        Assert.Equal(new[] { "notepad", "chrome" }, emitted.Select(f => f.Source!.ProcessName));
        Assert.DoesNotContain(emitted, f => f.Source!.ProcessName == "keepass");
        Assert.Equal(1, gate.RefusedFrameCount);
    }

    [Fact]
    public async Task Gate_WindowsTerminalRefused_EvenWhenNotOnExcludeList()
    {
        // Arrange: user exclude list does NOT contain WindowsTerminal.
        var policy = new ExcludeListCapturePolicy(new[] { "keepass" });
        var frames = new[] { Frame("WindowsTerminal"), Frame("notepad") };
        var gate = new PolicyGateFrameSource(new FakeFrameSource(frames), policy);

        // Act
        var emitted = await CollectAsync(gate);

        // Assert: hard-refusal rule fires even though not user-excluded.
        Assert.DoesNotContain(emitted, f => f.Source!.ProcessName == "WindowsTerminal");
        Assert.Equal(1, gate.RefusedFrameCount);
    }

    [Fact]
    public void Gate_HardRefusal_IndependentOfPolicyOpinion()
    {
        // Even a permissive policy cannot override the hard-refusal set.
        Assert.False(CapturePolicyGate.ShouldEmit(
            new PermissiveCapturePolicy(),
            new CaptureSourceContext { Kind = CaptureSourceKind.Window, ProcessName = "WindowsTerminal" }));
        Assert.True(HardRefusals.IsRefused("WindowsTerminal"));
        Assert.True(HardRefusals.IsRefused("WINDOWSTERMINAL")); // case-insensitive
    }

    [Fact]
    public async Task Gate_NonExcludedProcessPassesThrough()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(new[] { "keepass" });
        var frame = Frame("notepad");
        var gate = new PolicyGateFrameSource(new FakeFrameSource(new[] { frame }), policy);

        // Act
        var emitted = await CollectAsync(gate);

        // Assert: frame intact (pixels, jpeg, identity) and no refusals.
        var single = Assert.Single(emitted);
        Assert.Same(frame, single);
        Assert.Equal(0, gate.RefusedFrameCount);
    }

    [Fact]
    public async Task Gate_DecoratorEmitsFrames_WithNonNullSource()
    {
        // Regression: real producers attach Source to every emitted frame; a
        // PolicyGateFrameSource wrapped around them must never emit an
        // unattributed frame (the null-Source branch exists only for legacy
        // frames and would silently bypass the exclude list on composition).
        var policy = new ExcludeListCapturePolicy(new[] { "keepass" });
        var frames = new[] { Frame("notepad"), Frame("keepass"), Frame("chrome") };
        var gate = new PolicyGateFrameSource(new FakeFrameSource(frames), policy);

        var emitted = await CollectAsync(gate);

        Assert.All(emitted, f => Assert.NotNull(f.Source));
        // Every emitted frame's Source matches the gate decision: all were allowed.
        Assert.All(emitted, f =>
            Assert.True(CapturePolicyGate.ShouldEmit(policy, f.Source),
                $"emitted frame with Source={f.Source!.ProcessName} that the gate would refuse"));
    }

    [Fact]
    public async Task Gate_PolicyConsultedBeforeAnyEncoding()
    {
        // Arrange: counting policy + a fake source whose "encode" is simulated by the
        // consumer. The policy must be consulted for EVERY frame before the consumer
        // (the encode/emit stage) sees it, and a refused frame's JPEG bytes must never
        // reach the consumer.
        var policy = new CountingPolicy();
        var encodedSeen = new List<string>();
        var frames = new[]
        {
            Frame("good-app"),
            Frame("excluded-app", jpeg: new byte[] { 0xDE, 0xAD }),
            Frame("WindowsTerminal", jpeg: new byte[] { 0xDE, 0xAD })
        };
        var gate = new PolicyGateFrameSource(new FakeFrameSource(frames), policy);

        // Act: consumer plays the role of the encode/emit stage.
        int consultedBeforeEncode = 0;
        await foreach (var frame in gate.GetFramesAsync())
        {
            // Every frame the consumer encodes must already have been through the
            // policy: number of policy consultations >= frames encoded so far + 1.
            consultedBeforeEncode++;
            Assert.True(
                policy.Consulted.Count >= consultedBeforeEncode,
                $"frame encoded ({consultedBeforeEncode}) before policy was consulted " +
                $"({policy.Consulted.Count} calls)");
            encodedSeen.Add(frame.Source!.ProcessName);
        }

        // Assert
        Assert.Equal(new[] { "good-app" }, encodedSeen);
        // Hard refusals short-circuit BEFORE the user policy (fail-closed order:
        // HardRefusals first, then policy) — only the 2 non-hard-refused frames
        // reach the policy; the WindowsTerminal frame is dropped without consulting it.
        Assert.Equal(2, policy.Consulted.Count);
        Assert.Equal(new[] { "good-app", "excluded-app" }, policy.Consulted);
        Assert.Equal(2, gate.RefusedFrameCount);
    }

    [Fact]
    public void Gate_NullSource_LegacyFrameAllowed()
    {
        // Legacy frames without attribution are allowed by the gate (the real
        // sources now always attach a Desktop/Window source before encoding).
        var frame = new FrameData { Width = 4, Height = 4 };
        Assert.True(CapturePolicyGate.ShouldEmit(new ExcludeListCapturePolicy(new[] { "keepass" }), frame.Source));
    }

    [Fact]
    public void PrivateModeCompositor_IsDeferredSeam()
    {
        // The per-window compositing seam exists as an interface only (Phase 4);
        // the enforcement point compiles and wires without an implementation.
        Assert.True(typeof(IPrivateModeCompositor).IsInterface);
    }
}

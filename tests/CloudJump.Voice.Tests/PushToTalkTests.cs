using System.Diagnostics;

namespace CloudJump.Voice.Tests;

/// <summary>Test keyboard source: pumps recorded events into subscribers.</summary>
internal sealed class FakeKeyboardSource : IKeyboardEventSource, IDisposable
{
    public event Action<KeyEvent>? KeyEventObserved;

    public void Send(uint vk, bool down, long t = 0) => KeyEventObserved?.Invoke(new KeyEvent(vk, down, t));

    public void Dispose()
    {
    }
}

public class PushToTalkTests
{
    [Fact]
    public void CtrlThenSpace_Activates_ReleaseOfEither_Deactivates()
    {
        using var source = new FakeKeyboardSource();
        var held = new List<bool>();
        using var ptt = new PushToTalkController(source);
        ptt.Held += () => held.Add(true);
        ptt.Released += () => held.Add(false);

        source.Send(PushToTalkController.VkControl, down: true);
        Assert.False(ptt.IsActive);
        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.True(ptt.IsActive);
        source.Send(PushToTalkController.VkSpace, down: false);
        Assert.False(ptt.IsActive);
        source.Send(PushToTalkController.VkControl, down: false);
        Assert.False(ptt.IsActive);

        Assert.Equal([true, false], held);
    }

    [Fact]
    public void SpaceThenCtrl_AlsoActivates()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        int heldCount = 0;
        ptt.Held += () => heldCount++;

        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.False(ptt.IsActive);
        source.Send(PushToTalkController.VkControl, down: true);
        Assert.True(ptt.IsActive);
        Assert.Equal(1, heldCount);
    }

    [Fact]
    public void IrrelevantKeys_AreIgnored()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        int events = 0;
        ptt.Held += () => events++;
        ptt.Released += () => events++;

        source.Send(0x41 /* A */, down: true);
        source.Send(0x41, down: false);
        Assert.False(ptt.IsActive);
        Assert.Equal(0, events);
    }

    [Fact]
    public void RepeatKeyDowns_DoNotRefire()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        int heldCount = 0;
        ptt.Held += () => heldCount++;

        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        source.Send(PushToTalkController.VkSpace, down: true); // key repeat
        source.Send(PushToTalkController.VkControl, down: true); // repeat

        Assert.Equal(1, heldCount);
        Assert.True(ptt.IsActive);
    }

    [Fact]
    public void InterleavedKeyChatter_ClosesMicOnEachRelease()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        int held = 0, released = 0;
        ptt.Held += () => held++;
        ptt.Released += () => released++;

        for (int i = 0; i < 3; i++)
        {
            source.Send(PushToTalkController.VkControl, down: true);
            source.Send(PushToTalkController.VkSpace, down: true);
            source.Send(PushToTalkController.VkSpace, down: false);
            source.Send(PushToTalkController.VkControl, down: false);
        }

        Assert.Equal(3, held);
        Assert.Equal(3, released);
    }

    [Fact]
    public void SubscribedSource_ReceivesEventsWithoutManualPumping()
    {
        var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.True(ptt.IsActive);
    }

    [Fact]
    public void SubscriberThrowingHandler_DoesNotBreakLaterEvents()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        ptt.Held += () => throw new InvalidOperationException("boom");

        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.True(ptt.IsActive); // state machine unaffected
        source.Send(PushToTalkController.VkSpace, down: false);
        Assert.False(ptt.IsActive);
    }

    [Fact]
    public void Log_EmitsFirstKeyEventLines_ExactlyOnce()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        var logs = new List<string>();
        ptt.Log += s => logs.Add(s);

        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        source.Send(PushToTalkController.VkSpace, down: false);
        source.Send(PushToTalkController.VkControl, down: false);

        Assert.Contains(logs, s => s.Contains("first Ctrl down observed"));
        Assert.Contains(logs, s => s.Contains("first Space down observed"));
        Assert.Contains(logs, s => s.Contains("Ctrl+Space held"));
        Assert.Contains(logs, s => s.Contains("Ctrl+Space released"));

        // One-time lines must fire exactly once even when the user repeats
        // the gesture (chatter must not spam the log).
        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        source.Send(PushToTalkController.VkSpace, down: false);
        source.Send(PushToTalkController.VkControl, down: false);

        Assert.Equal(1, logs.Count(s => s.Contains("first Ctrl down observed")));
        Assert.Equal(1, logs.Count(s => s.Contains("first Space down observed")));
        Assert.Equal(2, logs.Count(s => s.Contains("Ctrl+Space held")));
        Assert.Equal(2, logs.Count(s => s.Contains("Ctrl+Space released")));
    }

    [Fact]
    public void Log_SpaceFirstOrdering_EmitsFirstSpaceLine_BeforeHeld()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);
        var logs = new List<string>();
        ptt.Log += s => logs.Add(s);

        source.Send(PushToTalkController.VkSpace, down: true);
        source.Send(PushToTalkController.VkControl, down: true);

        int spaceFirst = logs.FindIndex(s => s.Contains("first Space down observed"));
        int held = logs.FindIndex(s => s.Contains("Ctrl+Space held"));
        Assert.True(spaceFirst >= 0);
        Assert.True(held >= 0);
        Assert.True(spaceFirst < held);
    }

    [Fact]
    public void Log_Dispose_EmitsLifecycleLine()
    {
        using var source = new FakeKeyboardSource();
        var ptt = new PushToTalkController(source);
        var logs = new List<string>();
        ptt.Log += s => logs.Add(s);

        ptt.Dispose();

        Assert.Contains(logs, s => s.Contains("disposed"));
    }
}

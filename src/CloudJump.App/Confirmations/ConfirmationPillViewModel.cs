using System;
using System.ComponentModel;
using System.Threading;
using CloudJump.Safety;

namespace CloudJump.App.Confirmations
{
    /// <summary>
    /// Pure-logic view-model for one confirmation pill (DESIGN.md §4.2 / §6.4).
    /// Takes a <see cref="ConfirmationRequest"/>, ticks the remaining countdown,
    /// exposes a display string ("Send test email in 27 s") and offers
    /// Cancel (→ Denied) and Now (→ Allowed). Deliberately references no
    /// WinUI/XAML types so it stays unit-testable; UI-thread marshalling of
    /// PropertyChanged is injected via <c>marshal</c>.
    /// <para>
    /// CJ-CR-6 F2: <c>_stopped</c> and <c>_expiredRaised</c> are touched from both
    /// the timer thread and the UI thread, so they are now <c>int</c> flags
    /// manipulated with <see cref="Interlocked"/> — no torn or stale reads.
    /// </para>
    /// </summary>
    public sealed class ConfirmationPillViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly ConfirmationRequest _request;
        private readonly Action<string, ConfirmationOutcome> _resolve;
        private readonly Action<Action> _marshal;
        private readonly Timer _timer;
        private readonly long _startedAtMs = Environment.TickCount64;
        private int _remainingSeconds;
        // 0 = false, 1 = true. Interlocked-only access (timer thread + UI thread).
        private int _stopped;
        private int _expiredRaised;

        /// <summary>Raised on the marshalled thread when the countdown reaches zero.</summary>
        public event Action<ConfirmationPillViewModel>? CountdownExpired;

        /// <inheritdoc />
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <param name="request">The confirmation to render.</param>
        /// <param name="autoProceeds">
        /// Expiry posture (SafetyConfig.CountdownAutoProceeds): true → the pill
        /// reads "Send … in N s" and expiry means Allow; false → expiry means Deny.
        /// </param>
        /// <param name="resolve">
        /// Callback that resolves the request (normally ConfirmationGate.Resolve).
        /// </param>
        /// <param name="marshal">
        /// Runs the given action on the UI thread (e.g. DispatcherQueue.TryEnqueue).
        /// Defaults to a direct call so tests can drive the VM without a dispatcher.
        /// </param>
        public ConfirmationPillViewModel(
            ConfirmationRequest request,
            bool autoProceeds,
            Action<string, ConfirmationOutcome> resolve,
            Action<Action>? marshal = null)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
            _marshal = marshal ?? (a => a());
            AutoProceeds = autoProceeds;
            _remainingSeconds = Math.Max(0, (int)Math.Ceiling(request.CountdownMs / 1000.0));

            _timer = new Timer(OnTick, null, dueTime: 50, period: 250);
        }

        /// <summary>The id used to resolve this confirmation with the gate.</summary>
        public string ConfirmId => _request.ConfirmId;

        /// <summary>Human-readable prompt from the request.</summary>
        public string Prompt => _request.Prompt;

        /// <summary>Risk category label (e.g. "Send", "Delete").</summary>
        public string CategoryLabel => _request.Category.ToString();

        /// <summary>The configured expiry posture for this pill.</summary>
        public bool AutoProceeds { get; }

        /// <summary>Seconds left before the countdown expires (0 once expired).</summary>
        public int RemainingSeconds => _remainingSeconds;

        /// <summary>
        /// The pill's display string, e.g. "Send test email in 27 s" under the
        /// auto-proceed posture, or "Send test email — denies in 27 s" when a
        /// timeout denies the action.
        /// </summary>
        public string DisplayText => AutoProceeds
            ? $"{_request.Prompt} in {Math.Max(_remainingSeconds, 0)} s"
            : $"{_request.Prompt} — denies in {Math.Max(_remainingSeconds, 0)} s";

        /// <summary>User chose to allow now (the "Now" button).</summary>
        public void Now() => _resolve(_request.ConfirmId, ConfirmationOutcome.Allowed);

        /// <summary>User cancelled (the "Cancel" button) → denied.</summary>
        public void Cancel() => _resolve(_request.ConfirmId, ConfirmationOutcome.Denied);

        /// <summary>
        /// Stop ticking because the gate reported this confirmation resolved
        /// (however it resolved). Idempotent; safe to call more than once and
        /// from any thread.
        /// </summary>
        public void Stop()
        {
            // Interlocked CAS so concurrent Stop()/OnTick races cannot double-run
            // or observe a stale "not stopped" value (CJ-CR-6 F2).
            if (Interlocked.CompareExchange(ref _stopped, 1, 0) != 0) return;
            _timer.Dispose();
        }

        /// <inheritdoc />
        public void Dispose() => Stop();

        private void OnTick(object? state)
        {
            if (Volatile.Read(ref _stopped) != 0) return;

            var elapsed = Environment.TickCount64 - _startedAtMs;
            var remaining = (int)Math.Ceiling((_request.CountdownMs - elapsed) / 1000.0);
            if (remaining < 0) remaining = 0;

            if (remaining != Volatile.Read(ref _remainingSeconds))
            {
                Volatile.Write(ref _remainingSeconds, remaining);
                _marshal(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayText))));
            }

            if (remaining == 0)
            {
                // Interlocked.Exchange so a tick racing Stop()/another tick can
                // never raise the expiry twice (CJ-CR-6 F2).
                if (Interlocked.Exchange(ref _expiredRaised, 1) != 0) return;
                _marshal(() => CountdownExpired?.Invoke(this));
            }
        }
    }
}

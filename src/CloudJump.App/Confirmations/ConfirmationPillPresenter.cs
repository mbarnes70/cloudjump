using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CloudJump.Safety;

namespace CloudJump.App.Confirmations
{
    /// <summary>
    /// Wires ConfirmationGate events to the UI:
    /// - On Requested: create a ConfirmationPillViewModel and add to the pills collection.
    /// - On Resolved: remove the corresponding pill and stop it.
    /// - Provides CancelAllPending for session stop.
    /// All UI collection mutations are marshalled via the provided <c>marshal</c>.
    /// </summary>
    public sealed class ConfirmationPillPresenter
    {
        private readonly ConfirmationGate _gate;
        private readonly ObservableCollection<ConfirmationPillViewModel> _pills;
        private readonly Action<Action> _marshal;
        private readonly Action<string> _log;
        private readonly SafetyConfig _config;

        /// <param name="gate">The gate to subscribe to.</param>
        /// <param name="pills">Observable collection bound to the ItemsControl in XAML.</param>
        /// <param name="config">Safety config — used for the auto-proceed posture on new pills.</param>
        /// <param name="marshal">Runs an action on the UI thread (e.g. DispatcherQueue.TryEnqueue).</param>
        /// <param name="log">Callback for structured log lines (written to StatusLine / BootLog).</param>
        public ConfirmationPillPresenter(
            ConfirmationGate gate,
            ObservableCollection<ConfirmationPillViewModel> pills,
            SafetyConfig config,
            Action<Action> marshal,
            Action<string> log)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
            _pills = pills ?? throw new ArgumentNullException(nameof(pills));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _marshal = marshal ?? throw new ArgumentNullException(nameof(marshal));
            _log = log ?? throw new ArgumentNullException(nameof(log));

            _gate.Requested += OnRequested;
            _gate.Resolved += OnResolved;
        }

        /// <summary>
        /// Deny and forget every pending confirmation. Used when the session stops
        /// so nothing is left in flight that could later proceed.
        /// </summary>
        public void CancelAllPending()
        {
            _log("confirm: cancelling all pending");
            _gate.CancelAllPending();
        }

        private void OnRequested(ConfirmationRequest request)
        {
            var msg = $"confirm requested: {request.ConfirmId} [{request.Category}] {request.Prompt} ({request.CountdownMs} ms)";
            _log(msg);

            var vm = new ConfirmationPillViewModel(
                request,
                autoProceeds: _config.CountdownAutoProceeds,
                resolve: (id, outcome) => _gate.Resolve(id, outcome),
                marshal: _marshal);

            vm.CountdownExpired += OnExpired;

            _marshal(() =>
            {
                _pills.Add(vm);
            });
        }

        private void OnExpired(ConfirmationPillViewModel vm)
        {
            var outcome = vm.AutoProceeds ? ConfirmationOutcome.Allowed : ConfirmationOutcome.Denied;
            _log($"confirm expired: {vm.ConfirmId} → {outcome} (timedOut=true)");
            // Gate's own countdown will also fire Resolved (timedOut=true) idempotently,
            // but we call Resolve to make the intent explicit and keep the VM in sync.
            _gate.Resolve(vm.ConfirmId, outcome);
        }

        private void OnResolved(ConfirmationResult result)
        {
            var msg = $"confirm resolved: {result.Request.ConfirmId} → {result.Outcome} (timedOut={result.TimedOut})";
            _log(msg);

            _marshal(() =>
            {
                var vm = _pills.FirstOrDefault(p => p.ConfirmId == result.Request.ConfirmId);
                if (vm != null)
                {
                    vm.Stop();
                    _pills.Remove(vm);
                }
            });
        }
    }
}

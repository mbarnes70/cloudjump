// CloudJump.App - RealSessionFactory.cs
// Phase 2: Factory for creating real session components (adapter, executor, element provider)
//
// This factory creates the real UI Automation adapter via reflection (since it's internal),
// and uses it to create a RealElementProvider and InputPlanExecutor for the gated input path.
// Used when SessionMode is Background or Drive (with opt-in).

using System;
using CloudJump.Actions;
using CloudJump.Brain.Planner;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.App
{
    /// <summary>
    /// Factory for creating real session components from the frozen projects.
    /// This is only instantiated when SessionMode is Background or Drive (with opt-in).
    /// </summary>
    public sealed class RealSessionFactory
    {
        private readonly IUIAutomationAdapter _adapter;
        private readonly InputService _input;
        private readonly SafetyService _safety;

        /// <summary>
        /// Creates a new RealSessionFactory.
        /// </summary>
        /// <param name="inputService">The gated InputService from SafetyComposition.</param>
        /// <param name="safetyService">The SafetyService for mode and gate state.</param>
        public RealSessionFactory(InputService inputService, SafetyService safetyService)
        {
            _input = inputService ?? throw new ArgumentNullException(nameof(inputService));
            _safety = safetyService ?? throw new ArgumentNullException(nameof(safetyService));
            _adapter = CreateRealAdapter();
        }

        /// <summary>
        /// Creates a RealElementProvider for the given target window.
        /// </summary>
        public RealElementProvider CreateElementProvider(IntPtr targetHwnd)
        {
            return new RealElementProvider(_adapter, () => targetHwnd);
        }

        /// <summary>
        /// Creates an ActionDispatchExecutor that handles scroll/open locally
        /// and delegates other actions to the frozen InputPlanExecutor.
        /// </summary>
        /// <param name="targetHwnd">The target window handle for element resolution.</param>
        public IDryRunExecutor CreateExecutor(IntPtr targetHwnd)
        {
            // Create a snapshot provider that walks the live tree
            IReadOnlyList<UiaNode> CreateSnapshot()
            {
                try
                {
                    var root = _adapter.GetRootElement(targetHwnd);
                    if (root == null) return Array.Empty<UiaNode>();

                    var nodes = new System.Collections.Generic.List<UiaNode>();
                    var visited = new System.Collections.Generic.HashSet<object>();

                    void Walk(IUIElement el, int depth)
                    {
                        var handle = el.NativeHandle;
                        if (!visited.Add(handle) || _adapter.IsPasswordElement(el)) return;
                        if (_adapter.IsOffscreen(el)) return;
                        if (depth > 12 || nodes.Count >= 500) return;

                        nodes.Add(new UiaNode
                        {
                            Index = nodes.Count + 1,
                            Role = _adapter.GetControlTypeName(el),
                            Name = _adapter.GetName(el),
                            AutomationId = _adapter.GetAutomationId(el),
                            RuntimeId = _adapter.GetRuntimeIdAsLong(el),
                            Bounds = _adapter.GetBoundingRectangle(el),
                            IsInteractive = _adapter.HasInteractivePatterns(el)
                        });

                        foreach (var child in _adapter.GetChildren(el))
                        {
                            Walk(child, depth + 1);
                            if (nodes.Count >= 500) break;
                        }
                    }

                    Walk(root, 0);
                    return nodes;
                }
                catch
                {
                    return Array.Empty<UiaNode>();
                }
            }

            // Use reflection to instantiate InputPlanExecutor from CloudJump.Brain
            // (frozen project, can only use not modify). The assembly anchor MUST be
            // a CloudJump.Brain type: anchoring on a CloudJump.Uia type (e.g.
            // UiaTreeExporter) makes GetType return null and throws here — the
            // Background-mode e2e caught exactly that (run 5, 2026-12-26).
            Type? executorType = typeof(CloudJump.Brain.Planner.IDryRunExecutor).Assembly
                .GetType("CloudJump.Brain.Planner.InputPlanExecutor");

            if (executorType == null)
                throw new InvalidOperationException("InputPlanExecutor not found in CloudJump.Brain assembly");

            var innerExecutor = (IDryRunExecutor)Activator.CreateInstance(
                executorType,
                _adapter,
                _input,
                () => targetHwnd,
                (Func<IReadOnlyList<UiaNode>>)CreateSnapshot)!;

            // Wrap with ActionDispatchExecutor to handle scroll/open without unfreezing.
            // FIX CJ-CORE-5: Wire inputService and snapshotProvider to enable drag + coordinate scroll.
            return new ActionDispatchExecutor(
                innerExecutor, _safety, _adapter, () => targetHwnd,
                inputService: _input, snapshotProvider: CreateSnapshot);
        }

        private static IUIAutomationAdapter CreateRealAdapter()
        {
            // RealUIAutomationAdapter is internal, create via reflection
            Type? type = typeof(UiaTreeExporter).Assembly
                .GetType("CloudJump.Uia.RealUIAutomationAdapter", throwOnError: false);

            if (type == null)
                throw new InvalidOperationException(
                    "seam missing: internal RealUIAutomationAdapter not found; expose a public factory in CloudJump.Uia");

            try
            {
                return Activator.CreateInstance(type, nonPublic: true) as IUIAutomationAdapter
                    ?? throw new InvalidOperationException("RealUIAutomationAdapter instantiation failed");
            }
            catch (System.Reflection.TargetInvocationException tie)
            {
                Exception inner = tie.InnerException ?? tie;
                throw new InvalidOperationException(
                    $"RealUIAutomationAdapter constructor failed: [{inner.GetType().Name}] {inner.Message}", inner);
            }
        }

        /// <summary>
        /// Gets the UI Automation adapter (for testing/debugging purposes).
        /// </summary>
        public IUIAutomationAdapter Adapter => _adapter;

        /// <summary>
        /// Gets the gated InputService (for testing/debugging purposes).
        /// </summary>
        public InputService Input => _input;

        /// <summary>
        /// Gets the SafetyService for mode state.
        /// </summary>
        public SafetyService Safety => _safety;

        /// <summary>
        /// Disposes the factory and its held resources.
        /// </summary>
        public void Dispose()
        {
            // The adapter is the root resource; dispose it first
            (_adapter as IDisposable)?.Dispose();
        }
    }
}
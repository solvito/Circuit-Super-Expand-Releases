using System;

namespace CircuitSuperExpand.AI
{
    // No vehicle enters these factories. A car's rejection must not poison shared geometry.
    internal sealed class RouteStages<TMain, TAuxiliary>
    {
        private readonly Lazy<TMain> main;
        private readonly Lazy<TAuxiliary> auxiliary;
        internal RouteStages(Func<TMain> buildMain, Func<TMain, TAuxiliary> buildAuxiliary)
        { main = new Lazy<TMain>(buildMain); auxiliary = new Lazy<TAuxiliary>(() => buildAuxiliary(main.Value)); }
        internal TMain Main { get { return main.Value; } }
        internal TAuxiliary Auxiliary { get { return auxiliary.Value; } }
        internal bool AuxiliaryIsCreated { get { return auxiliary.IsValueCreated; } }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace VisualEQ.EditSystem
{
    // Grid Health's whole-zone cleaning: many grid rewrites as one step for undo and redo. In the
    // buffer every grid is still on its own, so single ones can be reverted from the pending list.
    public sealed class GridRewriteBatchAction : IEditAction
    {
        readonly List<GridRewriteAction> _grids;

        public DateTime Timestamp { get; } = DateTime.UtcNow;
        public string Description => $"Cleaned {_grids.Count} grids";
        public string TargetKey   => "grids:rewrite";

        public GridRewriteBatchAction(IEnumerable<GridRewriteAction> grids) => _grids = grids.ToList();

        public void Apply(Controller controller)  { foreach (var g in _grids) g.Apply(controller); }
        public void Revert(Controller controller) { foreach (var g in Enumerable.Reverse(_grids)) g.Revert(controller); }
    }
}

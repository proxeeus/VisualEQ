using System;
using System.Collections.Generic;
using System.Linq;
using VisualEQ.Database.Models;
using VisualEQ.GridHealth;

namespace VisualEQ.EditSystem
{
    // Replaces all waypoints (and the type) of an existing grid in one go: Grid Health's cleaned
    // route, or the original one again when the user reverts it from the pending list.
    //
    // Works on whole waypoint lists, so it must not be mixed with edits to single waypoints that are
    // still pending: callers check EditBuffer.HasWaypointEdits first. Edits made afterwards are fine,
    // they refer to the new waypoints and are committed after the rewrite.
    public sealed class GridRewriteAction : IEditAction
    {
        readonly List<GridEntry> _from, _to;
        readonly int _fromType, _toType;

        public int GridId { get; }
        public int ZoneId { get; }
        public DateTime Timestamp { get; } = DateTime.UtcNow;

        public string Description => $"Grid {GridId}: {_from.Count} -> {_to.Count} waypoints";
        public string TargetKey   => $"grid:{GridId}:rewrite";

        public GridRewriteAction(int gridId, int zoneId, List<GridEntry> from, int fromType, List<GridEntry> to, int toType)
        {
            GridId = gridId;
            ZoneId = zoneId;
            _from = from.Select(GridCleaner.Copy).ToList();
            _to = to.Select(GridCleaner.Copy).ToList();
            _fromType = fromType;
            _toType = toType;
        }

        public void Apply(Controller controller)  => Replace(controller, _from, _fromType, _to, _toType);
        public void Revert(Controller controller) => Replace(controller, _to, _toType, _from, _fromType);

        void Replace(Controller controller, List<GridEntry> from, int fromType, List<GridEntry> to, int toType)
        {
            SetInScene(controller, GridId, ZoneId, to, toType);

            var buffer = controller.PendingBuffer;
            if (buffer == null) return;
            if (!buffer.GridRewrites.TryGetValue(GridId, out var pending))
                buffer.GridRewrites[GridId] = pending = new GridRewrite
                {
                    GridId = GridId, ZoneId = ZoneId, OriginalType = fromType, Original = from.Select(GridCleaner.Copy).ToList(),
                };
            pending.CurrentType = toType;
            pending.Current = to.Select(GridCleaner.Copy).ToList();
            pending.LastModifiedAt = DateTime.UtcNow;
            // Back to what the database has: nothing left to commit.
            if (pending.CurrentType == pending.OriginalType && Same(pending.Current, pending.Original))
                buffer.GridRewrites.Remove(GridId);
            controller.MarkBufferDirty();
        }

        // Every spawn on the grid holds its own copy of the waypoints, next to the one in ZoneGrids.
        internal static void SetInScene(Controller controller, int gridId, int zoneId, List<GridEntry> waypoints, int type)
        {
            GridActionHelpers.MutateEveryGrid(controller, gridId, zoneId, g => g.Type = type);
            foreach (var zg in controller.ZoneGrids)
                if (zg.Grid != null && zg.Grid.Id == gridId) Fill(zg.Waypoints, waypoints);
            foreach (var sp in controller.SpawnManager.SpawnPoints)
                if (sp.Record.Spawn.PathGrid == gridId) Fill(sp.Record.Waypoints, waypoints);

            var selected = controller.Engine.WaypointEditor.Selected;
            if (selected.HasValue && selected.Value.GridId == gridId) controller.Engine.WaypointEditor.ClearSelection();
        }

        static void Fill(List<GridEntry> target, List<GridEntry> waypoints)
        {
            target.Clear();
            target.AddRange(waypoints.Select(GridCleaner.Copy));
        }

        static bool Same(List<GridEntry> a, List<GridEntry> b) =>
            a.Count == b.Count && a.Zip(b, (x, y) => (x, y)).All(p => GridRewriteCommitter.Same(p.x, p.y));
    }
}

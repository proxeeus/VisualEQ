using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;

namespace VisualEQ.GridHealth
{
    // What cleaning a whole zone would do. Ready grids can be staged together, unseen; the others
    // are better compared with their old route first.
    public sealed class ZoneCleaning
    {
        public List<GridCleaning> Ready = new List<GridCleaning>();
        public List<GridCleaning> Look = new List<GridCleaning>();
        public int Failed;
    }

    public static class ZoneCleaner
    {
        // `waypoints` has the grids to clean by id. Without a collision mesh the walls can't be
        // checked, so don't call it then.
        public static ZoneCleaning Plan(IEnumerable<GridReport> reports, IReadOnlyDictionary<int, List<GridEntry>> waypoints,
            Func<Vector3, Vector3, bool> clear)
        {
            var plans = reports
                .Where(r => (r.Status == GridStatus.Recording || r.Status == GridStatus.Thinnable) && waypoints.ContainsKey(r.Id))
                .AsParallel()
                .Select(r =>
                {
                    // One grid that can't be worked out must not hold up the rest of the zone.
                    try { return GridCleaner.Plan(r, waypoints[r.Id], clear); }
                    catch (Exception e) { Console.WriteLine($"[GridHealth] grid {r.Id}: {e}"); return null; }
                })
                .ToList();

            var zone = new ZoneCleaning { Failed = plans.Count(p => p == null) };
            foreach (var p in plans.Where(p => p != null && p.Saves)
                         .OrderByDescending(p => p.Before.Count - p.After.Count).ThenBy(p => p.GridId))
                (p.NeedsLook ? zone.Look : zone.Ready).Add(p);
            return zone;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;

namespace VisualEQ.GridHealth
{
    // Takes an NPC off stretches where the server finds no way and it would go straight through
    // whatever is in between, by leaving out the waypoints that lead there. Two kinds are worth it:
    // a short dip, such as into a canal next to a walkway and back, and a gap in a recorded walk,
    // where the NPC "jumps" to a place that it also visits properly at another time.
    //
    // Only a proposal, like GridCleaner's. The other waypoints keep their numbers; the server goes by
    // their order, so gaps don't matter.
    public static class RouteFixer
    {
        // Leaving out this many waypoints is worth one stretch without a way less. A dip has two such
        // stretches, so longer visits stay: they are as much part of the route as the rest.
        const int Worth = 3;
        const int MaxSkip = 2 * Worth;
        // The way that replaces a dip may be this much longer than the old one. Without a limit the NPC
        // could end up walking around half the zone.
        const float LongerBy = 60f;

        // Two stops this close together are the same place.
        const float SamePlace = 5f;

        // Only grids no script has anything to do with, and that need no cleaning first.
        public static bool Allows(GridReport grid) => grid.Status == GridStatus.Clean && !grid.QuestUse && !grid.Boat;

        // `walk` gives the length of the way from one waypoint to the next, or null when there is none.
        public static GridCleaning Plan(GridReport report, List<GridEntry> waypoints, Func<Vector3, Vector3, float?> walk)
        {
            if (!Allows(report)) throw new InvalidOperationException($"The waypoints of grid {report.Id} have to stay.");
            var before = waypoints.OrderBy(w => w.Number).ToList();
            var type = report.Type.Value;
            var after = Shorten(before, type, walk).Select(i => GridCleaner.Copy(before[i])).ToList();
            return new GridCleaning { GridId = report.Id, FromType = type, ToType = type, Before = before, After = after };
        }

        // The waypoints to keep, as indexes.
        static List<int> Shorten(List<GridEntry> waypoints, int type, Func<Vector3, Vector3, float?> walk)
        {
            var count = waypoints.Count;
            var all = Enumerable.Range(0, count).ToList();
            var points = waypoints.Select(w => new Vector3(w.X, w.Y, w.Z)).ToList();
            var known = new Dictionary<(int, int), float?>();
            float? Walk(int a, int b) => known.TryGetValue((a, b), out var d) ? d : known[(a, b)] = walk(points[a], points[b]);

            var circular = type == GridHealthAnalyzer.Circular;
            if (count < 4 || !GridHealthAnalyzer.WalksInOrder(type)) return all;

            // A loop can begin anywhere, so its first waypoint can be part of a dip as well. The other
            // routes keep both ends.
            var spare = new HashSet<int>(StopsMadeElsewhere());
            var starts = circular ? Math.Min(count, MaxSkip + 1) : 1;
            var best = all;
            var bestCost = float.MaxValue;
            for (var start = 0; start < starts; start++)
            {
                var order = all.Select(i => (start + i) % count).ToList();
                if (circular) order.Add(start);
                var kept = Cheapest(order, out var cost);
                if (circular) kept.RemoveAt(kept.Count - 1);
                if (cost >= bestCost || kept.Count < 3) continue;
                bestCost = cost;
                best = kept.OrderBy(i => i).ToList();
            }
            return best;

            // A stop at the end of a stretch without a way can go if the NPC also stops at that place
            // on a part of the route that has a way. Those other stops always stay.
            IEnumerable<int> StopsMadeElsewhere()
            {
                var cut = new HashSet<int>(GridHealthAnalyzer.Links(type, count)
                    .Where(l => Walk(l.From, l.To) == null).SelectMany(l => new[] { l.From, l.To }));
                var stops = all.Where(i => waypoints[i].Pause != 0 && waypoints[i].Centerpoint == 0).ToList();
                return stops.Where(i => cut.Contains(i) &&
                    stops.Any(o => !cut.Contains(o) && Vector3.Distance(points[i], points[o]) <= SamePlace));
            }

            List<int> Cheapest(List<int> order, out float total)
            {
                var cost = new float[order.Count];
                var from = new int[order.Count];
                for (var to = 1; to < order.Count; to++)
                {
                    var direct = Walk(order[to - 1], order[to]);
                    cost[to] = cost[to - 1] + (direct == null ? Worth : 0);
                    from[to] = to - 1;

                    var lost = direct == null;
                    var length = Vector3.Distance(points[order[to - 1]], points[order[to]]);
                    for (var a = to - 2; a >= 0 && to - a - 1 <= MaxSkip; a--)
                    {
                        var skipped = waypoints[order[a + 1]];
                        if ((skipped.Pause != 0 || skipped.Centerpoint != 0) && !spare.Contains(order[a + 1])) break;
                        lost |= Walk(order[a], order[a + 1]) == null;
                        length += Vector3.Distance(points[order[a]], points[order[a + 1]]);
                        if (!lost || cost[a] + to - a - 1 >= cost[to]) continue;
                        if (!(Walk(order[a], order[to]) is float way) || way > length + LongerBy) continue;
                        // Patrols come back the same way.
                        if (type == GridHealthAnalyzer.Patrol && Walk(order[to], order[a]) == null) continue;
                        cost[to] = cost[a] + to - a - 1;
                        from[to] = a;
                    }
                }
                total = cost[order.Count - 1];
                var kept = new List<int>();
                for (var i = order.Count - 1; ; i = from[i])
                {
                    kept.Add(order[i]);
                    if (i == 0) break;
                }
                kept.Reverse();
                return kept;
            }
        }
    }
}

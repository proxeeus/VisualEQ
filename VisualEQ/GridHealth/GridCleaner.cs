using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;

namespace VisualEQ.GridHealth
{
    // What cleaning would make of one grid. Only a proposal: nothing is changed until it's staged.
    public sealed class GridCleaning
    {
        public int GridId;
        public int FromType, ToType;
        public List<GridEntry> Before, After;
        public float Drift;                                     // farthest an old waypoint is from the new route
        public List<(int From, int To)> Blocked = new List<(int, int)>();   // indices into After
        public int PausesDropped;                               // paused there now and then, but mostly walked past

        public bool Recording;                                  // rebuilt from a recording, not just thinned
        public bool FewLaps;                                    // from GridReport: the rebuild changes the order more

        public bool Saves => After.Count < Before.Count;
        public bool Strays => Drift > GridHealthAnalyzer.MaxDrift;
        // Thinning never adds a line through a wall: a blocked one was in the old route already.
        public bool NeedsLook => Strays || FewLaps || (Recording && Blocked.Count > 0);

        // Pairs of waypoints the NPC walks between, the way back to the first one included.
        public IEnumerable<(int From, int To)> Legs() => LegsOf(After.Count, ToType);

        internal static IEnumerable<(int From, int To)> LegsOf(int count, int type)
        {
            for (var i = 0; i + 1 < count; i++) yield return (i, i + 1);
            if (type == GridHealthAnalyzer.Circular && count > 2) yield return (count - 1, 0);
        }
    }

    // Works out the cleaned version of a recorded or thinnable grid. No GL and no DB; `clear` tells
    // whether the straight line between two places is free of walls.
    public static class GridCleaner
    {
        // From loose to tight. A closer look at the recording often leads around the corner that a
        // looser one cuts.
        static readonly float[] Details = { 1f, 0.6f, 0.3f };
        // A place gets a pause when the recording paused there in at least this share of its visits.
        const float PauseShare = 0.5f;

        public static GridCleaning Plan(GridReport report, List<GridEntry> waypoints, Func<Vector3, Vector3, bool> clear)
        {
            if (report.Boat || report.Status != GridStatus.Recording && report.Status != GridStatus.Thinnable)
                throw new InvalidOperationException($"The waypoints of grid {report.Id} have to stay.");
            var before = waypoints.OrderBy(w => w.Number).ToList();
            var points = before.Select(At).ToList();
            var type = report.Type ?? GridHealthAnalyzer.Patrol;
            var keep = new HashSet<int>(Enumerable.Range(0, before.Count)
                .Where(i => before[i].Pause != 0 || before[i].Centerpoint != 0));

            var plan = report.Status == GridStatus.Recording
                ? FromRecording(before, points, keep, type, clear)
                : FromThinning(before, points, keep, type, clear);
            plan.GridId = report.Id;
            plan.Recording = report.Status == GridStatus.Recording;
            plan.FewLaps = plan.Recording && report.FewLaps;
            plan.FromType = type;
            plan.Before = before;
            for (var i = 0; i < plan.After.Count; i++) plan.After[i].Number = before[0].Number + i;

            foreach (var (a, b) in plan.Legs())
                if (!clear(At(plan.After[a]), At(plan.After[b]))) plan.Blocked.Add((a, b));
            foreach (var p in points)
                plan.Drift = Math.Max(plan.Drift, plan.After.Count == 1
                    ? Vector3.Distance(p, At(plan.After[0]))
                    : plan.Legs().Min(l => GridRoute.DistanceToSegment(p, At(plan.After[l.From]), At(plan.After[l.To]))));
            return plan;
        }

        static GridCleaning FromThinning(List<GridEntry> before, List<Vector3> points, HashSet<int> keep, int type,
            Func<Vector3, Vector3, bool> clear) => new GridCleaning
        {
            ToType = type,
            After = GridRoute.Thin(points, keep, GridHealthAnalyzer.ThinTolerance, clear).Select(i => Copy(before[i])).ToList(),
        };

        static GridCleaning FromRecording(List<GridEntry> before, List<Vector3> points, HashSet<int> keep, int type,
            Func<Vector3, Vector3, bool> clear)
        {
            var route = BestRoute(points, keep, type == GridHealthAnalyzer.Circular, clear, out var detail);
            return FromRoute(before, points, route, type, GridRoute.MergeRadius * detail, clear);
        }

        // The loosest route with the fewest stretches through a wall.
        internal static GridRoute BestRoute(List<Vector3> points, HashSet<int> keep, bool circular,
            Func<Vector3, Vector3, bool> clear, out float bestDetail)
        {
            GridRoute best = null;
            bestDetail = Details[0];
            var fewest = int.MaxValue;
            foreach (var detail in Details)
            {
                var route = GridRoute.Recover(points, keep, circular, detail, clear);
                var blocked = route.Legs.Count(l => !clear(route.Places[l.A], route.Places[l.B]));
                if (blocked >= fewest) continue;
                fewest = blocked;
                best = route;
                bestDetail = detail;
                if (blocked == 0) break;
            }
            return best;
        }

        static GridCleaning FromRoute(List<GridEntry> before, List<Vector3> points, GridRoute route, int type, float radius,
            Func<Vector3, Vector3, bool> clear)
        {
            var plan = new GridCleaning
            {
                ToType = route.Shape == RouteShape.Point ? type
                    : route.Shape == RouteShape.Line ? GridHealthAnalyzer.Patrol : GridHealthAnalyzer.Circular,
            };
            var places = route.Places.Select(p => PlaceAt(p, before, points, radius, plan)).ToList();
            // Where the tour goes straight through a crossing it needs no waypoint.
            var tour = route.Tour.Select(i => places[i]).ToList();
            var paused = Enumerable.Range(0, tour.Count).Where(i => tour[i].Pause > 0);
            plan.After = GridRoute.Thin(tour.Select(At).ToList(), paused, GridHealthAnalyzer.ThinTolerance, clear)
                .Select(i => Copy(tour[i])).ToList();
            return plan;
        }

        static GridEntry PlaceAt(Vector3 place, List<GridEntry> before, List<Vector3> points, float radius, GridCleaning plan)
        {
            var visits = 0;
            var pauses = new List<GridEntry>();
            var inside = false;
            var paused = false;
            for (var i = 0; i < points.Count; i++)
            {
                // Between two waypoints the NPC may pass the place without having one there.
                var passes = GridRoute.DistanceToSegment(place, points[Math.Max(i - 1, 0)], points[i]) <= radius;
                if (passes && !inside) { visits++; paused = false; }
                inside = passes && Vector3.Distance(place, points[i]) <= radius;
                if (!inside || paused || before[i].Pause <= 0) continue;
                paused = true;
                pauses.Add(before[i]);
            }

            var result = new GridEntry { GridId = before[0].GridId, X = place.X, Y = place.Y, Z = place.Z, Heading = -1 };
            if (pauses.Count == 0) return result;
            if (pauses.Count < visits * PauseShare) { plan.PausesDropped++; return result; }
            // The pause seen most often, with the heading that goes with it.
            var usual = pauses.GroupBy(p => (p.Pause, p.Heading)).OrderByDescending(g => g.Count()).First().Key;
            result.Pause = usual.Pause;
            result.Heading = usual.Heading;
            return result;
        }

        static Vector3 At(GridEntry w) => new Vector3(w.X, w.Y, w.Z);

        public static GridEntry Copy(GridEntry w) => new GridEntry
        {
            GridId = w.GridId, Number = w.Number, X = w.X, Y = w.Y, Z = w.Z,
            Heading = w.Heading, Pause = w.Pause, Centerpoint = w.Centerpoint,
        };
    }
}

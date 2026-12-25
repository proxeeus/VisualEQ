using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace VisualEQ.GridHealth
{
    public enum RouteShape { Point, Line, Loop, Branching }

    // The route behind a path grid: the distinct places an NPC goes through and the legs between
    // them. Many grids are recordings of an NPC walking the same route for hours, so 700 waypoints
    // can come down to a line between a handful of places.
    //
    // Works on DB coordinates; nothing here reads or changes the grid itself.
    public sealed class GridRoute
    {
        // Waypoints closer than this to the straight line between their neighbours count as "on the line".
        public const float RecoverTolerance = 3f;
        // Visits closer together than this are the same place.
        public const float MergeRadius = 5f;

        public List<Vector3> Places { get; private set; }
        public List<(int A, int B)> Legs { get; private set; }
        public RouteShape Shape { get; private set; }
        // How far the farthest original waypoint is from the recovered route.
        public float Drift { get; private set; }

        // Waypoints a patrol (line), a circular grid (loop) or a tour along every branch would need.
        public int TourLength => Shape == RouteShape.Branching ? 2 * (Places.Count - 1) + 1 : Places.Count;

        // Indices of the waypoints that remain when those on a straight line are dropped. The first
        // and last waypoint and everything in `keep` always stay.
        public static List<int> Thin(IReadOnlyList<Vector3> points, IEnumerable<int> keep, float tolerance)
        {
            if (points.Count < 3) return Enumerable.Range(0, points.Count).ToList();

            var kept = new SortedSet<int>(keep) { 0, points.Count - 1 };
            var anchors = kept.ToList();
            var todo = new Stack<(int From, int To)>();
            for (var i = 0; i + 1 < anchors.Count; i++) todo.Push((anchors[i], anchors[i + 1]));

            while (todo.Count > 0)
            {
                var (from, to) = todo.Pop();
                var worst = -1;
                var worstDistance = tolerance;
                for (var i = from + 1; i < to; i++)
                {
                    var d = DistanceToSegment(points[i], points[from], points[to]);
                    if (d > worstDistance) { worstDistance = d; worst = i; }
                }
                if (worst < 0) continue;
                kept.Add(worst);
                todo.Push((from, worst));
                todo.Push((worst, to));
            }
            return kept.ToList();
        }

        // `keep` holds the waypoints that must stay places of their own accord: pauses and centerpoints.
        public static GridRoute Recover(IReadOnlyList<Vector3> points, ISet<int> keep, bool circular)
        {
            var turns = Thin(points, keep, RecoverTolerance);

            // Places are centred on the pause points first, so those keep their exact position.
            var places = new List<Vector3>();
            foreach (var i in turns.OrderBy(i => keep.Contains(i) ? 0 : 1))
                if (Nearest(places, points[i]).Distance > MergeRadius)
                    places.Add(points[i]);

            var visits = turns.Select(i => Nearest(places, points[i]).Index).ToList();
            if (circular) visits.Add(visits[0]);

            var legs = SplitLegs(places, visits);
            var route = new GridRoute { Places = places, Legs = legs, Shape = ShapeOf(places.Count, legs) };
            foreach (var p in points)
            {
                var nearest = legs.Count == 0
                    ? Nearest(places, p).Distance
                    : legs.Min(l => DistanceToSegment(p, places[l.A], places[l.B]));
                route.Drift = Math.Max(route.Drift, nearest);
            }
            return route;
        }

        // Turns the visits into legs. A leg that passes another place is cut there: one lap may go
        // straight through a crossing where another lap turns.
        static List<(int A, int B)> SplitLegs(List<Vector3> places, List<int> visits)
        {
            var legs = new HashSet<(int A, int B)>();
            var seen = new HashSet<(int A, int B)>();
            var todo = new Stack<(int A, int B)>();

            void Add(int a, int b)
            {
                if (a == b) return;
                var leg = (Math.Min(a, b), Math.Max(a, b));
                if (seen.Add(leg)) todo.Push(leg);
            }

            for (var i = 0; i + 1 < visits.Count; i++) Add(visits[i], visits[i + 1]);

            while (todo.Count > 0)
            {
                var leg = todo.Pop();
                var a = places[leg.A];
                var b = places[leg.B];
                var length = Vector3.Distance(a, b);
                var via = -1;
                var viaDistance = float.MaxValue;
                for (var i = 0; i < places.Count; i++)
                {
                    if (i == leg.A || i == leg.B) continue;
                    var fromA = Vector3.Distance(a, places[i]);
                    // Both halves have to be shorter than the leg, or cutting would never end.
                    if (fromA >= length || Vector3.Distance(places[i], b) >= length || fromA >= viaDistance) continue;
                    if (DistanceToSegment(places[i], a, b) > MergeRadius) continue;
                    via = i;
                    viaDistance = fromA;
                }
                if (via < 0) { legs.Add(leg); continue; }
                Add(leg.A, via);
                Add(via, leg.B);
            }
            return legs.ToList();
        }

        static RouteShape ShapeOf(int places, List<(int A, int B)> legs)
        {
            if (legs.Count == 0) return RouteShape.Point;
            var ends = new int[places];
            foreach (var (a, b) in legs) { ends[a]++; ends[b]++; }
            if (ends.Any(n => n > 2)) return RouteShape.Branching;
            return ends.Any(n => n == 1) ? RouteShape.Line : RouteShape.Loop;
        }

        static (int Index, float Distance) Nearest(List<Vector3> places, Vector3 p)
        {
            var best = (Index: -1, Distance: float.MaxValue);
            for (var i = 0; i < places.Count; i++)
            {
                var d = Vector3.Distance(places[i], p);
                if (d < best.Distance) best = (i, d);
            }
            return best;
        }

        static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            var lengthSquared = ab.LengthSquared();
            var t = lengthSquared == 0 ? 0 : Math.Clamp(Vector3.Dot(p - a, ab) / lengthSquared, 0f, 1f);
            return Vector3.Distance(p, a + ab * t);
        }
    }
}

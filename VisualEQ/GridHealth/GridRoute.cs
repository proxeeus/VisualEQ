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

        // One lap over every leg, as indices into Places. A line is listed once, end to end, and walked
        // there and back; the other shapes return from the last place to the first.
        public List<int> Tour { get; private set; }

        // Indices of the waypoints that remain when those on a straight line are dropped. The first
        // and last waypoint and everything in `keep` always stay. With `clear`, waypoints also stay
        // where the straight line would run into a wall.
        public static List<int> Thin(IReadOnlyList<Vector3> points, IEnumerable<int> keep, float tolerance,
            Func<Vector3, Vector3, bool> clear = null)
        {
            if (points.Count < 3) return Enumerable.Range(0, points.Count).ToList();

            var kept = new SortedSet<int>(keep) { 0, points.Count - 1 };
            var anchors = kept.ToList();
            var todo = new Stack<(int From, int To)>();
            for (var i = 0; i + 1 < anchors.Count; i++) todo.Push((anchors[i], anchors[i + 1]));

            while (todo.Count > 0)
            {
                var (from, to) = todo.Pop();
                if (to - from < 2) continue;
                var worst = (from + to) / 2;
                var worstDistance = 0f;
                for (var i = from + 1; i < to; i++)
                {
                    var d = DistanceToSegment(points[i], points[from], points[to]);
                    if (d > worstDistance) { worstDistance = d; worst = i; }
                }
                if (worstDistance <= tolerance && (clear == null || clear(points[from], points[to]))) continue;
                kept.Add(worst);
                todo.Push((from, worst));
                todo.Push((worst, to));
            }
            return kept.ToList();
        }

        // `keep` holds the waypoints that must stay places of their own accord: pauses and centerpoints.
        // `detail` below 1 follows the recording more closely, at the cost of more places.
        public static GridRoute Recover(IReadOnlyList<Vector3> points, ISet<int> keep, bool circular,
            float detail = 1f, Func<Vector3, Vector3, bool> clear = null)
        {
            var mergeRadius = MergeRadius * detail;
            var turns = Thin(points, keep, RecoverTolerance * detail, clear);

            // Places are centred on the pause points first, so those keep their exact position.
            var places = new List<Vector3>();
            foreach (var i in turns.OrderBy(i => keep.Contains(i) ? 0 : 1))
                if (Nearest(places, points[i]).Distance > mergeRadius)
                    places.Add(points[i]);

            var visits = turns.Select(i => Nearest(places, points[i]).Index).ToList();
            if (circular) visits.Add(visits[0]);

            var legs = SplitLegs(places, visits, mergeRadius);
            var route = new GridRoute { Places = places, Legs = legs, Shape = ShapeOf(places.Count, legs) };
            route.Tour = TourOf(route, visits);
            return route;
        }

        // Turns the visits into legs. A leg that passes another place is cut there: one lap may go
        // straight through a crossing where another lap turns.
        static List<(int A, int B)> SplitLegs(List<Vector3> places, List<int> visits, float mergeRadius)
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
                    if (DistanceToSegment(places[i], a, b) > mergeRadius) continue;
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

        static List<int> TourOf(GridRoute route, List<int> visits)
        {
            var count = route.Places.Count;
            if (route.Legs.Count == 0) return new List<int> { visits[0] };

            var next = new List<int>[count];
            for (var i = 0; i < count; i++) next[i] = new List<int>();
            foreach (var (a, b) in route.Legs) { next[a].Add(b); next[b].Add(a); }

            // Breadth-first from where the recording starts: the way back and the walking order.
            var start = visits[0];
            var parent = Enumerable.Repeat(-1, count).ToArray();
            var steps = new int[count];
            var order = new List<int> { start };
            parent[start] = start;
            for (var i = 0; i < order.Count; i++)
                foreach (var n in next[order[i]])
                    if (parent[n] < 0) { parent[n] = order[i]; steps[n] = steps[order[i]] + 1; order.Add(n); }

            // A patrol has to begin at an end: the one closest to the recording's start.
            if (route.Shape == RouteShape.Line) start = order.Where(p => next[p].Count == 1).OrderBy(p => steps[p]).First();
            else
                // Walking a leg twice where needed makes a round trip over all of them possible: every
                // place then has as many ways out as in.
                for (var i = order.Count - 1; i > 0; i--)
                    if (next[order[i]].Count % 2 == 1)
                    {
                        next[order[i]].Add(parent[order[i]]);
                        next[parent[order[i]]].Add(order[i]);
                    }

            // Round trip over all legs (Hierholzer). For a line this simply runs to the other end.
            var tour = new List<int>();
            var stack = new Stack<int>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var here = stack.Peek();
                if (next[here].Count == 0) { tour.Add(stack.Pop()); continue; }
                var to = next[here][0];
                next[here].RemoveAt(0);
                next[to].Remove(here);
                stack.Push(to);
            }

            // The tour comes out back to front. Turn it round unless the recording mostly ran that way.
            if (route.Shape == RouteShape.Line) { tour.Reverse(); return tour; }
            var walked = new Dictionary<(int, int), int>();
            for (var i = 0; i + 1 < visits.Count; i++)
                walked[(visits[i], visits[i + 1])] = walked.GetValueOrDefault((visits[i], visits[i + 1])) + 1;
            var forward = 0;
            for (var i = 0; i + 1 < tour.Count; i++)
                forward += walked.GetValueOrDefault((tour[i], tour[i + 1])) - walked.GetValueOrDefault((tour[i + 1], tour[i]));
            if (forward < 0) tour.Reverse();
            tour.RemoveAt(tour.Count - 1);      // same place as the first
            return tour;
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

        public static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            var lengthSquared = ab.LengthSquared();
            var t = lengthSquared == 0 ? 0 : Math.Clamp(Vector3.Dot(p - a, ab) / lengthSquared, 0f, 1f);
            return Vector3.Distance(p, a + ab * t);
        }
    }
}

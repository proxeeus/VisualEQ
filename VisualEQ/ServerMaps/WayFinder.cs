using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CollisionManager;
using VisualEQ.GridHealth;

namespace VisualEQ.ServerMaps
{
    // How an NPC gets from one waypoint to the next. DB coordinates.
    public sealed class NpcPath
    {
        public List<Vector3> Points;
        // The server found no way from this point on: the NPC goes straight to the last one, through
        // whatever is in between. -1 when it can walk the whole way.
        public int LostAt = -1;
    }

    // Why the server finds no way between two waypoints.
    public enum NoWay
    {
        Fine,           // it does
        StartOff,       // a waypoint has no walkable ground near it
        EndOff,
        BothOff,
        Apart,          // both do, but nothing connects them, or only a way too long for the server
    }

    // Finds the ways of one zone's NPCs on the server's maps. Not thread-safe: each thread needs its own.
    public sealed class WayFinder
    {
        const float Lift = 3f;              // above the floor, about where waypoints are
        const float Step = 15f;             // longest line before the floor is looked up again
        const float FlatEnough = 0.5f;

        readonly NavMesh _nav;
        readonly WaterMap _water;           // null without one: then only swimmers are off
        readonly CollisionHelper _collider;

        public WayFinder(NavMesh nav, WaterMap water, CollisionHelper collider)
        {
            _nav = nav;
            _water = water;
            _collider = collider;
        }

        public List<float> HeightsAt(float x, float y) => _nav.HeightsAt(x, y);

        public NoWay Check(Vector3 from, Vector3 to)
        {
            if (Swims(from, to)) return NoWay.Fine;
            if (_nav.FindPath(from, to, out var complete) != null && complete) return NoWay.Fine;
            var start = _nav.IsNear(from);
            var end = _nav.IsNear(to);
            return start && end ? NoWay.Apart : start ? NoWay.EndOff : end ? NoWay.StartOff : NoWay.BothOff;
        }

        // For questions about many places at once: the polygon a place belongs to, and those connected to it.
        public long PolyAt(Vector3 p) => _nav.PolyAt(p);
        public HashSet<long> ConnectedTo(long poly) => _nav.ConnectedTo(poly);

        // Where the server puts an NPC that comes from the height `z`: on the nearest floor below, or if there
        // is none on the nearest above (Map::FindBestZ). Null where the zone has no ground.
        public float? GroundAt(float x, float y, float z)
        {
            if (_collider == null) return null;
            var down = new Vector3(0, 0, -1);
            var below = _collider.FindIntersection(new Vector3(y, x, z + 1), down);
            if (below != null) return below.Value.Item2.Z;

            // Triangles only stop rays on their front, so look for the lowest one from above.
            float? lowest = null;
            var from = Highest;
            for (var i = 0; i < 30; i++)
            {
                var hit = _collider.FindIntersection(new Vector3(y, x, from), down);
                if (hit == null || hit.Value.Item2.Z < z) break;
                lowest = hit.Value.Item2.Z;
                from = hit.Value.Item2.Z - 0.5f;
            }
            return lowest;
        }
        const float Highest = 20000f;

        // How far an NPC walks to get there; null when there is no way.
        public float? Length(Vector3 from, Vector3 to)
        {
            var path = Find(from, to);
            if (path.LostAt >= 0) return null;
            var length = 0f;
            for (var i = 0; i + 1 < path.Points.Count; i++) length += Vector3.Distance(path.Points[i], path.Points[i + 1]);
            return length;
        }

        public NpcPath Find(Vector3 from, Vector3 to)
        {
            if (Swims(from, to)) return new NpcPath { Points = new List<Vector3> { from, to } };

            var way = _nav.FindPath(from, to, out var complete);
            if (way == null) return new NpcPath { Points = new List<Vector3> { from, to }, LostAt = 0 };

            way = OnFloor(way);
            way[0] = from;
            if (complete && way.Count > 1) way[way.Count - 1] = to;
            else way.Add(to);
            var walked = complete ? way : way.GetRange(0, way.Count - 1);
            var points = GridRoute.Thin(walked, new int[0], FlatEnough).Select(i => walked[i]).ToList();
            if (complete) return new NpcPath { Points = points };
            points.Add(to);
            return new NpcPath { Points = points, LostAt = points.Count - 2 };
        }

        // In water with nothing in between, NPCs swim straight.
        bool Swims(Vector3 from, Vector3 to) =>
            _water != null && _water.InLiquid(from) && _water.InLiquid(to) && Sees(from, to);

        // The mesh is a little off the real floor, and its corners can be far apart on a slope.
        List<Vector3> OnFloor(List<Vector3> way)
        {
            var points = new List<Vector3>();
            for (var i = 0; i < way.Count; i++)
            {
                var steps = i == 0 ? 1 : Math.Max(1, (int)Math.Ceiling(Vector3.Distance(way[i - 1], way[i]) / Step));
                for (var s = 1; s <= steps; s++)
                {
                    var p = i == 0 ? way[0] : Vector3.Lerp(way[i - 1], way[i], s / (float)steps);
                    p.Z = (FloorAt(p) ?? p.Z) + Lift;
                    points.Add(p);
                }
            }
            return points;
        }

        // The collision geometry has X and Y swapped.
        float? FloorAt(Vector3 p)
        {
            var hit = _collider?.FindIntersection(new Vector3(p.Y, p.X, p.Z + 5f), new Vector3(0, 0, -1));
            if (hit == null || Math.Abs(hit.Value.Item2.Z - p.Z) > 8f) return null;
            return hit.Value.Item2.Z;
        }

        public bool InLiquid(Vector3 p) => _water != null && _water.InLiquid(p);

        // Whether nothing of the zone is in between.
        public bool Sees(Vector3 from, Vector3 to)
        {
            if (_collider == null) return true;
            var a = new Vector3(from.Y, from.X, from.Z);
            var b = new Vector3(to.Y, to.X, to.Z);
            var length = Vector3.Distance(a, b);
            if (length < 0.01f) return true;

            // Triangles only stop rays on their front, so look from both ends.
            bool Hit(Vector3 x, Vector3 y)
            {
                var hit = _collider.FindIntersection(x, (y - x) / length);
                return hit != null && Vector3.Distance(x, hit.Value.Item2) < length;
            }
            return !Hit(a, b) && !Hit(b, a);
        }
    }
}

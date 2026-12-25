using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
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

    // The ways NPCs of one zone take between their waypoints, worked out from the server's own maps.
    // Main thread only, apart from loading the maps.
    public sealed class NpcPaths
    {
        const float Lift = 3f;              // above the floor, about where waypoints are
        const float Step = 15f;             // longest line before the floor is looked up again
        const float FlatEnough = 0.5f;
        const int MaxCached = 20000;
        const double FrameBudgetMs = 6;

        public readonly string Zone;
        public string Error { get; private set; }

        readonly Task _loading;
        NavMesh _nav;
        WaterMap _water;

        readonly Dictionary<(Vector3, Vector3), NpcPath> _known = new Dictionary<(Vector3, Vector3), NpcPath>();
        readonly Stopwatch _spent = new Stopwatch();
        CollisionHelper _collider;

        // The maps folder is next to the quests folder, on the server as well as here.
        public NpcPaths(string zone, string questsPath)
        {
            Zone = zone;
            var maps = string.IsNullOrWhiteSpace(questsPath) ? null
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(questsPath).TrimEnd('/', '\\')) ?? "", "maps");
            _loading = Task.Run(() => Load(maps));
        }

        void Load(string maps)
        {
            var nav = maps == null ? null : Path.Combine(maps, "nav", Zone + ".nav");
            if (nav == null || !File.Exists(nav))
            {
                Error = nav == null ? "the quests folder isn't set in the main menu" : $"{nav} doesn't exist";
                return;
            }
            try { _nav = new NavMesh(nav); }
            catch (Exception e) { Error = e.Message; Console.WriteLine($"[NpcPaths] {e}"); return; }

            // Without it only swimmers are off.
            var water = Path.Combine(maps, "water", Zone + ".wtr");
            try { if (File.Exists(water)) _water = new WaterMap(water); }
            catch (Exception e) { Console.WriteLine($"[NpcPaths] {e}"); }
        }

        public bool Loading => !_loading.IsCompleted;
        public bool Ready => _loading.IsCompleted && _nav != null;

        public void BeginFrame(CollisionHelper collider)
        {
            _spent.Reset();
            if (_collider == collider) return;
            _collider = collider;
            _known.Clear();
        }

        // Null while the maps are loading, without maps, or when this frame has no time left for it:
        // a recording has hundreds of ways to find. Ask again next frame.
        public NpcPath Find(Vector3 from, Vector3 to)
        {
            if (!Ready) return null;
            if (_known.TryGetValue((from, to), out var path)) return path;
            if (_spent.Elapsed.TotalMilliseconds > FrameBudgetMs) return null;

            _spent.Start();
            path = Work(from, to);
            _spent.Stop();
            if (_known.Count >= MaxCached) _known.Clear();
            _known[(from, to)] = path;
            return path;
        }

        NpcPath Work(Vector3 from, Vector3 to)
        {
            // In water with nothing in between, NPCs swim straight.
            if (_water != null && _water.InLiquid(from) && _water.InLiquid(to) && Sees(from, to))
                return new NpcPath { Points = new List<Vector3> { from, to } };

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

        bool Sees(Vector3 from, Vector3 to)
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

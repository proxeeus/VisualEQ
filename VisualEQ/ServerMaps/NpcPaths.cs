using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using CollisionManager;

namespace VisualEQ.ServerMaps
{
    // The ways NPCs of one zone take between their waypoints, worked out from the server's own maps.
    // Main thread only, apart from loading the maps.
    public sealed class NpcPaths
    {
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
        WayFinder _finder;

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
            _finder = null;
            _known.Clear();
        }

        // For a background thread; null until the maps are loaded.
        public WayFinder NewFinder(CollisionHelper collider) =>
            Ready ? new WayFinder(_nav.Another(), _water, collider) : null;

        // Null while the maps are loading, without maps, or when this frame has no time left for it:
        // a recording has hundreds of ways to find. Ask again next frame.
        public NpcPath Find(Vector3 from, Vector3 to)
        {
            if (!Ready) return null;
            if (_known.TryGetValue((from, to), out var path)) return path;
            if (_spent.Elapsed.TotalMilliseconds > FrameBudgetMs) return null;

            _spent.Start();
            if (_finder == null) _finder = new WayFinder(_nav, _water, _collider);
            path = _finder.Find(from, to);
            _spent.Stop();
            if (_known.Count >= MaxCached) _known.Clear();
            _known[(from, to)] = path;
            return path;
        }
    }
}

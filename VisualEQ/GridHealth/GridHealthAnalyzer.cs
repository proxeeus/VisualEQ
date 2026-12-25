using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace VisualEQ.GridHealth
{
    // In the order the list shows them: worst first.
    public enum GridStatus
    {
        Broken,      // its NPCs can't walk it
        Recording,   // the same route over and over
        Thinnable,   // has waypoints on straight lines
        Locked,      // a quest or the server depends on its waypoints
        Clean,
        Unused,      // no spawn and no script uses it
    }

    public struct GridNpc
    {
        public int Id;
        public string Name;
    }

    public struct GridPoint
    {
        public Vector3 Position;
        public bool Keep;       // pauses or is a centerpoint
    }

    // One grid as it is right now, uncommitted edits included. Type is null when spawns use the id
    // but the `grid` table has no row for it.
    public sealed class GridInput
    {
        public int Id;
        public int? Type;
        public List<GridPoint> Points = new List<GridPoint>();
        public List<int> SpawnIds = new List<int>();
        public List<GridNpc> Npcs = new List<GridNpc>();
    }

    public sealed class GridReport
    {
        public int Id;
        public int? Type;
        public GridStatus Status;
        public int Waypoints;
        public int After;                 // waypoints left after the clean-up its status calls for
        public GridRoute Route;           // set for recordings, locked ones too
        public bool Recording;            // also true for a locked or broken recording
        public bool FewLaps;              // a recording too short to repeat its whole route, rebuilt because it saves a lot
        public List<int> SpawnIds;
        public List<string> NpcNames;
        public List<string> Notes = new List<string>();     // why it's broken or locked, who else uses it

        public int Saved => Waypoints - After;
    }

    public sealed class GridHealthReport
    {
        public string Zone;
        public bool QuestsFound;
        public string QuestsFolder;
        public List<GridReport> Grids = new List<GridReport>();
    }

    // Read-only diagnosis of every path grid in a zone. Pure data in, pure data out: no GL and no DB,
    // so it can run on a background thread.
    public static class GridHealthAnalyzer
    {
        public const float ThinTolerance = 1.5f;
        public const float MaxDrift = 5f;    // a cleaned route that strays farther needs a look
        const int MinRecording = 60;    // shorter grids are never called a recording
        const int MinThinSaving = 3;    // don't nag about one or two waypoints
        // A long walk is rebuilt even with too few laps if that leaves at most this share of what
        // thinning would.
        const float RebuildShare = 0.75f;

        // Names as in the server's enum (zone/common.h). grid.type indexes this.
        public static readonly string[] TypeNames =
        {
            "Circular", "Random (10 nearest)", "Random", "Patrol (there and back)", "One way, then respawn",
            "Random (5 nearest in sight)", "One way, then gone", "Center point", "Random center point", "Random along path",
        };
        public const int Circular = 0, Patrol = 3;
        const int OneWayRepop = 4, OneWayDepop = 6;

        // Boats the server itself turns and keeps in place at their stops (NPC::AI_DoMovement).
        static readonly HashSet<int> ServerBoats = new HashSet<int> { 96301, 68150, 68319, 68320, 68321 };

        public static string TypeName(int? type) =>
            type == null ? "none" : type >= 0 && type < TypeNames.Length ? TypeNames[type.Value] : "unknown";

        // The others pick their next waypoint at random.
        public static bool WalksInOrder(int type) =>
            type == Circular || type == Patrol || type == OneWayRepop || type == OneWayDepop;

        // npcNames resolves the ids of NPCs that scripts spawn onto a grid. `clear` tells whether the
        // straight line between two places is free of walls; without it, waypoints that lead around a
        // wall can be counted as superfluous.
        public static GridHealthReport Analyze(string zone, List<GridInput> grids, QuestScripts scripts,
            IReadOnlyDictionary<int, string> npcNames, Func<Vector3, Vector3, bool> clear = null)
        {
            var report = new GridHealthReport
            {
                Zone = zone, QuestsFound = scripts.Found, QuestsFolder = scripts.Folder,
            };
            var known = grids.ToDictionary(g => g.Id);

            // Grids that only a script mentions and that don't exist at all.
            foreach (var id in ScriptGrids(scripts).Where(id => !known.ContainsKey(id)).Distinct())
                known[id] = new GridInput { Id = id };

            report.Grids = known.Values.AsParallel().Select(g => Examine(g, scripts, npcNames, clear))
                .OrderBy(r => r.Status)
                .ThenByDescending(r => r.Saved)
                .ThenBy(r => r.Id)
                .ToList();
            return report;
        }

        // NPC ids that scripts spawn onto a grid; the caller looks up their names for Analyze.
        public static List<int> SpawnedNpcIds(QuestScripts scripts) =>
            scripts.Zone.SelectMany(s => s.Spawns)
                .Select(s => int.TryParse(s.Npc, out var id) ? id : 0)
                .Where(id => id > 0).Distinct().ToList();

        static IEnumerable<int> ScriptGrids(QuestScripts scripts) =>
            scripts.Zone.SelectMany(s => s.Starts.Select(x => x.Grid).Concat(s.Spawns.Select(x => x.Grid)));

        static GridReport Examine(GridInput grid, QuestScripts scripts, IReadOnlyDictionary<int, string> npcNames,
            Func<Vector3, Vector3, bool> clear)
        {
            var points = grid.Points.Select(p => p.Position).ToList();
            var keep = new HashSet<int>(Enumerable.Range(0, points.Count).Where(i => grid.Points[i].Keep));
            var r = new GridReport
            {
                Id = grid.Id,
                Type = grid.Type,
                Waypoints = points.Count,
                After = points.Count,
                SpawnIds = grid.SpawnIds,
                NpcNames = grid.Npcs.Select(n => n.Name).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            };

            var locked = FindLocks(grid, scripts, npcNames, r, out var usedByScript);
            MeasureRoute(points, keep, grid.Type, r, locked ? null : clear);

            if (FindBreakage(grid, usedByScript, r)) r.Status = GridStatus.Broken;
            else if (locked)                         r.Status = GridStatus.Locked;
            else if (grid.SpawnIds.Count == 0 && !usedByScript) r.Status = GridStatus.Unused;
            else if (r.Recording)                    r.Status = GridStatus.Recording;
            else if (r.Saved >= MinThinSaving)       r.Status = GridStatus.Thinnable;
            else                                     r.Status = GridStatus.Clean;

            if (r.Status != GridStatus.Recording && r.Status != GridStatus.Thinnable) r.After = r.Waypoints;
            return r;
        }

        // Only the types that visit waypoints in order have a route. For the random ones every
        // waypoint is a destination, so none is superfluous.
        static void MeasureRoute(List<Vector3> points, HashSet<int> keep, int? type, GridReport r,
            Func<Vector3, Vector3, bool> clear)
        {
            if (points.Count < 3) return;
            // Without a row the type is unknown; nearly all recordings are patrols.
            var t = type ?? Patrol;
            if (!WalksInOrder(t)) return;

            r.After = GridRoute.Thin(points, keep, ThinTolerance).Count;

            GridRoute route = null;
            var fewLaps = false;
            if (points.Count >= MinRecording && (t == Circular || t == Patrol))
            {
                route = GridRoute.Recover(points, keep, t == Circular);
                // A tour has to come back out of every branch, so it's held to a lower bar.
                var laps = route.Shape == RouteShape.Branching ? 2 : 3;
                fewLaps = points.Count < laps * route.Tour.Count;
            }

            if (route != null && !fewLaps)
            {
                r.Recording = true;
                r.Route = route;
                // The cleaner's own count can differ a little: it also looks at pauses and walls.
                r.After = CountOf(route, null);
                return;
            }

            // Looking for walls is slow, so only where it can make a difference.
            if (clear == null) return;
            if (r.Saved >= MinThinSaving) r.After = GridRoute.Thin(points, keep, ThinTolerance, clear).Count;
            if (route == null || CountOf(route, null) > r.After * RebuildShare) return;

            // Here the count decides, so it has to be the cleaner's: a route that keeps clear of walls
            // needs more waypoints, and a cleaned grid would be offered again and again.
            route = GridCleaner.BestRoute(points, keep, t == Circular, clear, out _);
            var rebuilt = CountOf(route, clear);
            if (rebuilt > r.After * RebuildShare) return;
            r.Recording = r.FewLaps = true;
            r.Route = route;
            r.After = rebuilt;
        }

        static int CountOf(GridRoute route, Func<Vector3, Vector3, bool> clear) =>
            GridRoute.Thin(route.Tour.Select(p => route.Places[p]).ToList(), new int[0], ThinTolerance, clear).Count;

        static bool FindBreakage(GridInput grid, bool usedByScript, GridReport r)
        {
            if (grid.SpawnIds.Count == 0 && !usedByScript) return false;
            var who = grid.SpawnIds.Count == 0 ? "The NPCs that a script puts on it"
                : grid.SpawnIds.Count == 1 ? "Its spawn" : $"Its {grid.SpawnIds.Count} spawns";
            if (grid.Type == null)
            {
                r.Notes.Insert(0, grid.Points.Count > 0
                    ? $"No row in the grid table, so its waypoints are ignored. {who} never walk{(grid.SpawnIds.Count == 1 ? "s" : "")}."
                    : $"This grid doesn't exist: no row in the grid table and no waypoints. {who} never walk{(grid.SpawnIds.Count == 1 ? "s" : "")}.");
                return true;
            }
            if (grid.Points.Count == 0)
            {
                r.Notes.Insert(0, $"The grid has no waypoints. {who} {(grid.SpawnIds.Count == 1 ? "has" : "have")} nowhere to go.");
                return true;
            }
            return false;
        }

        static bool FindLocks(GridInput grid, QuestScripts scripts, IReadOnlyDictionary<int, string> npcNames,
            GridReport r, out bool usedByScript)
        {
            var locks = new List<string>();
            var uses = new List<string>();

            void Check(QuestScript s)
            {
                if (s.WaypointLine > 0)
                    locks.Add(s.Waypoints.Count > 0
                        ? $"{s.Name}:{s.WaypointLine} acts at waypoint {string.Join(", ", s.Waypoints)} (counted from 0)"
                        : $"{s.Name}:{s.WaypointLine} has a waypoint event");
                if (s.PositionLine > 0) locks.Add($"{s.Name}:{s.PositionLine} checks exact coordinates");
                if (s.CountLine > 0)    locks.Add($"{s.Name}:{s.CountLine} uses the waypoint count or jumps to a waypoint");
                if (s.ControlLine > 0)  uses.Add($"{s.Name}:{s.ControlLine} pauses or moves the NPC");
            }

            foreach (var npc in grid.Npcs)
            {
                if (ServerBoats.Contains(npc.Id)) locks.Add($"{npc.Name} is a boat with stops handled by the server");
                foreach (var s in scripts.ForNpc(npc.Id, npc.Name)) Check(s);
            }

            usedByScript = false;
            foreach (var s in scripts.Zone)
            {
                foreach (var start in s.Starts.Where(x => x.Grid == grid.Id))
                {
                    usedByScript = true;
                    uses.Add($"{s.Name}:{start.Line} starts this grid");
                    Check(s);
                }
                foreach (var spawn in s.Spawns.Where(x => x.Grid == grid.Id))
                {
                    usedByScript = true;
                    if (int.TryParse(spawn.Npc, out var id) && npcNames.TryGetValue(id, out var name))
                    {
                        uses.Add($"{s.Name}:{spawn.Line} spawns {name} on this grid");
                        if (!r.NpcNames.Contains(name)) r.NpcNames.Add(name);
                        if (ServerBoats.Contains(id)) locks.Add($"{name} is a boat with stops handled by the server");
                        foreach (var own in scripts.ForNpc(id, name)) Check(own);
                    }
                    else
                        locks.Add($"{s.Name}:{spawn.Line} spawns an NPC on this grid, and which one is only known in game");
                }
            }

            r.Notes.AddRange(locks.Distinct());
            r.Notes.AddRange(uses.Distinct());
            return locks.Count > 0;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ImGuiNET;
using VisualEQ.Database.Repositories;
using VisualEQ.GridHealth;
using VisualEQ.SpawnSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Views
{
    // "Grid Health" sidebar section: every path grid of the zone, worst first, with what is wrong
    // with it and which quest scripts depend on it. Read-only: it never edits a grid.
    //
    // The analysis runs on a background thread over a copy of the grids, only while the section is
    // open, and again when a grid, a spawn's grid or the zone changes.
    internal sealed class GridHealthSection
    {
        const float RecheckSeconds = 0.5f;

        static readonly (GridStatus Status, string One, string Label, Vector4 Color)[] Kinds =
        {
            (GridStatus.Broken,    "broken",    "Broken - the NPCs never walk",          new Vector4(1f, 0.35f, 0.3f, 1f)),
            (GridStatus.Recording, "recording", "Recordings - same route over and over", new Vector4(1f, 0.65f, 0.2f, 1f)),
            (GridStatus.Thinnable, "thinnable", "Thinnable - waypoints on straight lines", new Vector4(1f, 0.95f, 0.4f, 1f)),
            (GridStatus.Locked,    "locked",    "Locked - quests depend on them",        new Vector4(0.5f, 0.75f, 1f, 1f)),
            (GridStatus.Clean,     "clean",     "Clean",                                 new Vector4(0.5f, 1f, 0.5f, 1f)),
            (GridStatus.Unused,    "unused",    "Unused - no spawn, no script",          new Vector4(0.65f, 0.65f, 0.65f, 1f)),
        };
        static readonly string[] FilterLabels = new[] { "All grids" }.Concat(Kinds.Select(k => k.Label)).ToArray();

        readonly Controller _controller;
        readonly Action<SpawnPoint> _flyToSpawn;
        readonly string _id;

        Task<GridHealthReport> _running;
        GridHealthReport _report;
        string _error;
        int _filter;
        int? _selected;
        int _fingerprint;           // of the state the last analysis started from
        float _nextCheck;

        public GridHealthSection(Controller controller, string id, Action<SpawnPoint> flyToSpawn)
        {
            _controller = controller;
            _id = id;
            _flyToSpawn = flyToSpawn;
        }

        // Body of the section; the sidebar draws the header and calls this only while it's open.
        public void Render()
        {
            Refresh();

            if (_error != null) ImGui.Text($"Analysis failed: {_error}", Kinds[0].Color);
            if (_report == null || _report.Zone != _controller.CurrentZoneName)
            {
                if (_error == null) ImGui.Text("Analyzing...");
                return;
            }

            if (!_report.QuestsFound)
            {
                Wrapped("Quest scripts not found, so grids that quests depend on can't be recognised. " +
                        "Set the quests folder in the main menu under Settings.", Kinds[0].Color);
                ImGui.Separator();
            }

            var grids = _report.Grids;
            ImGui.Text($"{grids.Count} grids, {grids.Sum(g => g.Waypoints)} waypoints" + (_running != null ? "  (updating)" : ""));
            foreach (var kind in Kinds)
            {
                var of = grids.Where(g => g.Status == kind.Status).ToList();
                if (of.Count == 0) continue;
                // A tour of a branching route passes some places twice, hence "places" for recordings.
                var saved = of.Sum(g => g.Saved);
                ImGui.Text($"  {of.Count} {kind.One}" + (saved > 0
                        ? $": {of.Sum(g => g.Waypoints)} waypoints, {of.Sum(g => g.After)} {(kind.Status == GridStatus.Recording ? "places" : "needed")}"
                        : ""),
                    kind.Color);
            }

            ImGui.Combo($"###{_id}ghF", ref _filter, FilterLabels);
            ImGui.SameLine();
            // Changes in VisualEQ are picked up by themselves; edited quest scripts are not.
            if (ImGui.Button($"Rescan###{_id}ghR", new Vector2(70, 22))) _fingerprint = 0;

            ImGui.BeginChild($"###{_id}ghList", new Vector2(0, 260), true, WindowFlags.Default);
            foreach (var g in grids)
            {
                var kind = Kinds[(int)g.Status];
                if (_filter > 0 && Kinds[_filter - 1].Status != g.Status) continue;
                var npcs = g.NpcNames.Count == 0 ? "" : $"  {g.NpcNames[0]}" + (g.NpcNames.Count > 1 ? $" +{g.NpcNames.Count - 1}" : "");
                var count = g.Saved > 0 ? $"{g.Waypoints} -> {g.After}" : $"{g.Waypoints}";
                ImGui.PushStyleColor(ColorTarget.Text, kind.Color);
                var clicked = ImGui.Selectable($"{g.Id}: {kind.One}, {count}{npcs}###{_id}gh{g.Id}", _selected == g.Id);
                ImGui.PopStyleColor();
                if (clicked) Pick(g);
            }
            ImGui.EndChild();

            var picked = _selected.HasValue ? grids.FirstOrDefault(g => g.Id == _selected.Value) : null;
            if (picked != null) RenderDetails(picked);
        }

        void RenderDetails(GridReport g)
        {
            var kind = Kinds[(int)g.Status];
            ImGui.Text($"Grid {g.Id}: {kind.One}", kind.Color);
            ImGui.Text($"Type: {GridHealthAnalyzer.TypeName(g.Type)}   Spawns: {g.SpawnIds.Count}");
            if (g.NpcNames.Count > 0) Wrapped("NPCs: " + string.Join(", ", g.NpcNames.Take(6)) + (g.NpcNames.Count > 6 ? ", ..." : ""));

            foreach (var note in g.Notes) Wrapped("- " + note);

            if (g.Recording)
            {
                var r = g.Route;
                var shape = r.Shape == RouteShape.Line ? "a line, walked there and back"
                    : r.Shape == RouteShape.Loop ? "a loop"
                    : r.Shape == RouteShape.Point ? "a single spot"
                    : $"branching, with {r.Legs.Count} legs; a tour of every branch takes about {r.TourLength} waypoints";
                Wrapped($"Recorded walk: {g.Waypoints} waypoints over {r.Places.Count} places. Route: {shape}.");
                Wrapped($"The route stays within {r.Drift:F1} units of every waypoint." +
                        (g.CheckByHand ? " That is too far to trust: check this one by hand." : ""),
                    g.CheckByHand ? Kinds[1].Color : (Vector4?)null);
                Wrapped("Not checked for walls yet.");
            }
            else if (g.Status == GridStatus.Thinnable)
                Wrapped($"{g.Saved} of {g.Waypoints} waypoints are on a straight line between their neighbours " +
                        $"(within {GridHealthAnalyzer.ThinTolerance:F1} units).");
        }

        // Shows the grid in the world. A grid without a row can't be picked in the Grid List, so its
        // spawn is selected instead, which draws the same path.
        void Pick(GridReport g)
        {
            _selected = g.Id;
            if (_controller.ZoneGrids.Any(z => z.Grid.Id == g.Id && z.Waypoints.Count > 0))
            {
                _controller.SelectGrid(g.Id);
                _controller.FrameGridSelection();
                return;
            }
            _controller.SelectGrid(null);
            var spawn = _controller.SpawnManager.SpawnPoints.FirstOrDefault(sp => sp.Record.Spawn.PathGrid == g.Id);
            if (spawn != null) _flyToSpawn(spawn);
        }

        void Refresh()
        {
            if (_running != null && _running.IsCompleted)
            {
                if (_running.IsFaulted)
                {
                    _error = _running.Exception.GetBaseException().Message;
                    Console.WriteLine($"[GridHealth] {_running.Exception.GetBaseException()}");
                }
                else { _report = _running.Result; _error = null; }
                _running = null;
            }

            if (_report != null && _report.Zone != _controller.CurrentZoneName) { _report = null; _selected = null; _fingerprint = 0; }
            if (_running != null || (FrameTime < _nextCheck && _fingerprint != 0)) return;
            _nextCheck = FrameTime + RecheckSeconds;

            var now = Fingerprint();
            if (now == _fingerprint) return;
            _fingerprint = now;

            var zone = _controller.CurrentZoneName;
            var folder = _controller.Settings.QuestsPath;
            var db = _controller.DbFactory;
            var grids = Snapshot();
            _running = Task.Run(() =>
            {
                var scripts = QuestScripts.Load(folder, zone);
                var ids = GridHealthAnalyzer.SpawnedNpcIds(scripts);
                var names = db == null || ids.Count == 0
                    ? new Dictionary<int, string>()
                    : new SpawnRepository(db).GetNpcTypesBatchAsync(ids).GetAwaiter().GetResult().ToDictionary(n => n.Id, n => n.Name);
                return GridHealthAnalyzer.Analyze(zone, grids, scripts, names);
            });
        }

        // Never 0, which means "analyze again".
        int Fingerprint()
        {
            var h = new HashCode();
            h.Add(_controller.CurrentZoneName);
            h.Add(_controller.Settings.QuestsPath);
            foreach (var z in _controller.ZoneGrids)
            {
                h.Add(z.Grid.Id);
                h.Add(z.Grid.Type);
                foreach (var w in z.Waypoints) h.Add((w.Number, w.X, w.Y, w.Z, w.Pause, w.Centerpoint));
            }
            foreach (var sp in _controller.SpawnManager.SpawnPoints)
            {
                h.Add((sp.Record.Spawn.Id, sp.Record.Spawn.PathGrid));
                foreach (var e in sp.Record.Entries) h.Add(e.Npc.Id);
            }
            var value = h.ToHashCode();
            return value == 0 ? 1 : value;
        }

        List<GridInput> Snapshot()
        {
            GridInput Copy(int id, int? type, IEnumerable<Database.Models.GridEntry> waypoints) => new GridInput
            {
                Id = id,
                Type = type,
                Points = waypoints.OrderBy(w => w.Number)
                    .Select(w => new GridPoint { Position = new Vector3(w.X, w.Y, w.Z), Keep = w.Pause != 0 || w.Centerpoint != 0 })
                    .ToList(),
            };

            var grids = _controller.ZoneGrids.ToDictionary(z => z.Grid.Id, z => Copy(z.Grid.Id, z.Grid.Type, z.Waypoints));
            foreach (var sp in _controller.SpawnManager.SpawnPoints)
            {
                var id = sp.Record.Spawn.PathGrid;
                if (id == 0) continue;
                if (!grids.TryGetValue(id, out var grid))
                    grids[id] = grid = Copy(id, null, sp.Record.Waypoints);
                grid.SpawnIds.Add(sp.Record.Spawn.Id);
                foreach (var e in sp.Record.Entries)
                    if (e.Npc?.Name != null && grid.Npcs.All(n => n.Id != e.Npc.Id))
                        grid.Npcs.Add(new GridNpc { Id = e.Npc.Id, Name = e.Npc.Name });
            }
            return grids.Values.ToList();
        }

        static void Wrapped(string text, Vector4? color = null)
        {
            if (color.HasValue) ImGui.PushStyleColor(ColorTarget.Text, color.Value);
            ImGui.TextWrapped(text);
            if (color.HasValue) ImGui.PopStyleColor();
        }
    }
}

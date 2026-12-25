using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ImGuiNET;
using VisualEQ.Database.Repositories;
using VisualEQ.EditSystem;
using VisualEQ.GridHealth;
using VisualEQ.SpawnSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Views
{
    // "Grid Health" sidebar section: every path grid of the zone, worst first, with what is wrong
    // with it and which quest scripts depend on it. For a picked grid it also shows the cleaned
    // route, which the user can stage; nothing reaches the database before the usual commit.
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

        // The cleaned route of the picked grid, made from the report it was picked in.
        Task<GridCleaning> _planning;
        GridCleaning _plan;
        GridReport _planFor;

        // Cleaning the whole zone: planned again whenever the report changes while it's open.
        bool _zoneOpen;
        Task<ZoneCleaning> _zonePlanning;
        ZoneCleaning _zonePlan;
        GridHealthReport _zonePlanFor;
        int _zoneBusy;              // grids left out because they have other pending edits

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
                var saved = of.Sum(g => g.Saved);
                ImGui.Text($"  {of.Count} {kind.One}" + (saved > 0
                        ? $": {of.Sum(g => g.Waypoints)} waypoints, {of.Sum(g => g.After)} needed"
                        : ""),
                    kind.Color);
            }

            if (_zoneOpen) RenderZone();
            else RenderList(grids);

            var picked = _selected.HasValue ? grids.FirstOrDefault(g => g.Id == _selected.Value) : null;
            if (picked != null) RenderDetails(picked);
        }

        void RenderList(List<GridReport> grids)
        {
            if (grids.Any(g => g.Status == GridStatus.Recording || g.Status == GridStatus.Thinnable) &&
                ImGui.Button($"Clean the whole zone...###{_id}ghZ", new Vector2(200, 26)))
            {
                _zoneOpen = true;
                _zonePlan = null;
                _zonePlanFor = null;
            }

            ImGui.Combo($"###{_id}ghF", ref _filter, FilterLabels);
            ImGui.SameLine();
            // Changes in VisualEQ are picked up by themselves; edited quest scripts are not.
            if (ImGui.Button($"Rescan###{_id}ghR", new Vector2(70, 22))) _fingerprint = 0;

            ImGui.BeginChild($"###{_id}ghList", new Vector2(0, 210), true, WindowFlags.Default);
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
        }

        void RenderZone()
        {
            PlanZone();
            if (ImGui.Button($"Back to the list###{_id}ghB", new Vector2(200, 22))) { _zoneOpen = false; return; }

            // Unseen cleaning leans on both checks, so it isn't offered without them.
            if (!_report.QuestsFound) { Wrapped("Can't clean the whole zone without the quest scripts."); return; }
            if (Collider == null) { Wrapped("Can't clean the whole zone: its geometry isn't loaded, so walls can't be checked."); return; }
            if (_zonePlan == null) { ImGui.Text(_zonePlanning != null ? "Working out the clean routes..." : "Couldn't work out the clean routes."); return; }

            var ready = _zonePlan.Ready;
            var look = _zonePlan.Look;
            var fresh = _zonePlanFor == _report && _zonePlanning == null;
            var green = Kinds[(int)GridStatus.Clean].Color;
            var orange = Kinds[(int)GridStatus.Recording].Color;
            if (ready.Count > 0)
            {
                ImGui.Text($"{ready.Count} ready: {ready.Sum(p => p.Before.Count)} -> {ready.Sum(p => p.After.Count)} waypoints", green);
                if (!_controller.EditModeEnabled) Wrapped("Turn on edit mode to stage them.");
                else if (_controller.PendingBuffer != null &&
                         ImGui.Button($"Stage these {ready.Count}###{_id}ghS", new Vector2(200, 26)) &&
                         fresh && Fingerprint() == _fingerprint)
                    StageZone(ready);
            }
            else if (look.Count == 0) ImGui.Text("Nothing left to clean.", green);
            if (look.Count > 0) Wrapped($"{look.Count} to look at first: pick one, compare the routes and stage it there.", orange);
            if (_zoneBusy > 0) Wrapped($"{_zoneBusy} left out: they have other pending edits. Commit or revert those first.");
            if (_zonePlan.Failed > 0) Wrapped($"{_zonePlan.Failed} couldn't be worked out.", Kinds[0].Color);
            if (ready.Count + look.Count == 0) return;

            ImGui.BeginChild($"###{_id}ghZone", new Vector2(0, 190), true, WindowFlags.Default);
            foreach (var p in look) RenderZoneRow(p, orange);
            foreach (var p in ready) RenderZoneRow(p, green);
            ImGui.EndChild();
        }

        void RenderZoneRow(GridCleaning p, Vector4 color)
        {
            var why = new List<string>();
            if (p.Strays) why.Add($"strays {p.Drift:F1}");
            if (p.FewLaps) why.Add("other order");
            if (p.NeedsLook && p.Blocked.Count > 0) why.Add($"{p.Blocked.Count} walls?");
            var text = $"{p.GridId}: {p.Before.Count} -> {p.After.Count}" + (why.Count > 0 ? "  " + string.Join(", ", why) : "");
            ImGui.PushStyleColor(ColorTarget.Text, color);
            var clicked = ImGui.Selectable($"{text}###{_id}ghz{p.GridId}", _selected == p.GridId);
            ImGui.PopStyleColor();
            var report = clicked ? _report.Grids.FirstOrDefault(g => g.Id == p.GridId) : null;
            if (report != null) Pick(report);
        }

        void PlanZone()
        {
            if (_zonePlanning != null && _zonePlanning.IsCompleted)
            {
                if (_zonePlanning.IsFaulted) Console.WriteLine($"[GridHealth] {_zonePlanning.Exception.GetBaseException()}");
                _zonePlan = _zonePlanning.IsFaulted ? null : _zonePlanning.Result;
                _zonePlanning = null;
            }
            if (_zonePlanning != null || _zonePlanFor == _report || Collider == null || !_report.QuestsFound) return;

            _zonePlanFor = _report;
            var reports = _report.Grids.Where(g => g.Status == GridStatus.Recording || g.Status == GridStatus.Thinnable).ToList();
            var buffer = _controller.PendingBuffer;
            var busy = new HashSet<int>(reports.Select(g => g.Id).Where(id => buffer != null && buffer.HasWaypointEdits(id)));
            _zoneBusy = busy.Count;
            var ids = new HashSet<int>(reports.Select(g => g.Id).Where(id => !busy.Contains(id)));
            var waypoints = _controller.ZoneGrids.Where(z => ids.Contains(z.Grid.Id))
                .ToDictionary(z => z.Grid.Id, z => z.Waypoints.Select(GridCleaner.Copy).ToList());
            var walls = new WallCheck(Collider);
            _zonePlanning = Task.Run(() => ZoneCleaner.Plan(reports, waypoints, walls.IsClear));
        }

        void StageZone(List<GridCleaning> plans)
        {
            var zoneIds = _controller.ZoneGrids.ToDictionary(z => z.Grid.Id, z => z.Grid.ZoneId);
            _controller.RecordAction(new GridRewriteBatchAction(plans.Select(p =>
                new GridRewriteAction(p.GridId, zoneIds[p.GridId], p.Before, p.FromType, p.After, p.ToType))));
        }

        void RenderCleaning(GridReport g)
        {
            if (_planFor != g)
            {
                _planFor = g;
                _plan = null;
                var waypoints = _controller.ZoneGrids.First(z => z.Grid.Id == g.Id).Waypoints.Select(GridCleaner.Copy).ToList();
                var walls = new WallCheck(Collider);
                _planning = Task.Run(() => GridCleaner.Plan(g, waypoints, walls.IsClear));
            }
            if (_planning != null && _planning.IsCompleted)
            {
                if (_planning.IsFaulted) Console.WriteLine($"[GridHealth] {_planning.Exception.GetBaseException()}");
                else _plan = _planning.Result;
                _planning = null;
            }

            ImGui.Separator();
            if (_plan == null) { ImGui.Text(_planning != null ? "Working out the clean route..." : "Couldn't work out a clean route."); return; }
            if (!_plan.Saves) { Wrapped("Nothing left to clean: the other waypoints lead around walls."); return; }

            ImGui.Text($"Cleaned: {_plan.Before.Count} -> {_plan.After.Count} waypoints", Kinds[(int)GridStatus.Clean].Color);
            _controller.ShowGridPreview(_plan);
            RenderStageButton(g);
            if (_plan.ToType != _plan.FromType) Wrapped($"Type becomes: {GridHealthAnalyzer.TypeName(_plan.ToType)}");
            Wrapped($"It stays within {_plan.Drift:F1} units of every old waypoint." +
                    (_plan.Strays ? " That is a lot: check it against the old route." : ""),
                _plan.Strays ? Kinds[1].Color : (Vector4?)null);
            if (_plan.FewLaps)
                Wrapped("The old route goes only once or twice through most places, so the NPC will visit them in another order: " +
                        "compare the two routes.", Kinds[1].Color);
            var stops = _plan.After.Count(w => w.Pause > 0);
            if (stops > 0 || _plan.PausesDropped > 0)
                Wrapped($"Waypoints with a pause: {stops}." + (_plan.PausesDropped > 0
                    ? $" {_plan.PausesDropped} place(s) lose a pause that the NPC mostly skipped." : ""));
            if (_plan.Blocked.Count > 0)
                Wrapped($"{_plan.Blocked.Count} stretch(es), in orange, have a wall in the straight line. The server leads the NPC around it, " +
                        "maybe along another way than before.", Kinds[1].Color);
            Wrapped("Green: new route. Blue: pauses. Faint yellow: old route.");
        }

        void RenderStageButton(GridReport g)
        {
            var buffer = _controller.PendingBuffer;
            if (!_controller.EditModeEnabled) Wrapped("Turn on edit mode to stage it.");
            else if (buffer == null) return;
            else if (buffer.HasWaypointEdits(g.Id)) Wrapped("This grid has other pending edits. Commit or revert those first.");
            // The report can be a moment behind the grid; never stage a route made from older waypoints.
            else if (ImGui.Button($"Stage cleaned route###{_id}ghC", new Vector2(200, 26)) && Fingerprint() == _fingerprint)
            {
                var grid = _controller.ZoneGrids.First(z => z.Grid.Id == g.Id).Grid;
                _controller.RecordAction(new GridRewriteAction(grid.Id, grid.ZoneId, _plan.Before, _plan.FromType, _plan.After, _plan.ToType));
            }
        }

        void RenderDetails(GridReport g)
        {
            var kind = Kinds[(int)g.Status];
            ImGui.Text($"Grid {g.Id}: {kind.One}", kind.Color);
            ImGui.Text($"Type: {GridHealthAnalyzer.TypeName(g.Type)}   Spawns: {g.SpawnIds.Count}");
            if (_controller.PendingBuffer != null && _controller.PendingBuffer.GridRewrites.ContainsKey(g.Id))
                Wrapped("Cleaned, not saved yet: see Pending Changes.", Kinds[(int)GridStatus.Clean].Color);
            if (g.NpcNames.Count > 0) Wrapped("NPCs: " + string.Join(", ", g.NpcNames.Take(6)) + (g.NpcNames.Count > 6 ? ", ..." : ""));

            foreach (var note in g.Notes) Wrapped("- " + note);

            if (g.Recording)
            {
                var r = g.Route;
                var shape = r.Shape == RouteShape.Line ? "a line, walked there and back"
                    : r.Shape == RouteShape.Loop ? "a loop"
                    : r.Shape == RouteShape.Point ? "a single spot"
                    : $"branching, with {r.Legs.Count} stretches";
                Wrapped($"Recorded walk: {g.Waypoints} waypoints over {r.Places.Count} places. Route: {shape}.");
            }
            else if (g.Status == GridStatus.Thinnable)
                Wrapped($"{g.Saved} of {g.Waypoints} waypoints are on a straight line between their neighbours " +
                        $"(within {GridHealthAnalyzer.ThinTolerance:F1} units).");

            if (_controller.SelectedGridId == g.Id && _controller.PathNote != null)
                Wrapped(_controller.PathNote, _controller.PathNoteIsBad ? Kinds[0].Color : (Vector4?)null);

            if (g.Status == GridStatus.Recording || g.Status == GridStatus.Thinnable) RenderCleaning(g);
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

            if (_report != null && _report.Zone != _controller.CurrentZoneName)
            {
                _report = null;
                _selected = null;
                _fingerprint = 0;
                _zoneOpen = false;
                _zonePlan = null;
            }
            if (_running != null || (FrameTime < _nextCheck && _fingerprint != 0)) return;
            _nextCheck = FrameTime + RecheckSeconds;

            var now = Fingerprint();
            if (now == _fingerprint) return;
            _fingerprint = now;

            var zone = _controller.CurrentZoneName;
            var folder = _controller.Settings.QuestsPath;
            var db = _controller.DbFactory;
            var grids = Snapshot();
            var walls = Collider != null ? new WallCheck(Collider) : null;
            _running = Task.Run(() =>
            {
                var scripts = QuestScripts.Load(folder, zone);
                var ids = GridHealthAnalyzer.SpawnedNpcIds(scripts);
                var names = db == null || ids.Count == 0
                    ? new Dictionary<int, string>()
                    : new SpawnRepository(db).GetNpcTypesBatchAsync(ids).GetAwaiter().GetResult().ToDictionary(n => n.Id, n => n.Name);
                return GridHealthAnalyzer.Analyze(zone, grids, scripts, names, walls != null ? walls.IsClear : (Func<Vector3, Vector3, bool>)null);
            });
        }

        // Never 0, which means "analyze again".
        int Fingerprint()
        {
            var h = new HashCode();
            h.Add(_controller.CurrentZoneName);
            h.Add(_controller.Settings.QuestsPath);
            h.Add(RuntimeHelpers.GetHashCode(Collider));     // the zone's walls can come in later
            foreach (var z in _controller.ZoneGrids)
            {
                h.Add(z.Grid.Id);
                h.Add(z.Grid.Type);
                foreach (var w in z.Waypoints) h.Add((w.Number, w.X, w.Y, w.Z, w.Heading, w.Pause, w.Centerpoint));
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

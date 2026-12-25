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
using VisualEQ.ServerMaps;
using VisualEQ.SpawnSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Views
{
    // The NPC routes of the zone: the list in the Routes tab, with those that need fixing first, and what
    // the right side says about the picked one, with one button to fix it. The new route is drawn over the
    // old one first, and nothing reaches the database before the user saves. Keep it that simple: one plain
    // sentence per route, everything technical behind "Details".
    //
    // The analysis runs on a background thread over a copy of the grids, only while a route or the list is
    // on screen, and again when a grid, a spawn's grid or the zone changes.
    internal sealed class GridHealthSection
    {
        const float RecheckSeconds = 0.5f;

        static readonly Vector4 Red = Look.Red;
        static readonly Vector4 Orange = Look.Orange;
        static readonly Vector4 Green = Look.Green;
        static readonly Vector4 Gray = Look.Dim;
        static readonly Vector4 Yellow = new Vector4(1f, 0.95f, 0.4f, 1f);
        static readonly Vector4 Blue = new Vector4(0.5f, 0.75f, 1f, 1f);

        const int ToFix = 0, Locked = 1, All = 2;
        static readonly string[] FilterLabels = { "Needs fixing", "Locked (quests and boats)", "All routes" };

        readonly Controller _controller;
        readonly Action<SpawnPoint> _flyToSpawn;
        readonly Action<bool> _picked;      // true for another route, false for something about the same one
        readonly string _id;

        Task<GridHealthReport> _running;
        GridHealthReport _report;
        string _error;
        int _filter = ToFix;
        readonly byte[] _search = new byte[64];
        int? _selected;
        int _place;                // of the selected route in the list of those to fix, kept when it's fixed
        int _fingerprint;          // of the state the last analysis started from
        float _nextCheck;

        // Answers from the server's maps, kept from one analysis to the next: moving a waypoint
        // changes only the two stretches next to it. Only the running analysis touches the caches.
        WayFinder _finder;
        (NpcPaths Paths, object Collider) _finderFor;
        Dictionary<(Vector3, Vector3), NoWay> _checked;
        Dictionary<(Vector3, Vector3), float?> _lengths;

        // The stretch without a way that was picked in the details.
        (int Grid, int From, int To)? _stretch;

        // The cleaned route of the picked grid, made from the report it was picked in.
        Task<GridCleaning> _planning;
        GridCleaning _plan;
        GridReport _planFor;

        // Fixing many at once: planned again whenever the report changes while it's open.
        bool _zoneOpen;
        Task<ZoneCleaning> _zonePlanning;
        ZoneCleaning _zonePlan;
        GridHealthReport _zonePlanFor;
        int _zoneBusy;              // grids left out because they have other pending edits

        public GridHealthSection(Controller controller, string id, Action<SpawnPoint> flyToSpawn, Action<bool> picked)
        {
            _controller = controller;
            _id = id;
            _flyToSpawn = flyToSpawn;
            _picked = picked;
        }

        // The route on the right side.
        public int? Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                _stretch = null;
            }
        }

        GridReport Report(int id) =>
            _report != null && _report.Zone == _controller.CurrentZoneName ? _report.Grids.FirstOrDefault(g => g.Id == id) : null;

        // Everything in the Routes tab below its buttons.
        public void RenderList()
        {
            Refresh();
            if (_error != null) Wrapped($"Couldn't check the routes: {_error}", Red);
            var ready = _report != null && _report.Zone == _controller.CurrentZoneName;
            if (ready && !_report.QuestsFound)
                Wrapped("Can't find the quest scripts, so nothing can be fixed safely. Set the server quests folder under Settings.", Red);
            var paths = _controller.NpcPaths;
            if (paths?.Error != null) Wrapped($"Can't check for walls: {paths.Error}.", Red);

            if (ready && _zoneOpen) { RenderZone(); return; }
            if (ready) RenderSummary(_report.Grids);
            else if (_error == null) ImGui.Text("Checking the NPC routes...");
            RenderRoutes(ready);
        }

        // Worst first.
        static List<GridReport> NeedFixing(List<GridReport> grids) =>
            grids.Where(g => g.NeedsFixing)
                .OrderBy(g => g.Status == GridStatus.Broken ? 0 : g.Fix != null ? 1 : g.Status == GridStatus.Recording ? 2 : 3)
                .ThenBy(g => g.Id).ToList();

        void RenderSummary(List<GridReport> grids)
        {
            var todo = NeedFixing(grids);
            if (todo.Count == 0)
            {
                var loading = _finder == null && _controller.NpcPaths?.Error == null;
                if (loading || _running != null) ImGui.Text("Checking the NPC routes...");
                else ImGui.Text("Nothing to fix in this zone.", Green);
            }
            else
            {
                ImGui.Text($"{Count(todo.Count, "route needs", "routes need")} fixing", Orange);
                var at = todo.FindIndex(g => g.Id == _selected);
                if (at >= 0) _place = at;
                if (ImGui.Button($"< Previous###{_id}ghLp", new Vector2(90, 22))) Open(todo[(_place - 1 + todo.Count) % todo.Count].Id);
                ImGui.SameLine();
                // A fixed route is gone from the list, and the next one has taken its place.
                if (ImGui.Button($"Next >###{_id}ghLn", new Vector2(90, 22)))
                    Open(todo[(at >= 0 ? at + 1 : _selected.HasValue ? _place : 0) % todo.Count].Id);
                ImGui.SameLine();
                if (ImGui.Button($"Fix many...###{_id}ghZ", new Vector2(100, 22)))
                {
                    _zoneOpen = true;
                    _zonePlan = null;
                    _zonePlanFor = null;
                }
            }
            RenderUnsaved();
        }

        void RenderUnsaved()
        {
            var unsaved = _controller.PendingBuffer?.GridRewrites.Count ?? 0;
            if (unsaved > 0) Wrapped($"{unsaved} fixed, not saved yet. After saving, use #repop in game.", Green);
        }

        void RenderRoutes(bool ready)
        {
            ImGui.Combo($"###{_id}ghF", ref _filter, FilterLabels);
            ImGui.SameLine();
            // Changes in VisualEQ are picked up by themselves; edited quest scripts are not.
            if (ImGui.Button($"Rescan###{_id}ghR", new Vector2(70, 0))) _fingerprint = 0;
            Look.Tip("Check again, after a change to the quest scripts");

            NsimGui.CimguiRaw.igPushItemWidth(-32f);
            ImGui.InputText($"###{_id}ghS", _search, (uint)_search.Length, InputTextFlags.Default, null);
            NsimGui.CimguiRaw.igPopItemWidth();
            Look.Tip("Search by NPC or route number");
            ImGui.SameLine();
            if (ImGui.Button($"X###{_id}ghSx", new Vector2(24, 0))) Array.Clear(_search, 0, _search.Length);
            var wanted = System.Text.Encoding.UTF8.GetString(_search).TrimEnd('\0').Trim().Replace('_', ' ');

            ImGui.BeginChild($"###{_id}ghList", new Vector2(0, ImGui.GetContentRegionAvailable().Y), true, WindowFlags.Default);
            var checkedGrids = ready ? _report.Grids : new List<GridReport>();
            foreach (var g in _filter == ToFix ? NeedFixing(checkedGrids)
                : _filter == Locked ? checkedGrids.Where(IsLocked).OrderBy(g => g.Id).ToList()
                : checkedGrids.OrderBy(g => g.Id).ToList())
            {
                var (state, color) = State(g);
                var points = _filter == All ? $", {Count(g.Waypoints, "point", "points")}" : "";
                RenderRow(g.Id, $"{Who(g)}: {state}{points}", color, $"Route {g.Id}, {Count(g.SpawnIds.Count, "spawn", "spawns")}", wanted);
            }
            // The check takes a moment, and a route that was just made isn't in it yet.
            if (_filter == All)
                foreach (var z in _controller.ZoneGrids.OrderBy(z => z.Grid.Id).ToList())
                    if (checkedGrids.All(g => g.Id != z.Grid.Id))
                        RenderRow(z.Grid.Id, Count(z.Waypoints.Count, "point", "points"), Gray, $"Route {z.Grid.Id}, {Count(z.SpawnCount, "spawn", "spawns")}", wanted);
            ImGui.EndChild();
        }

        void RenderRow(int id, string text, Vector4 color, string tip, string wanted)
        {
            text = (id < 0 ? "new" : id.ToString()) + "  " + text;
            if (wanted != "" && text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0) return;
            ImGui.PushStyleColor(ColorTarget.Text, color);
            var clicked = ImGui.Selectable($"{text}###{_id}gh{id}", _selected == id);
            ImGui.PopStyleColor();
            Look.Tip(tip);
            if (clicked) Open(id);
        }

        static bool IsLocked(GridReport g) => g.Status == GridStatus.Locked || g.QuestUse;

        static (string Text, Vector4 Color) State(GridReport g) =>
            g.Status == GridStatus.Broken ? ("never moves", Red)
            : g.Fix != null ? ("goes through walls", Red)
            : g.Status == GridStatus.Recording ? ("messy route", Orange)
            : g.Status == GridStatus.Thinnable ? ("too many points", Yellow)
            : g.Boat ? ("boat, locked", Blue)
            : IsLocked(g) ? ("quest, locked", Blue)
            : g.Status == GridStatus.Unused ? ("not used", Gray)
            : ("fine", Green);

        static string Who(GridReport g) =>
            g.NpcNames.Count == 0 ? "no NPC"
            : g.NpcNames[0].TrimStart('#').Replace('_', ' ') + (g.NpcNames.Count > 1 ? $" +{g.NpcNames.Count - 1}" : "");

        static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

        // The top of the right side: what is wrong with the picked route in one sentence, and the button.
        public void RenderPicked()
        {
            Refresh();
            var g = Report(_selected.Value);
            if (g == null) { ImGui.Text(_error == null ? "Checking this route..." : $"Couldn't check this route: {_error}"); return; }
            var buffer = _controller.PendingBuffer;
            var changed = buffer != null && buffer.GridRewrites.ContainsKey(g.Id);
            var plan = PlanFor(g);
            ImGui.TextWrapped(Who(g) + (g.Id < 0 ? " (new route)" : $" (route {g.Id})"));
            if (changed && !g.NeedsFixing) Wrapped("Fixed, not saved yet", Green);
            else
            {
                var (state, color) = State(g);
                ImGui.Text(state.Substring(0, 1).ToUpperInvariant() + state.Substring(1), color);
                Wrapped(Explain(g, plan));
            }
            ImGui.Spacing();
            if (changed && !buffer.HasWaypointEdits(g.Id) && ImGui.Button($"Undo this fix###{_id}ghU", new Vector2(200, 26)))
                UndoFix(buffer.GridRewrites[g.Id]);
            if (plan != null)
            {
                RenderFixButton(g, plan);
                // The old route has to be on screen to look at one of its stretches.
                if (_stretch?.Grid != g.Id) _controller.ShowGridPreview(plan);
            }
            ImGui.Spacing();
        }

        GridCleaning PlanFor(GridReport g) => g.Fix ?? CleanRoute(g);

        // Before someone changes a point of it by hand.
        public void WarnIfLocked(int id)
        {
            var g = Report(id);
            if (g == null || !g.Boat && !IsLocked(g)) return;
            Wrapped(g.Boat ? "This is the route of a boat. Leave it alone."
                : "A quest or event uses this route. Moving, adding or removing a point can break it.", Orange);
        }

        string Explain(GridReport g, GridCleaning plan)
        {
            if (g.Boat) return "This is the route of a boat. Leave it alone.";
            if (g.Status == GridStatus.Broken)
                return (g.Notes.Count > 0 ? g.Notes[0] : "Its NPCs can't walk it.") + " There is no button for this one.";
            if (IsLocked(g)) return "A quest or event uses this route. Leave it alone.";
            if (g.Fix != null)
            {
                var left = LeftAfter(g);
                return $"The NPC goes straight through walls or floors in {Count(g.Lost.Count, "place", "places")}. " +
                       (left == 0 ? "This fixes it." : $"This fixes {g.Lost.Count - left}. The rest has no easy fix and can stay.");
            }
            if (g.Status == GridStatus.Recording || g.Status == GridStatus.Thinnable)
            {
                if (!_report.QuestsFound) return "Can't be fixed without the quest scripts.";
                if (plan == null) return _planning != null ? "Working out the new route..." : "There is nothing to improve here. Leave it.";
                return g.Status == GridStatus.Recording
                    ? $"The same walk, recorded again and again: {plan.Before.Count} points where {plan.After.Count} do."
                    : $"{plan.Before.Count - plan.After.Count} of its {plan.Before.Count} points do nothing.";
            }
            if (g.Status == GridStatus.Unused) return "No NPC walks this route.";
            if (g.LosesNpcs)
                return $"Leave it. The NPC takes a shortcut through something in {Count(g.Lost.Count, "place", "places")}, " +
                       "but it doesn't get stuck and there is no easy fix.";
            return "Nothing wrong here.";
        }

        // New links always have a way, so what is left are old stretches with both ends kept.
        static int LeftAfter(GridReport g)
        {
            var kept = new HashSet<int>(g.Fix.After.Select(w => w.Number));
            return g.Lost.Count(l => kept.Contains(l.From) && kept.Contains(l.To));
        }

        void RenderFixButton(GridReport g, GridCleaning plan)
        {
            var buffer = _controller.PendingBuffer;
            if (!_controller.EditModeEnabled) { Wrapped("Turn on Editing, at the top, to fix it."); return; }
            if (buffer == null) return;
            if (buffer.HasWaypointEdits(g.Id)) { Wrapped("You changed this route by hand. Save or undo that first."); return; }

            if (plan.NeedsLook) Wrapped("Compare the green line with the old one first: it may go another way.", Orange);
            // The report can be a moment behind the grid; never use a route made from older waypoints.
            if (Look.MainButton($"Fix this###{_id}ghC", new Vector2(200, 30)) && _running == null && Fingerprint() == _fingerprint)
            {
                var grid = _controller.ZoneGrids.First(z => z.Grid.Id == g.Id).Grid;
                _controller.RecordAction(new GridRewriteAction(grid.Id, grid.ZoneId, plan.Before, plan.FromType, plan.After, plan.ToType));
                _stretch = null;
            }
            ImGui.Text("Green: new. Yellow: old. Red: through walls.");
        }

        void UndoFix(GridRewrite fix) =>
            _controller.RecordAction(new GridRewriteAction(fix.GridId, fix.ZoneId, fix.Current, fix.CurrentType, fix.Original, fix.OriginalType));

        // The new route of a recorded or thinnable grid; null while it's being worked out, or if there is none.
        GridCleaning CleanRoute(GridReport g)
        {
            if (g.Status != GridStatus.Recording && g.Status != GridStatus.Thinnable || !_report.QuestsFound) return null;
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
            return _plan != null && _plan.Saves ? _plan : null;
        }

        // For who wants to know, or to change something by hand.
        public void RenderDetails()
        {
            var g = Report(_selected ?? 0);
            if (g == null) return;
            var plan = PlanFor(g);
            ImGui.Text($"Type: {GridHealthAnalyzer.TypeName(g.Type)}   Spawns: {g.SpawnIds.Count}   Points: {g.Waypoints}");
            if (g.NpcNames.Count > 1) Wrapped("NPCs: " + string.Join(", ", g.NpcNames.Take(6)) + (g.NpcNames.Count > 6 ? ", ..." : ""));
            foreach (var note in g.Notes) Wrapped("- " + note);

            if (plan != null && plan == g.Fix)
            {
                var kept = new HashSet<int>(plan.After.Select(w => w.Number));
                Wrapped("Removes " + string.Join(", ", plan.Before.Where(w => !kept.Contains(w.Number)).Select(w => "#" + w.Number)) + ".");
            }
            else if (plan != null)
            {
                Wrapped($"The new route stays within {plan.Drift:F1} units of the old points.", plan.Strays ? Orange : (Vector4?)null);
                if (plan.FewLaps) Wrapped("The NPC will visit the places in another order.", Orange);
                if (plan.Blocked.Count > 0)
                    Wrapped($"{Count(plan.Blocked.Count, "stretch", "stretches")}, in orange, may lead around a wall another way than before.", Orange);
                if (plan.PausesDropped > 0) Wrapped($"{Count(plan.PausesDropped, "stop", "stops")} that the NPC mostly skipped will go.");
                if (plan.ToType != plan.FromType) Wrapped($"Type becomes: {GridHealthAnalyzer.TypeName(plan.ToType)}");
            }

            if (g.Lost.Count == 0) return;
            ImGui.Text("Goes straight through something:");
            ImGui.BeginChild($"###{_id}ghLost", new Vector2(0, Math.Min(g.Lost.Count, 6) * 18 + 16), true, WindowFlags.Default);
            foreach (var l in g.Lost)
            {
                var on = _stretch == (g.Id, l.From, l.To);
                if (!ImGui.Selectable($"#{l.From} to #{l.To}{Reason(l)}###{_id}ghl{l.From}", on)) continue;
                _stretch = on ? ((int, int, int)?)null : (g.Id, l.From, l.To);
                if (on) continue;
                _controller.GoToNoWay(g.Id, l.From, l.To);
                _picked(false);
            }
            ImGui.EndChild();

            var stretch = g.Lost.FirstOrDefault(l => _stretch == (g.Id, l.From, l.To));
            if (stretch == null) { if (_stretch?.Grid == g.Id) _stretch = null; return; }
            _controller.ShowStretch(g.Id, stretch.From, stretch.To);
            if (ImGui.Button($"Go to #{stretch.From}###{_id}ghLf", new Vector2(90, 22))) GoTo(g.Id, stretch, false);
            ImGui.SameLine();
            if (ImGui.Button($"Go to #{stretch.To}###{_id}ghLt", new Vector2(90, 22))) GoTo(g.Id, stretch, true);
        }

        void GoTo(int gridId, LostStretch l, bool end)
        {
            _controller.GoToStretch(gridId, end ? l.To : l.From, end ? l.From : l.To);
            _picked(false);
        }

        static string Reason(LostStretch l) =>
            l.Why == NoWay.StartOff ? $": #{l.From} is off the ground"
            : l.Why == NoWay.EndOff ? $": #{l.To} is off the ground"
            : l.Why == NoWay.BothOff ? ": both are off the ground"
            : Math.Abs(l.Rise) >= 10 ? $": {Math.Abs(l.Rise):F0} units {(l.Rise > 0 ? "up" : "down")}"
            : "";

        // Fixes everything that is safe to fix without looking at each route.
        void RenderZone()
        {
            PlanZone();
            if (ImGui.Button($"Back to the list###{_id}ghB", new Vector2(200, 22))) { _zoneOpen = false; return; }
            RenderUnsaved();

            // Unseen fixing leans on both checks, so it isn't offered without them.
            if (!_report.QuestsFound) return;
            if (Collider == null) { Wrapped("Can't fix many at once: the zone's walls aren't loaded."); return; }
            if (_zonePlan == null) { ImGui.Text(_zonePlanning != null ? "Working out the new routes..." : "Couldn't work out the new routes."); return; }

            var buffer = _controller.PendingBuffer;
            var ready = _zonePlan.Ready
                .Concat(_zonePlanFor.Grids.Where(g => g.Fix != null && (buffer == null || !buffer.HasWaypointEdits(g.Id))).Select(g => g.Fix))
                .ToList();
            var look = _zonePlan.Look;
            var fresh = _zonePlanFor == _report && _zonePlanning == null && _running == null;
            if (ready.Count > 0)
            {
                Wrapped($"{Count(ready.Count, "route is", "routes are")} safe to fix in one go. Quests, events and boats are never touched.", Green);
                if (!_controller.EditModeEnabled) Wrapped("Turn on Editing, at the top, to fix them.");
                else if (buffer != null && Look.MainButton($"Fix these {ready.Count}###{_id}ghS", new Vector2(200, 30)) &&
                         fresh && Fingerprint() == _fingerprint)
                    StageZone(ready);
            }
            else if (look.Count == 0) ImGui.Text("Nothing left to fix here.", Green);
            if (look.Count > 0) Wrapped($"{Count(look.Count, "needs", "need")} a look first: pick one and compare the lines.", Orange);
            if (_zoneBusy > 0) Wrapped($"{_zoneBusy} left out: you changed them by hand. Save or undo that first.");
            if (_zonePlan.Failed > 0) Wrapped($"{_zonePlan.Failed} couldn't be worked out.", Red);
            if (ready.Count + look.Count == 0) return;

            ImGui.BeginChild($"###{_id}ghZone", new Vector2(0, ImGui.GetContentRegionAvailable().Y), true, WindowFlags.Default);
            foreach (var p in look) RenderZoneRow(p, Orange);
            foreach (var p in ready) RenderZoneRow(p, Green);
            ImGui.EndChild();
        }

        void RenderZoneRow(GridCleaning p, Vector4 color)
        {
            var report = _report.Grids.FirstOrDefault(g => g.Id == p.GridId);
            if (report == null) return;
            ImGui.PushStyleColor(ColorTarget.Text, color);
            var clicked = ImGui.Selectable($"{p.GridId}  {Who(report)}: {State(report).Text}###{_id}ghz{p.GridId}", _selected == p.GridId);
            ImGui.PopStyleColor();
            if (clicked) Open(report.Id);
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

        // Picks the route and shows it in the world, at the first place that gets fixed. A grid without a row
        // can't be selected, so its spawn is, which draws the same path.
        public void Open(int id)
        {
            _controller.ClearSelection();
            var fix = Report(id)?.Fix;
            if (fix != null)
            {
                var kept = new HashSet<int>(fix.After.Select(w => w.Number));
                var first = Report(id).Lost.First(l => !kept.Contains(l.From) || !kept.Contains(l.To));
                _controller.GoToNoWay(id, first.From, first.To);
            }
            else if (_controller.ZoneGrids.Any(z => z.Grid.Id == id))
            {
                _controller.SelectGrid(id);
                _controller.FrameGridSelection();
            }
            else
            {
                var spawn = _controller.SpawnManager.SpawnPoints.FirstOrDefault(sp => sp.Record.Spawn.PathGrid == id);
                if (spawn != null) _flyToSpawn(spawn);
            }
            Selected = id;
            _picked(true);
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
                _stretch = null;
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
            var check = StretchCheck();
            var walk = StretchLength();
            var entries = walk == null ? null : _controller.ZoneGrids
                .GroupBy(z => z.Grid.Id).ToDictionary(z => z.Key, z => z.First().Waypoints.Select(GridCleaner.Copy).ToList());
            _running = Task.Run(() =>
            {
                var scripts = QuestScripts.Load(folder, zone);
                var ids = GridHealthAnalyzer.SpawnedNpcIds(scripts);
                var names = db == null || ids.Count == 0
                    ? new Dictionary<int, string>()
                    : new SpawnRepository(db).GetNpcTypesBatchAsync(ids).GetAwaiter().GetResult().ToDictionary(n => n.Id, n => n.Name);
                // Without a database there is nothing to commit to either.
                var boats = db == null ? new Dictionary<int, string>()
                    : new SpawnRepository(db).GetNpcTypesByRaceAsync(GridHealthAnalyzer.BoatRaces).GetAwaiter().GetResult()
                        .ToDictionary(n => n.Id, n => n.Name);
                var report = GridHealthAnalyzer.Analyze(zone, grids, scripts, names, boats, walls != null ? walls.IsClear : (Func<Vector3, Vector3, bool>)null, check);
                // Without the scripts, nobody knows which grids a quest needs; without the boats, which are boats'.
                if (walk == null || !scripts.Found || db == null) return report;
                foreach (var g in report.Grids.Where(g => g.LosesNpcs && RouteFixer.Allows(g)))
                {
                    var plan = RouteFixer.Plan(g, entries[g.Id], walk);
                    if (plan.Saves) g.Fix = plan;
                }
                return report;
            });
        }

        Func<Vector3, Vector3, NoWay> StretchCheck()
        {
            var paths = _controller.NpcPaths;
            var from = (paths, (object)Collider);
            if (_finder == null || _finderFor != from)
            {
                _finderFor = from;
                _finder = paths?.Zone == _controller.CurrentZoneName ? paths?.NewFinder(Collider) : null;
                _checked = new Dictionary<(Vector3, Vector3), NoWay>();
                _lengths = new Dictionary<(Vector3, Vector3), float?>();
            }
            if (_finder == null) return null;

            var finder = _finder;
            var known = _checked;
            return (a, b) => known.TryGetValue((a, b), out var why) ? why : known[(a, b)] = finder.Check(a, b);
        }

        // Call StretchCheck first: it makes the finder.
        Func<Vector3, Vector3, float?> StretchLength()
        {
            if (_finder == null) return null;
            var finder = _finder;
            var known = _lengths;
            return (a, b) => known.TryGetValue((a, b), out var length) ? length : known[(a, b)] = finder.Length(a, b);
        }

        // Never 0, which means "analyze again".
        int Fingerprint()
        {
            var h = new HashCode();
            h.Add(_controller.CurrentZoneName);
            h.Add(_controller.Settings.QuestsPath);
            h.Add(RuntimeHelpers.GetHashCode(Collider));     // the zone's walls can come in later
            h.Add(_controller.NpcPaths?.Ready == true ? RuntimeHelpers.GetHashCode(_controller.NpcPaths) : 0);   // so can the server's maps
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
                    .Select(w => new GridPoint { Number = w.Number, Position = new Vector3(w.X, w.Y, w.Z), Keep = w.Pause != 0 || w.Centerpoint != 0 })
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

        static void Wrapped(string text, Vector4? color = null) => Look.Wrapped(text, color);
    }
}

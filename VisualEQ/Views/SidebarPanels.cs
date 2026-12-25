using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using VisualEQ.Database.Models;
using VisualEQ.EditSystem;
using VisualEQ.Engine;
using VisualEQ.SpawnSystem;
using VisualEQ.ZonePointSystem;
using static VisualEQ.Engine.Globals;
using LineField = VisualEQ.EditSystem.ZonePointFieldEditAction.Field;
using PointField = VisualEQ.EditSystem.GridEntryFieldEditAction.Field;
using Table = VisualEQ.SpawnSystem.ReferenceDataCache.Table;
using Wildcards = VisualEQ.ZonePointSystem.ZonePointWildcards;

namespace VisualEQ.Views
{
    // What is in the left tabs and on the right side. What most people need comes first, in plain words;
    // the rest is in rows that start closed.
    internal partial class SidebarWidget
    {
        // Closed until clicked. The id keeps it open when the text changes.
        bool Row(string label, string id) => ImGui.CollapsingHeader($"{label}###{Id}{id}", 0);

        // A closed part inside a row. Not indented, so the columns stay in line.
        bool SubRow(string label, string id) => ImGui.TreeNodeEx($"{label}###{Id}{id}", TreeNodeFlags.NoTreePushOnOpen);

        static string Pretty(string name) => string.IsNullOrEmpty(name) ? "?" : name.TrimStart('#').Replace('_', ' ');

        // The next thing goes on the same line if it fits there.
        void Beside(float width)
        {
            var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvailable().X;
            if (ImGui.GetLastItemRectMax().X + 8f + width <= right) ImGui.SameLine();
        }

        // Text that has to fit in a column; the tooltip has all of it.
        static void Cut(string text, float width)
        {
            var shown = text;
            while (shown.Length > 1 && ImGui.GetTextSize(shown == text ? text : shown + "..", 10000f).X > width)
                shown = shown.Substring(0, shown.Length - 1);
            ImGui.Text(shown == text ? text : shown + "..");
            if (shown != text) Look.Tip(text.Trim());
        }

        // A new route has a negative number until it is saved.
        static string RouteName(int id) => id < 0 ? "the new route" : $"route {id}";

        static string Capital(string text) => char.ToUpperInvariant(text[0]) + text.Substring(1);

        static string Points(int n) => n == 1 ? "1 point" : $"{n} points";

        static string Time(int seconds)
        {
            if (seconds < 60) return $"{seconds} s";
            var t = TimeSpan.FromSeconds(seconds);
            return string.Join(" ", new[]
            {
                t.Days > 0 ? $"{t.Days} d" : "", t.Hours > 0 ? $"{t.Hours} h" : "",
                t.Minutes > 0 ? $"{t.Minutes} min" : "", t.Seconds > 0 ? $"{t.Seconds} s" : "",
            }.Where(x => x != ""));
        }

        // True on the second click. `key` tells one thing to delete from the next.
        bool DeleteButton(string label, string key, float width)
        {
            var armed = _deleteArmedFor == key && FrameTime - _deleteArmedAt < DeleteConfirmSeconds;
            if (!armed)
            {
                if (ImGui.Button($"{label}###{Id}del{key}", new Vector2(width, 24)))
                {
                    _deleteArmedFor = key;
                    _deleteArmedAt = FrameTime;
                }
                return false;
            }
            ImGui.PushStyleColor(ColorTarget.Text, Look.Red);
            var sure = ImGui.Button($"Really delete?###{Id}delSure{key}", new Vector2(width, 24));
            ImGui.PopStyleColor();
            if (sure) _deleteArmedFor = null;
            return sure;
        }

        // Search box over the full width with a button to empty it. Returns the text.
        string Search(string id, byte[] buffer, string hint)
        {
            NsimGui.CimguiRaw.igPushItemWidth(-32f);
            ImGui.InputText($"###{Id}{id}", buffer, (uint)buffer.Length, InputTextFlags.Default, null);
            NsimGui.CimguiRaw.igPopItemWidth();
            Look.Tip(hint);
            ImGui.SameLine();
            if (ImGui.Button($"X###{Id}{id}x", new Vector2(24, 0))) Array.Clear(buffer, 0, buffer.Length);
            Look.Tip("Empty the search");
            return ReadBuffer(buffer).Trim();
        }

        // ─── NPCs tab ────────────────────────────────────────────────────────────────

        // Everything that can spawn, one line each, so an NPC that shares its spot is found too. Made again
        // a few times a second: sorting a big zone every frame costs too much.
        sealed class NpcLine
        {
            public SpawnPoint Spawn;
            public int Entry;
            public string Text, Tip;
        }

        List<NpcLine> _npcLines = new List<NpcLine>();
        string _npcLinesFor;
        float _npcLinesUntil;

        List<NpcLine> NpcLines(string filter)
        {
            if (_npcLinesFor == filter && FrameTime < _npcLinesUntil) return _npcLines;
            _npcLinesFor = filter;
            _npcLinesUntil = FrameTime + 0.3f;
            var wanted = filter.Replace('_', ' ');
            _npcLines = new List<NpcLine>();
            foreach (var sp in _view.Controller.SpawnManager.SpawnPoints)
            {
                var entries = sp.Record?.Entries;
                if (entries == null) continue;
                var total = entries.Sum(e => e?.Entry?.Chance ?? 0);
                for (var i = 0; i < entries.Count; i++)
                {
                    var npc = entries[i]?.Npc;
                    if (npc?.Name == null) continue;
                    var name = Pretty(npc.Name);
                    if (wanted != "" && name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var share = entries.Count > 1 && total > 0 ? $", {(entries[i].Entry?.Chance ?? 0) * 100f / total:F0}%" : "";
                    _npcLines.Add(new NpcLine
                    {
                        Spawn = sp,
                        Entry = i,
                        Text = $"{name} (level {npc.Level}{share})###{Id}sl{sp.Record.Spawn.Id}e{i}",
                        Tip = $"Spawn {sp.Record.Spawn.Id}, NPC {npc.Id}" +
                            (entries.Count > 1 ? $"\nOne of {entries.Count} that can spawn here" : ""),
                    });
                }
            }
            _npcLines = _npcLines.OrderBy(l => l.Text, StringComparer.OrdinalIgnoreCase).ToList();
            return _npcLines;
        }

        void RenderNpcTab()
        {
            var ctrl = _view.Controller;
            if (EditingOnly("add an NPC"))
            {
                if (ImGui.Button($"Add NPC...###{Id}slAdd", new Vector2(110, 24))) ctrl.PlaceSpawnInView();
                Look.Tip("Puts a new NPC where you are looking.\nOr hold Ctrl and double-click the ground.");
            }
            var lines = NpcLines(Search("slF", _spawnListFilter, "Search by name"));
            ImGui.Text(lines.Count == 1 ? "1 NPC" : $"{lines.Count} NPCs", Look.Dim);

            ImGui.BeginChild($"###{Id}slList", new Vector2(0, ImGui.GetContentRegionAvailable().Y), true, WindowFlags.Default);
            var picked = ctrl.SpawnManager.Selected;
            foreach (var line in lines)
            {
                var sp = line.Spawn;
                if (sp.IsDirty) ImGui.PushStyleColor(ColorTarget.Text, Look.Orange);
                var clicked = ImGui.Selectable(line.Text, sp == picked && sp.FocusedEntryIndex == line.Entry);
                if (sp.IsDirty) ImGui.PopStyleColor();
                Look.Tip(line.Tip);
                if (clicked) FocusEntryAndFly(sp, line.Entry);
            }
            ImGui.EndChild();
        }

        // Says how to get the buttons back instead of just leaving them out.
        bool EditingOnly(string what)
        {
            if (_view.Controller.EditModeEnabled) return true;
            Look.Wrapped($"Turn on Editing, at the top, to {what}.", Look.Dim);
            return false;
        }

        // ─── Routes tab ──────────────────────────────────────────────────────────────

        void RenderRouteTab()
        {
            var ctrl = _view.Controller;
            if (EditingOnly("make or change a route"))
            {
                if (ImGui.Button($"New route###{Id}glNew", new Vector2(110, 24))) ctrl.CreateNewGridAtCamera();
                Look.Tip("Starts a route on the ground below you");
                ImGui.SameLine();
                var drawing = ctrl.GridModeActive;
                if (Look.Toggle($"{(drawing ? "Stop drawing" : "Draw points")}###{Id}glMode", drawing, new Vector2(110, 24)))
                    ctrl.ToggleGridMode();
                Look.Tip("Double-click the ground to put points there");
                if (drawing)
                    Look.Wrapped((ctrl.SelectedGridId.HasValue
                        ? $"Double-click the ground: each time, {RouteName(ctrl.SelectedGridId.Value)} gets one more point."
                        : "Double-click the ground: this starts a new route.") + " Escape stops it.", Look.Orange);
            }
            _routes.RenderList();
        }

        // From the list, or from an NPC: the route takes the right side, and nothing else stays picked
        // that the Delete key could hit.
        void PickedRoute(bool fromTop)
        {
            _shown = Thing.Route;
            _scrollToTop = fromTop;
            _lastGrid = _view.Controller.SelectedGridId;
        }

        void RenderRoutePanel()
        {
            var ctrl = _view.Controller;
            if (!_routes.Selected.HasValue) return;
            var id = _routes.Selected.Value;
            _routes.RenderPicked();

            var zoneGrid = ctrl.ZoneGrids.FirstOrDefault(g => g.Grid.Id == id);
            var walkers = ctrl.SpawnManager.SpawnPoints.Where(sp => sp.Record.Spawn.PathGrid == id).ToList();
            var points = zoneGrid?.Waypoints ?? walkers.FirstOrDefault()?.Record.Waypoints ?? new List<GridEntry>();

            if (Row($"Points ({points.Count})", "rtPoints"))
            {
                if (points.Count > 0 && ctrl.EditModeEnabled) Look.Wrapped("Click one to change it, or drag it in the zone.", Look.Dim);
                ImGui.BeginChild($"###{Id}rtPointList", new Vector2(0, Math.Min(points.Count, 12) * 18 + 18), true, WindowFlags.Default);
                var ordered = points.OrderBy(p => p.Number).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    var p = ordered[i];
                    var wait = p.Pause > 0 ? $"   waits {Time(p.Pause)}" : "";
                    if (ImGui.Selectable($"{p.Number}:  {p.X:F0}, {p.Y:F0}, {p.Z:F0}{wait}###{Id}rtP{p.Number}") && zoneGrid != null)
                    {
                        ctrl.HideGridPreview();
                        ctrl.GoToStretch(id, p.Number, (i + 1 < ordered.Count ? ordered[i + 1] : ordered[Math.Max(0, i - 1)]).Number);
                    }
                }
                ImGui.EndChild();
            }

            if (Row($"NPCs that walk it ({walkers.Count})", "rtNpcs"))
                foreach (var sp in walkers)
                    if (ImGui.Selectable($"{Pretty(sp.FocusedNpc?.Name)}###{Id}rtN{sp.Record.Spawn.Id}")) FlyToAndSelect(sp);

            if (Row("How it is walked", "rtWalk"))
            {
                if (zoneGrid == null) ImGui.TextWrapped("The grid table has no row for this route, so NPCs don't walk it.");
                else
                {
                    RenderGridTypeCombo(zoneGrid.Grid, ctrl.EditModeEnabled);
                    RenderGridType2Combo(zoneGrid.Grid, ctrl.EditModeEnabled);
                }
            }

            if (Row("Details", "rtMore"))
            {
                ImGui.Text(id < 0 ? "New: it gets its number when you save" : $"Route {id}");
                if (ctrl.PathNote != null) ImGui.TextWrapped(ctrl.PathNote);
                _routes.RenderDetails();
            }
        }

        void BackFromPoint()
        {
            _view.Controller.Engine.WaypointEditor.ClearSelection();
            Hide(Thing.Point);
        }

        void RenderPointPanel()
        {
            var ctrl = _view.Controller;
            var handle = ctrl.Engine.WaypointEditor.Selected;
            var wp = handle.HasValue ? GridActionHelpers.FindWaypoint(ctrl, handle.Value.GridId, handle.Value.Number) : null;
            if (wp == null) { ImGui.Text("This point is gone."); return; }

            var gridId = handle.Value.GridId;
            var number = handle.Value.Number;
            var grid = ctrl.SpawnManager.SpawnPoints.Select(sp => sp.Record.Grid).FirstOrDefault(g => g != null && g.Id == gridId)
                ?? ctrl.ZoneGrids.Select(zg => zg.Grid).FirstOrDefault(g => g != null && g.Id == gridId);
            var editable = ctrl.EditModeEnabled;
            var buffer = ctrl.PendingBuffer;
            var key = EditBuffer.GridEntryKey(gridId, number);
            var isNew = buffer != null && buffer.GridEntryInserts.ContainsKey(key);
            var changed = isNew || buffer != null && buffer.GridEntries.ContainsKey(key);

            ImGui.Text($"Point {number} of {RouteName(gridId)}");
            if (changed) ImGui.Text(isNew ? "New, not saved yet" : "Changed, not saved yet", Look.Orange);
            _routes.WarnIfLocked(gridId);
            if (_routes.Selected != gridId && ctrl.ZoneGrids.Any(g => g.Grid.Id == gridId) &&
                ImGui.Button($"Show the whole route###{Id}wpRoute", new Vector2(180, 24)))
            {
                _routes.Open(gridId);
                return;
            }
            ImGui.Spacing();

            ImGui.Text(editable ? "Position (or drag it in the zone)" : "Position");
            const float width = 80f;
            NsimGui.CimguiRaw.igPushItemWidth(width);
            RenderWpFloatField(gridId, number, PointField.X, "x", () => wp.X, v => wp.X = v, editable);
            ImGui.SameLine();
            RenderWpFloatField(gridId, number, PointField.Y, "y", () => wp.Y, v => wp.Y = v, editable);
            ImGui.SameLine();
            RenderWpFloatField(gridId, number, PointField.Z, "z", () => wp.Z, v => wp.Z = v, editable);
            NsimGui.CimguiRaw.igPopItemWidth();
            ImGui.Spacing();

            ImGui.Text("Waits here (seconds)");
            RenderWpIntField(gridId, number, PointField.Pause, "", () => wp.Pause, v => wp.Pause = v, editable);
            ImGui.Spacing();

            ImGui.Text("Facing when it gets here");
            RenderWpHeading(gridId, number, wp, editable);

            if (editable)
            {
                ImGui.Spacing();
                RenderWaypointAddButton(gridId, grid?.ZoneId ?? 0, wp);
                ImGui.SameLine();
                if (DeleteButton("Delete", "wp" + key, 110))
                    ctrl.RecordAction(new GridEntryDeleteAction(gridId, grid?.ZoneId ?? 0, wp, isNew));
            }
            ImGui.Spacing();
            if (!Row("Advanced", "wpMore")) return;
            RenderWpCenterpointCheckbox(gridId, number, wp, editable);
            if (editable) RenderWaypointSnapToWater(gridId, number, wp);
        }

        // ─── Zone lines tab ──────────────────────────────────────────────────────────

        static bool IsBox(ZonePoint line) => line.Row.UseNewZoning == 0;

        void RenderLineTab()
        {
            var ctrl = _view.Controller;
            if (EditingOnly("add a zone line"))
            {
                var drawBox = ctrl.ActiveCreation == Controller.CreationMode.DrawBox;
                var drawPlane = ctrl.ActiveCreation == Controller.CreationMode.DrawPlane;
                var size = new Vector2((ImGui.GetContentRegionAvailable().X - 8f) / 2f, 24);

                void Draw(string label, bool on, Controller.CreationMode mode, string tip)
                {
                    if (Look.Toggle($"{(on ? "Stop drawing" : label)}###{Id}zpDraw{mode}", on, size))
                    {
                        if (on) ctrl.CancelCreation();
                        else ctrl.EnterCreationMode(mode);
                    }
                    Look.Tip(tip);
                }

                Draw("Draw a box", drawBox, Controller.CreationMode.DrawBox, "For a door or portal: drag over the ground");
                ImGui.SameLine();
                Draw("Draw a wall", drawPlane, Controller.CreationMode.DrawPlane, "For the edge of an outdoor zone: drag a line over the ground");
                if (ImGui.Button($"Box here###{Id}zpNewBox", size)) ctrl.CreateZonePoint(0);
                Look.Tip("A box where you are now");
                ImGui.SameLine();
                if (ImGui.Button($"Wall here###{Id}zpNewPlane", size)) ctrl.CreateZonePoint(1);
                Look.Tip("A wall where you are now");
                if (drawBox || drawPlane)
                    Look.Wrapped($"Hold the left button and drag {(drawBox ? "a box" : "a line")} on the ground. Escape stops it.", Look.Orange);
            }

            var lines = ctrl.ZonePointManager.ZonePoints;
            var arrivals = ctrl.ZonePointManager.IncomingPoints;
            var picked = ctrl.ZonePointManager.Selected;
            ImGui.BeginChild($"###{Id}zpList", new Vector2(0, ImGui.GetContentRegionAvailable().Y), true, WindowFlags.Default);
            ImGui.Text($"Out of this zone ({lines.Count})", Look.Dim);
            foreach (var line in lines)
            {
                var (state, color) = LineState(line);
                var isNew = line.IsPendingInsert ? ", new" : "";
                Item(line, $"To {line.Row.TargetZone} ({(IsBox(line) ? "box" : "wall")}{isNew}){(state == null ? "" : ": " + state)}",
                    line.IsDirty || line.IsPendingInsert ? Look.Orange : color, $"Line {line.Row.Id}");
            }
            ImGui.Spacing();
            ImGui.Text($"Into this zone ({arrivals.Count})", Look.Dim);
            foreach (var line in arrivals)
                Item(line, $"From {line.Row.Zone}", line.IsDirty ? Look.Orange : (Vector4?)null, $"Line {line.Row.Id}: players land here");
            ImGui.EndChild();

            void Item(ZonePoint line, string text, Vector4? color, string tip)
            {
                if (color.HasValue) ImGui.PushStyleColor(ColorTarget.Text, color.Value);
                var clicked = ImGui.Selectable($"{text}###{Id}zpItem{line.Row.Id}", ReferenceEquals(line, picked));
                if (color.HasValue) ImGui.PopStyleColor();
                Look.Tip(tip);
                if (clicked) FlyToZonePoint(line);
            }
        }

        // What is wrong with a line; null when it is fine.
        (string Text, Vector4? Color) LineState(ZonePoint line) =>
            _view.Controller.BadWall(line) != null ? ("doesn't work as a wall", Look.Red)
            : _view.Controller.SandwichResults.ContainsKey(line.Row.Id) ? ("lands in another line", Look.Red)
            : line.Health == ZonePointHealth.Red ? ("never works", Look.Red)
            : ((string)null, (Vector4?)null);

        // To where the players of a line land, or from there to the line. True: another zone may open now.
        bool OtherEndButton(ZonePoint zp)
        {
            var ctrl = _view.Controller;
            var zone = zp.IsIncoming ? zp.Row.Zone : zp.Row.TargetZone;
            if (string.IsNullOrEmpty(zone)) return false;
            var here = !zp.IsIncoming && zp.SameZone;
            if (!here && !ctrl.Assets.HasZone(zone))
            {
                Look.Wrapped($"Your EverQuest folder has no zone \"{zone}\".", Look.Dim);
                return false;
            }
            var label = zp.IsIncoming ? "See where they come from"
                : !ctrl.LandingShown(zp) ? "See where they land"
                : IsBox(zp) ? "Back to the box" : "Back to the wall";
            var clicked = ImGui.Button($"{label}###{Id}zpEnd", new Vector2(200, 24));
            if (!here) Look.Tip($"Opens {zone}");
            if (!clicked) return false;
            FinishEdits();
            ctrl.GoToOtherEnd(zp);
            return !here;
        }

        void RenderLinePanel()
        {
            var ctrl = _view.Controller;
            var zp = ctrl.ZonePointManager.Selected;
            if (zp == null) return;
            var editable = ctrl.EditModeEnabled;
            var row = zp.Row;

            ImGui.Text(zp.IsIncoming ? $"Players from {row.Zone} land here" : $"Takes players to {row.TargetZone}");
            if (zp.IsPendingInsert) ImGui.Text("New, not saved yet", Look.Orange);
            else if (zp.IsDirty) ImGui.Text("Changed, not saved yet", Look.Orange);
            if (OtherEndButton(zp)) return;
            ImGui.Spacing();

            if (zp.IsIncoming)
            {
                ImGui.Text($"Lands at {row.TargetX:F1}, {row.TargetY:F1}, {row.TargetZ:F1}{(editable ? " (drag it in the zone)" : "")}");
                ImGui.Spacing();
                if (editable) ImGui.Text("Facing on arrival (0 to 511)");
                RenderIncomingHeadingSlider(zp, editable);
                ImGui.Spacing();
                if (Row("Details", "zpInMore"))
                {
                    ImGui.Text($"Line {row.Id}");
                    ImGui.Text($"In {row.Zone} it is at {row.X:F1}, {row.Y:F1}, {row.Z:F1}");
                    ImGui.TextWrapped($"Everything else about it is changed in {row.Zone}.");
                }
                return;
            }

            var bad = ctrl.BadWall(zp);
            if (bad != null)
            {
                Look.Wrapped(bad.WrongWay
                    ? $"This wall faces the wrong way. It sends off people who are inside {row.Zone}, and not those who leave."
                    : $"This wall also sends off people in another part of {row.Zone}: it has no end behind it.", Look.Red);
                if (bad.Boxes == null)
                    Look.Wrapped("A wall can't be made to work here. Use a box instead, just past the wall: see Shape and size.");
                else
                {
                    var boxes = bad.Boxes.Count == 1 ? "a box" : $"{bad.Boxes.Count} boxes";
                    Look.Wrapped($"A wall can't be made to work here, but {boxes} in the same place can.");
                    if (editable && Look.MainButton($"Use {boxes} instead###{Id}zpWrong", new Vector2(200, 26))) ctrl.TurnWallIntoBoxes(zp);
                    if (!editable) Look.Wrapped("Turn on Editing to fix it.", Look.Dim);
                }
                ImGui.Spacing();
            }
            // A wall over there that leads back here: moving the landing is seldom the answer.
            if (ctrl.SandwichResults.TryGetValue(row.Id, out var sandwich) && sandwich.OffendingRow.UseNewZoning != 0 &&
                string.Equals(sandwich.OffendingRow.TargetZone, row.Zone, StringComparison.OrdinalIgnoreCase))
            {
                Look.Wrapped($"Players land where the wall in {row.TargetZone} sends them straight back.", Look.Red);
                Look.Wrapped($"Open {row.TargetZone} and look at its wall to {row.Zone} first: if it doesn't work as a wall, it says so and you can fix it there.");
                if (editable && ImGui.Button($"Move the landing 50 units away###{Id}zpSw", new Vector2(260, 26)))
                    ctrl.ShiftLandingAwayFromSandwich(row.Id);
                ImGui.Spacing();
            }
            else if (ctrl.SandwichResults.ContainsKey(row.Id))
            {
                Look.Wrapped($"Players land inside a line of {row.TargetZone} that sends them on to " +
                    $"{sandwich.OffendingRow.TargetZone ?? "?"} at once.", Look.Red);
                // Then the box is often on another floor, and moving the landing could put players in a wall.
                var noLimit = sandwich.OffendingRow.UseNewZoning == 0 && sandwich.OffendingRow.MaxZDiff == 0;
                if (noLimit)
                    Look.Wrapped($"That line is a box with no height limit. If players land above or below it, limit its height in {row.TargetZone} " +
                        "instead of moving the landing.");
                if (editable && Look.Toggle($"Move the landing 50 units away###{Id}zpSw", !noLimit, new Vector2(260, 26)))
                    ctrl.ShiftLandingAwayFromSandwich(row.Id);
                ImGui.Spacing();
            }
            if (zp.Health == ZonePointHealth.Red)
                Look.Wrapped("It is at 0, 0, 0, so it never works. Drag it to its place.", Look.Red);

            RenderTargetZoneField(zp, editable);
            ImGui.Spacing();
            ImGui.Text("Lands at");
            bool keepX = zp.KeepsX, keepY = zp.KeepsY, keepZ = zp.KeepsZ;
            RenderLandingField(zp, "x", LineField.TargetX, () => row.TargetX, v => row.TargetX = v, keepX, editable);
            RenderLandingField(zp, "y", LineField.TargetY, () => row.TargetY, v => row.TargetY = v, keepY, editable);
            RenderLandingField(zp, "z", LineField.TargetZ, () => row.TargetZ, v => row.TargetZ = v, keepZ, editable);
            if (!IsBox(zp) && (!keepX && Wildcards.IsWildcard(row.TargetX) || !keepY && Wildcards.IsWildcard(row.TargetY) || Wildcards.IsWildcard(row.TargetZ)))
                Look.Wrapped("999999 only works for a box. Type a real number.", Look.Red);
            ImGui.Spacing();
            // Not RenderFloatField: the row has half of what the client's /loc shows.
            RenderOwnedHeadingSlider(zp, editable);
            if (editable)
            {
                ImGui.Spacing();
                if (zp.CanDuplicate)
                {
                    if (ImGui.Button($"Duplicate###{Id}zpDup", new Vector2(130, 24)))
                    {
                        FinishEdits();
                        ctrl.DuplicateSelectedBox();
                        return;
                    }
                    Look.Tip("Puts the same box next to it (Ctrl+D)");
                    ImGui.SameLine();
                }
                if (DeleteButton("Delete", "zp" + row.Id, 130)) { ctrl.DeleteSelectedZonePoint(); return; }
            }
            ImGui.Spacing();

            if (Row("Shape and size" + (!IsBox(zp) ? "" : row.MaxZDiff == 0 ? " (no height limit)" : $" (height {row.MaxZDiff})"), "zpShape"))
            {
                RenderModeRadios(zp, editable);
                Look.Wrapped("A box is for a door or portal, a wall for the edge of an outdoor zone.", Look.Dim);
                ImGui.Text($"At {row.X:F1}, {row.Y:F1}, {row.Z:F1}");
                if (IsBox(zp))
                {
                    ImGui.Text($"Width: {row.Zrange} to each side");
                    RenderBoxHeight(zp, editable);
                }
                if (editable) Look.Wrapped(IsBox(zp)
                    ? "Drag it in the zone to move it. Drag a corner cross to change the width, the top or bottom cross for the height."
                    : "Drag it in the zone to move or resize it.", Look.Dim);
                if (!IsBox(zp))
                {
                    var axis = row.UseNewZoning == 1 ? "Y" : "X";
                    ImGui.Text($"The wall runs along {axis}:");
                    RenderFloatField(zp, LineField.MinVert, "from (MinVert)", () => row.MinVert, v => row.MinVert = v, editable);
                    RenderFloatField(zp, LineField.MaxVert, "to (MaxVert)", () => row.MaxVert, v => row.MaxVert = v, editable);
                    RenderFloatField(zp, LineField.CenterPoint, "CenterPoint", () => row.CenterPoint, v => row.CenterPoint = v, editable);
                    Look.Wrapped("Both 0: it runs through the whole zone.", Look.Dim);
                }
            }
            var kept = (keepX ? "X" : "") + (keepY ? "Y" : "") + (keepZ ? "Z" : "");
            if (Row("Keep the player's position" + (kept == "" ? "" : $" ({string.Join(", ", kept.ToCharArray())})"), "zpKeep"))
            {
                Look.Wrapped("Ticked: the player has the same number on the other side as here. For zones that lie side by side.", Look.Dim);
                // Only what the server looks at: a wall keeps nothing but the place along it.
                if (IsBox(zp) || row.UseNewZoning == 2)
                    RenderKeepCheckbox(zp, "keep X", LineField.KeepX, row.KeepX, LineField.TargetX, row.TargetX, keepX, editable);
                if (IsBox(zp) || row.UseNewZoning == 1)
                    RenderKeepCheckbox(zp, "keep Y", LineField.KeepY, row.KeepY, LineField.TargetY, row.TargetY, keepY, editable);
                if (IsBox(zp))
                    RenderKeepCheckbox(zp, "keep Z", LineField.KeepZ, row.KeepZ, LineField.TargetZ, row.TargetZ, keepZ, editable);
                else
                    Look.Wrapped($"That is the place along the wall. Not ticked: as far from the middle (CenterPoint) as here, " +
                        $"if {row.TargetZone} has a wall paired with this one.", Look.Dim);
            }
            if (Row("Details", "zpMore"))
            {
                ImGui.Text(zp.IsPendingInsert ? "It gets its number when you save" : $"Line {row.Id}");
                ImGui.TextWrapped(
                    kept != "" && (zp.Health == ZonePointHealth.Green || zp.Health == ZonePointHealth.Yellow) ? "The player keeps part of the position on the other side."
                    : zp.Health == ZonePointHealth.Green || zp.Health == ZonePointHealth.Yellow ? "It starts and ends at fixed places."
                    : zp.Health == ZonePointHealth.Purple ? "It covers a whole side of the zone, or catches players who fall through."
                    : "It is at 0, 0, 0 and never works.");
            }
        }

        // ─── The picked NPC ──────────────────────────────────────────────────────────

        void RenderNpcPanel()
        {
            var ctrl = _view.Controller;
            var sp = _view.SelectedSpawn;
            if (sp == null) return;
            var editable = ctrl.EditModeEnabled;
            var spawn = sp.Record.Spawn;
            var npc = sp.FocusedNpc;

            if (npc == null) ImGui.TextWrapped("This spawn has no NPC. Add one under \"Who spawns here\".");
            else
            {
                ImGui.Text(Pretty(npc.Name) + (string.IsNullOrEmpty(npc.LastName) ? "" : $" ({npc.LastName})"));
                ImGui.Text($"Level {npc.Level} {SpawnInfoLookups.RaceName(npc.Race)} {SpawnInfoLookups.ClassName(npc.Class)}", Look.Dim);
            }
            if (sp.IsPlaceholder) Look.Wrapped("You see a stand-in: this NPC's own model isn't in your client.", Look.Dim);
            var at = sp.Model.Position;     // X and Y are the other way around in the scene
            if (spawn.Id < 0) ImGui.Text("New, not saved yet", Look.Orange);
            else if (sp.IsDirty)
            {
                var was = sp.OriginalPosition;
                var moved = new Vector3(at.Y - was.Y, at.X - was.X, at.Z - was.Z);
                Look.Wrapped(moved.Length() < 0.05f ? "Changed, not saved yet"
                    : $"Moved by {moved.X:+0.#;-0.#;0}, {moved.Y:+0.#;-0.#;0}, {moved.Z:+0.#;-0.#;0}. Not saved yet.", Look.Orange);
            }
            ImGui.Spacing();

            string note = null;
            var details = npc == null ? null : NpcDetails(npc.Id, out note);
            if (details != null && editable)
            {
                var groups = _npcUsageFetchedForId == npc.Id ? _npcUsageCount : 0;
                if (groups > 1 || ctrl.SpawnManager.SpawnPoints.Any(o => o != sp && o.Record.Entries.Any(e => e?.Npc?.Id == npc.Id)))
                    Look.Wrapped("This NPC spawns in more than one place. What you change about the NPC itself changes in all of them.", Look.Orange);
                if (groups > 1) CopyNpcButton(details);
                NpcText(npc.Id, "name", "Name", _npcNameBuf, () => details.Name, v => details.Name = v, true);
                NpcInt(npc.Id, "level", "Level", () => details.Level, v => details.Level = v, true, 1, 127);
            }

            if (editable) RenderSpawnPositionFields(sp);
            else ImGui.Text($"Position: {at.Y:F1}, {at.X:F1}, {at.Z:F1}");
            if (editable) RenderHeadingSlider(sp);
            else ImGui.Text($"Facing: {sp.CurrentHeading:F0}");
            if (editable) RenderSpawnPathGridPicker(sp);
            else ImGui.Text(spawn.PathGrid == 0 ? "Stands still" : $"Walks route {spawn.PathGrid} ({Points(sp.Record.Waypoints.Count)})");
            if (spawn.PathGrid != 0)
            {
                if (ImGui.Button($"Show this route###{Id}siRoute", new Vector2(150, 24))) { _routes.Open(spawn.PathGrid); return; }
                if (ctrl.PathNote != null && ctrl.PathNoteIsBad) Look.Wrapped(ctrl.PathNote, Look.Dim);
            }
            ImGui.Text($"Comes back after {Time(spawn.RespawnTime)}{(spawn.Variance > 0 ? $", give or take {Time(spawn.Variance)}" : "")}");

            if (editable)
            {
                ImGui.Spacing();
                if (ImGui.Button($"Duplicate###{Id}spDup", new Vector2(130, 24))) ctrl.DuplicateSelectedSpawn();
                Look.Tip("Puts the same spawn next to it (Ctrl+D)");
                ImGui.SameLine();
                if (DeleteButton("Delete", "sp" + spawn.Id, 130)) { ctrl.DeleteSelectedSpawn(); return; }
                Look.Tip("Removes this spawn (Delete key)");
            }
            ImGui.Spacing();

            var others = Math.Max(sp.Record.Entries.Count, 1) + Math.Max((sp.StackSiblings?.Count ?? 1) - 1, 0);
            if (Row($"Who spawns here ({others})", "ndWho"))
            {
                RenderVariants(sp);
                RenderStack(sp);
            }
            if (npc == null) return;
            if (details == null) { ImGui.TextWrapped(note); return; }

            // Tighter boxes, or the numbers don't fit three to a line.
            ImGui.PushStyleVar(StyleVar.FramePadding, new Vector2(4, 3));
            if (Row("Looks", "ndVis")) NpcLooks(npc.Id, details, editable);
            if (Row("Combat", "ndCombat"))
            {
                NpcCombat(npc.Id, details, editable);
                NpcEnumCombo(npc.Id, "class", "Class", () => details.Class, v => details.Class = v, _npcClassVals, _npcClassLabels, editable);
                NpcEnumCombo(npc.Id, "bodytype", "Body type", () => details.BodyType, v => details.BodyType = v, _npcBodyTypeVals, _npcBodyTypeLabels, editable);
                if (SubRow("Stats and resistances", "ndStats")) NpcAttributes(npc.Id, details, editable);
                if (SubRow("Special abilities", "ndSA"))
                {
                    NpcSpecialAbilitiesEditor(npc.Id, () => details.SpecialAbilities, v => details.SpecialAbilities = v, editable);
                    // The server moved this old column into special_abilities long ago, so it is only shown.
                    ImGui.Text($"npcspecialattks (old): {(string.IsNullOrEmpty(details.NpcSpecialAttks) ? "none" : details.NpcSpecialAttks)}");
                }
                if (SubRow("Scaling and experience", "ndScale")) NpcScaling(npc.Id, details, editable);
                if (SubRow("While charmed", "ndCharm"))
                {
                    Look.Wrapped("Without a value here, it keeps its own.", Look.Dim);
                    NpcCharm(npc.Id, details, editable);
                }
            }
            if (Row("Behavior", "ndAI")) NpcBehavior(npc.Id, details, editable);
            if (Row("Factions", "ndFacE"))
            {
                NpcIdPicker(npc.Id, "npc_faction_id", "Faction set", Table.NpcFaction, () => details.NpcFactionId, editable);
                NpcInt(npc.Id, "faction_amount", "Faction amount", () => details.FactionAmount, v => details.FactionAmount = v, editable);
                NpcFactionEntriesEditor(npc.Id, details.NpcFactionId, editable);
            }
            if (Row("Loot", "ndLoot"))
            {
                NpcIdPicker(npc.Id, "loottable_id", "Loot table", Table.LootTable, () => details.LoottableId, editable);
                NpcNullableInt(npc.Id, "skip_global_loot", "Skip global loot", () => details.SkipGlobalLoot, v => details.SkipGlobalLoot = v, editable);
                NpcLootEditor(npc.Id, details.LoottableId, editable);
            }
            if (Row("Spells and shop", "ndRef")) NpcSpellsAndShop(npc.Id, details, editable);
            if (Row("Advanced", "ndMore"))
            {
                ImGui.Text($"Spawn {spawn.Id}   Group {spawn.SpawnGroupId}   NPC {npc.Id}");
                ImGui.TextWrapped($"Group name: {spawn.SpawnGroupName}");
                ImGui.Text($"Version {details.Version}   PEQ id {details.PeqId}");
                if (_npcUsageFetchedForId == npc.Id) ImGui.Text($"In {(_npcUsageCount == 1 ? "1 spawn group" : $"{_npcUsageCount} spawn groups")}");
                else LoadingText("Counting its spawn groups");
                if (editable && !(_npcUsageFetchedForId == npc.Id && _npcUsageCount > 1)) CopyNpcButton(details);
                if (editable) RenderSpawnSnapToWater(sp);
            }
            ImGui.PopStyleVar();
        }

        // Not the same as Duplicate, which makes a second spawn of the same NPC.
        void CopyNpcButton(NpcTypeFull npc)
        {
            if (ImGui.Button($"Make a separate copy...###{Id}ndDup{npc.Id}", new Vector2(200, 24)))
                RequestDuplicateForSelectedSpawn(npc.Id, npc.Name);
            Look.Tip("So you can change the NPC here and leave the others as they are");
        }

        // The whole npc_types row with the unsaved changes in it. Null while it's loading or when there is
        // none; `note` says which.
        NpcTypeFull NpcDetails(int npcId, out string note)
        {
            note = null;
            MaintainNpcDetailsFetch(npcId);
            if (_npcDetailsInFlightForId == npcId) note = $"Loading the rest {Spinner()}";
            else if (_npcDetailsFetchedForId == npcId && _npcDetailsError != null) note = $"Couldn't load the rest: {_npcDetailsError}";
            else if (_npcDetailsData == null || _npcDetailsData.Id != npcId) note = "This NPC isn't in the database.";
            if (note != null) return null;
            MaintainDisplayedNpc(npcId);
            if (_displayedNpc == null) note = "Loading the rest";
            return _displayedNpc;
        }

        // The NPCs that share this spot. The server draws one of them each time. Its "chance" is a weight:
        // 50/50 and 1/1 are the same.
        void RenderVariants(SpawnPoint sp)
        {
            var entries = sp.Record?.Entries;
            if (entries == null) return;
            var editing = _view.Controller.EditModeEnabled;
            var focus = sp.FocusedEntryIndex >= 0 && sp.FocusedEntryIndex < entries.Count ? sp.FocusedEntryIndex : 0;
            var total = entries.Sum(e => e?.Entry?.Chance ?? 0);

            if (entries.Count > 1)
            {
                Look.Wrapped("The server picks one of these each time. Click one to see and change it.", Look.Dim);
                if (ImGui.Button($"< Previous###{Id}spEntPrev", new Vector2(110, 22))) SetSpawnFocus(sp, (focus - 1 + entries.Count) % entries.Count);
                ImGui.SameLine();
                if (ImGui.Button($"Next >###{Id}spEntNext", new Vector2(110, 22))) SetSpawnFocus(sp, (focus + 1) % entries.Count);
            }
            else Look.Wrapped("Always the same NPC.", Look.Dim);

            if (editing)
            {
                // In the order of the list: sorting would give a box another id while its number is typed.
                for (var i = 0; i < entries.Count; i++)
                    if (entries[i]?.Entry != null) RenderSpawnEntryEditableRow(sp, entries[i], i, total, focus);
                if (ImGui.Button($"Add an NPC to this spawn...###{Id}spEntAdd", new Vector2(240, 24))) BeginNpcPickerForAddToSpawngroup(sp);
                return;
            }
            foreach (var i in Enumerable.Range(0, entries.Count).OrderByDescending(i => entries[i]?.Entry?.Chance ?? 0))
            {
                var npc = entries[i]?.Npc;
                var share = total > 0 ? (entries[i]?.Entry?.Chance ?? 0) * 100f / total : 0f;
                if (ImGui.Selectable($"{share,3:F0}%  {Pretty(npc?.Name)} (level {npc?.Level})###{Id}spEnt{i}", i == focus)) SetSpawnFocus(sp, i);
            }
        }

        // Spawns at exactly the same place, which stand inside each other here.
        void RenderStack(SpawnPoint sp)
        {
            var stack = sp.StackSiblings;
            if (stack == null || stack.Count <= 1) return;
            ImGui.Separator();
            Look.Wrapped($"{stack.Count} spawns are at exactly this place:", Look.Dim);
            var at = Math.Max(0, stack.ToList().IndexOf(sp));
            void Go(SpawnPoint other) => _view.Controller.SpawnManager.Select(other.Model);
            if (ImGui.Button($"< Previous###{Id}spStackPrev", new Vector2(110, 22))) Go(stack[(at - 1 + stack.Count) % stack.Count]);
            ImGui.SameLine();
            if (ImGui.Button($"Next >###{Id}spStackNext", new Vector2(110, 22))) Go(stack[(at + 1) % stack.Count]);
            foreach (var other in stack.ToList())
                if (ImGui.Selectable($"{Pretty(other.FocusedNpc?.Name)} (spawn {other.Record.Spawn.Id})###{Id}spStack{other.Record.Spawn.Id}", other == sp))
                    Go(other);
        }

        void NpcLooks(int npcId, NpcTypeFull n, bool editable)
        {
            NpcText(npcId, "lastname", "Last name", _npcLastNameBuf, () => n.LastName, v => n.LastName = v, editable);
            NpcEnumCombo(npcId, "race", "Race", () => n.Race, v => n.Race = v, _npcRaceVals, _npcRaceLabels, editable);
            NpcEnumCombo(npcId, "gender", "Gender", () => n.Gender, v => n.Gender = v, _npcGenderVals, _npcGenderLabels, editable);
            NpcFloat(npcId, "size", "Size", () => n.Size, v => n.Size = v, editable);
            // These three change the model in the zone at once.
            var cell = ImGui.GetContentRegionAvailable().X / 3f;
            const float input = 50f;
            NpcIntInline(npcId, "texture", "Armor", () => n.Texture, v => n.Texture = v, editable, input, 0, 15);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "helmtexture", "Helmet", () => n.HelmTexture, v => n.HelmTexture = v, editable, input, 0, 15);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "face", "Face", () => n.Face, v => n.Face = v, editable, input, 0, 15);

            if (!SubRow("Not used by this client", "ndVisMore")) return;
            ImGui.TextWrapped($"Extra: arm {n.ArmTexture}  bracer {n.BracerTexture}  hand {n.HandTexture}  leg {n.LegTexture}  feet {n.FeetTexture}");
            ImGui.TextWrapped($"Weapons: d_melee1 {n.DMeleeTexture1}   d_melee2 {n.DMeleeTexture2}   ammo {n.AmmoIdfile ?? ""}");
            ImGui.TextWrapped($"Melee types: prim {SpawnInfoLookups.MeleeTypeName(n.PrimMeleeType)} ({n.PrimMeleeType})  sec {SpawnInfoLookups.MeleeTypeName(n.SecMeleeType)} ({n.SecMeleeType})  ranged {SpawnInfoLookups.MeleeTypeName(n.RangedType)} ({n.RangedType})");
            ImGui.TextWrapped($"Model {n.Model}   HerosForge {n.HerosForgeModel}   Light {n.Light}");
            ImGui.TextWrapped($"Luclin: hair {n.LuclinHairstyle}/{n.LuclinHaircolor}   eyes {n.LuclinEyecolor}/{n.LuclinEyecolor2}   beard {n.LuclinBeard}/{n.LuclinBeardcolor}");
            ImGui.TextWrapped($"Drakkin: heritage {n.DrakkinHeritage}  tattoo {n.DrakkinTattoo}  details {n.DrakkinDetails}");
            ImGui.TextWrapped($"Armor tint: id {n.ArmortintId}   RGB ({n.ArmortintRed},{n.ArmortintGreen},{n.ArmortintBlue})");
        }

        void NpcBehavior(int npcId, NpcTypeFull n, bool editable)
        {
            var half = ImGui.GetContentRegionAvailable().X / 2f;
            const float input = 50f;
            NpcIntInline(npcId, "aggroradius", "Aggro range", () => n.AggroRadius, v => n.AggroRadius = v, editable, input, 0);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "assistradius", "Assist range", () => n.AssistRadius, v => n.AssistRadius = v, editable, input, 0);
            NpcIntInline(npcId, "npc_aggro", "Attacks NPCs", () => n.NpcAggro, v => n.NpcAggro = v, editable, input);
            ImGui.SameLine(half);
            NpcCheckbox(npcId, "always_aggro", "Always aggressive", () => n.AlwaysAggro, v => n.AlwaysAggro = v, editable);
            NpcFloatInline(npcId, "runspeed", "Run speed", () => n.Runspeed, v => n.Runspeed = v, editable, input);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "walkspeed", "Walk speed", () => n.Walkspeed, v => n.Walkspeed = v, editable, input, 0);
            NpcIntInline(npcId, "see_invis", "Sees invis", () => n.SeeInvis, v => n.SeeInvis = v, editable, input);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "see_invis_undead", "Sees undead inv.", () => n.SeeInvisUndead, v => n.SeeInvisUndead = v, editable, input);
            NpcIntInline(npcId, "see_hide", "Sees hide", () => n.SeeHide, v => n.SeeHide = v, editable, input);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "see_improved_hide", "Sees impr. hide", () => n.SeeImprovedHide, v => n.SeeImprovedHide = v, editable, input);
            NpcIntInline(npcId, "underwater", "Underwater", () => n.Underwater, v => n.Underwater = v, editable, input);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "spawn_limit", "Spawn limit", () => n.SpawnLimit, v => n.SpawnLimit = v, editable, input, 0);
            NpcIntInline(npcId, "qglobal", "Qglobal", () => n.Qglobal, v => n.Qglobal = v, editable, input);
            ImGui.SameLine(half);
            NpcIntInline(npcId, "emoteid", "Emote id", () => n.EmoteId, v => n.EmoteId = v, editable, input);

            NpcEnumCombo(npcId, "stuck_behavior", "When it is stuck", () => n.StuckBehavior, v => n.StuckBehavior = v, _npcStuckVals, _npcStuckLabels, editable);
            NpcEnumCombo(npcId, "flymode", "Moves by", () => n.Flymode, v => n.Flymode = v, _npcFlymodeVals, _npcFlymodeLabels, editable);
            NpcNullableIntInline(npcId, "rare_spawn", "Rare spawn", () => n.RareSpawn, v => n.RareSpawn = v, editable, 130f, 60f);

            if (!SubRow("Flags", "ndFlags")) return;
            const float flag = 170f;
            NpcCheckbox(npcId, "findable", "findable", () => n.Findable, v => n.Findable = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "trackable", "trackable", () => n.Trackable, v => n.Trackable = v, editable);
            NpcCheckbox(npcId, "show_name", "show_name", () => n.ShowName, v => n.ShowName = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "no_target_hotkey", "no_target_hotkey", () => n.NoTargetHotkey, v => n.NoTargetHotkey = v, editable);
            NpcCheckbox(npcId, "untargetable", "untargetable", () => n.Untargetable, v => n.Untargetable = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "raid_target", "raid_target", () => n.RaidTarget, v => n.RaidTarget = v, editable);
            NpcCheckbox(npcId, "private_corpse", "private_corpse", () => n.PrivateCorpse, v => n.PrivateCorpse = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "unique_spawn_by_name", "unique_spawn_by_name", () => n.UniqueSpawnByName, v => n.UniqueSpawnByName = v, editable);
            NpcCheckbox(npcId, "unique_", "unique", () => n.Unique, v => n.Unique = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "fixed", "fixed", () => n.Fixed, v => n.Fixed = v, editable);
            NpcCheckbox(npcId, "ignore_despawn", "ignore_despawn", () => n.IgnoreDespawn, v => n.IgnoreDespawn = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "isbot", "isbot", () => n.IsBot, v => n.IsBot = v, editable);
            NpcCheckbox(npcId, "isquest", "isquest", () => n.IsQuest, v => n.IsQuest = v, editable);
            ImGui.SameLine(flag);
            NpcCheckbox(npcId, "exclude", "exclude", () => n.Exclude, v => n.Exclude = v, editable);
        }

        void NpcSpellsAndShop(int npcId, NpcTypeFull n, bool editable)
        {
            NpcIdPicker(npcId, "npc_spells_id", "Spell set", Table.NpcSpellSet, () => n.NpcSpellsId, editable);
            NpcIdPicker(npcId, "npc_spells_effects_id", "Spell effects set", Table.NpcSpellEffectSet, () => n.NpcSpellsEffectsId, editable);
            NpcIdPicker(npcId, "merchant_id", "Merchant", Table.Merchant, () => n.MerchantId, editable);
            NpcInt(npcId, "greed", "Greed", () => n.Greed, v => n.Greed = v, editable);
            NpcCheckbox(npcId, "keeps_sold_items", "Keeps what players sell", () => n.KeepsSoldItems, v => n.KeepsSoldItems = v, editable);
            NpcCheckbox(npcId, "is_parcel_merchant", "Parcel merchant", () => n.IsParcelMerchant, v => n.IsParcelMerchant = v, editable);
            NpcCheckbox(npcId, "multiquest_enabled", "Multiquest", () => n.MultiquestEnabled, v => n.MultiquestEnabled = v, editable);
            NpcInt(npcId, "alt_currency_id", "Alternate currency id", () => n.AltCurrencyId, v => n.AltCurrencyId = v, editable);
            NpcInt(npcId, "adventure_template_id", "Adventure template id", () => n.AdventureTemplateId, v => n.AdventureTemplateId = v, editable);
            NpcNullableInt(npcId, "trap_template", "Trap template", () => n.TrapTemplate, v => n.TrapTemplate = v, editable);
        }

        void NpcCombat(int npcId, NpcTypeFull n, bool editable)
        {
            var cell = ImGui.GetContentRegionAvailable().X / 3f;
            var input = cell - 72f;
            NpcLongInline(npcId, "hp",   "HP",   () => n.Hp,   v => n.Hp   = v, editable, input);
            ImGui.SameLine(cell);
            NpcLongInline(npcId, "mana", "Mana", () => n.Mana, v => n.Mana = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcIntInline (npcId, "AC",   "AC",   () => n.Ac,   v => n.Ac   = v, editable, input);

            NpcIntInline(npcId, "ATK",  "ATK",   () => n.Atk,       v => n.Atk       = v, editable, input);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "Accuracy",  "Accur", () => n.Accuracy,  v => n.Accuracy  = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "Avoidance", "Avoid", () => n.Avoidance, v => n.Avoidance = v, editable, input);

            NpcIntInline(npcId, "mindmg", "Min dmg", () => n.MinDmg, v => n.MinDmg = v, editable, input, 0);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "maxdmg", "Max dmg", () => n.MaxDmg, v => n.MaxDmg = v, editable, input, 0);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "attack_delay", "Atk dly", () => n.AttackDelay, v => n.AttackDelay = v, editable, input, 0);

            NpcIntInline  (npcId, "attack_count", "Atk cnt", () => n.AttackCount, v => n.AttackCount = v, editable, input);
            ImGui.SameLine(cell);
            NpcFloatInline(npcId, "attack_speed", "Atk spd", () => n.AttackSpeed, v => n.AttackSpeed = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcIntInline  (npcId, "slow_mitigation", "Slow mit", () => n.SlowMitigation, v => n.SlowMitigation = v, editable, input);

            NpcIntInline (npcId, "heroic_strikethrough", "Heroic ST", () => n.HeroicStrikethrough, v => n.HeroicStrikethrough = v, editable, input);
            ImGui.SameLine(cell);
            NpcLongInline(npcId, "hp_regen_rate",        "HP/tick",   () => n.HpRegenRate,         v => n.HpRegenRate         = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcLongInline(npcId, "hp_regen_per_second",  "HP/sec",    () => n.HpRegenPerSecond,    v => n.HpRegenPerSecond    = v, editable, input);

            NpcLongInline(npcId, "mana_regen_rate",      "Mana/tick", () => n.ManaRegenRate,       v => n.ManaRegenRate       = v, editable, input);
        }

        void NpcAttributes(int npcId, NpcTypeFull n, bool editable)
        {
            var cell = ImGui.GetContentRegionAvailable().X / 4f;
            var input = cell - 44f;
            NpcIntInline(npcId, "STR",  "STR", () => n.Str,  v => n.Str  = v, editable, input, 0);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "STA",  "STA", () => n.Sta,  v => n.Sta  = v, editable, input, 0);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "DEX",  "DEX", () => n.Dex,  v => n.Dex  = v, editable, input, 0);
            ImGui.SameLine(cell * 3);
            NpcIntInline(npcId, "AGI",  "AGI", () => n.Agi,  v => n.Agi  = v, editable, input, 0);

            NpcIntInline(npcId, "_INT", "INT", () => n.Int_, v => n.Int_ = v, editable, input, 0);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "WIS",  "WIS", () => n.Wis,  v => n.Wis  = v, editable, input, 0);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "CHA",  "CHA", () => n.Cha,  v => n.Cha  = v, editable, input, 0);

            NpcIntInline(npcId, "MR", "MR", () => n.MR, v => n.MR = v, editable, input);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "CR", "CR", () => n.CR, v => n.CR = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "DR", "DR", () => n.DR, v => n.DR = v, editable, input);
            ImGui.SameLine(cell * 3);
            NpcIntInline(npcId, "FR", "FR", () => n.FR, v => n.FR = v, editable, input);

            NpcIntInline(npcId, "PR", "PR", () => n.PR, v => n.PR = v, editable, input);
            ImGui.SameLine(cell);
            NpcIntInline(npcId, "Corrup", "Corr", () => n.Corrup, v => n.Corrup = v, editable, input);
            ImGui.SameLine(cell * 2);
            NpcIntInline(npcId, "PhR",    "PhR",  () => n.PhR,    v => n.PhR    = v, editable, input, 0);
        }

        void NpcScaling(int npcId, NpcTypeFull n, bool editable)
        {
            NpcInt(npcId, "scalerate",  "Scale rate", () => n.Scalerate,  v => n.Scalerate  = v, editable);
            NpcFloat(npcId, "spellscale", "Spell scale", () => n.Spellscale, v => n.Spellscale = v, editable, "F1");
            NpcFloat(npcId, "healscale",  "Heal scale",  () => n.Healscale,  v => n.Healscale  = v, editable, "F1");
            NpcInt(npcId, "exp_mod",    "Exp mod",   () => n.ExpMod,   v => n.ExpMod   = v, editable);
            NpcInt(npcId, "maxlevel",   "Max level", () => n.Maxlevel, v => n.Maxlevel = v, editable, 0, 127);
        }

        void NpcCharm(int npcId, NpcTypeFull n, bool editable)
        {
            const float CharmLabelWidth = 180f;
            const float CharmInputWidth = 60f;
            NpcNullableIntInline(npcId, "charm_ac",               "Charm AC",                () => n.CharmAc,               v => n.CharmAc               = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_atk",              "Charm ATK",               () => n.CharmAtk,              v => n.CharmAtk              = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_min_dmg",          "Charm min damage",        () => n.CharmMinDmg,           v => n.CharmMinDmg           = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_max_dmg",          "Charm max damage",        () => n.CharmMaxDmg,           v => n.CharmMaxDmg           = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_attack_delay",     "Charm attack delay",      () => n.CharmAttackDelay,      v => n.CharmAttackDelay      = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_accuracy_rating",  "Charm accuracy rating",   () => n.CharmAccuracyRating,   v => n.CharmAccuracyRating   = v, editable, CharmLabelWidth, CharmInputWidth);
            NpcNullableIntInline(npcId, "charm_avoidance_rating", "Charm avoidance rating",  () => n.CharmAvoidanceRating,  v => n.CharmAvoidanceRating  = v, editable, CharmLabelWidth, CharmInputWidth);
        }

        // A model that is not one of the database's spawns.
        void RenderModelPanel()
        {
            ImGui.TextWrapped("This model isn't a spawn from the database, so there is nothing to save about it.");
            // The scene has X and Y the other way around.
            ImGui.Text($"Position: {_view.PosY}, {_view.PosX}, {_view.PosZ}");
            if (_view.Controller.EditModeEnabled) Look.Wrapped("Drag it in the zone to move it.", Look.Dim);
        }
    }
}

using System;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using NsimGui;
using VisualEQ.Database.Models;
using VisualEQ.EditSystem;
using VisualEQ.Engine;
using VisualEQ.SpawnSystem;

namespace VisualEQ.Views
{
    // How the picked NPC moves: not, along a route, or about in an area. The last two are drawn in the zone.
    internal partial class SidebarWidget
    {
        static readonly string[] Movements = { "Stands still", "Walks a route", "Wanders in an area" };

        // "Walks a route" was picked for this spawn, but no route yet.
        int? _routeWantedFor;

        void RenderMovement(SpawnPoint sp, bool editable)
        {
            var ctrl = _view.Controller;
            var spawn = sp.Record.Spawn;
            var area = ctrl.AreaOf(sp);
            var known = ctrl.AreaKnown(sp);
            var now = area.IsOn || ctrl.DrawingArea ? 2 : spawn.PathGrid != 0 || _routeWantedFor == spawn.Id ? 1 : 0;

            if (editable && known)
            {
                ImGui.Text("Movement");
                var picked = now;
                if (ImGui.Combo($"###{Id}siMove{spawn.Id}", ref picked, Movements) && picked != now)
                {
                    FinishEdits();
                    ctrl.StopDrawingArea();
                    _routeWantedFor = picked == 1 ? spawn.Id : (int?)null;
                    if (picked == 0) ctrl.StopWandering(sp, 0);
                    else if (picked == 1) ctrl.StopWandering(sp, spawn.PathGrid);
                    else if (!ctrl.WanderAgain(sp)) ctrl.StartDrawingArea();
                    return;
                }
            }
            else ImGui.Text(now == 1 ? $"Walks route {spawn.PathGrid} ({Points(sp.Record.Waypoints.Count)})" : Movements[now]);

            if (now == 1)
            {
                if (editable) RenderSpawnPathGridPicker(sp);
                if (spawn.PathGrid != 0 && ImGui.Button($"Show this route###{Id}siRoute", new Vector2(150, 24)))
                {
                    _routes.Open(spawn.PathGrid);
                    return;
                }
                if (ctrl.PathNote != null && ctrl.PathNoteIsBad) Look.Wrapped(ctrl.PathNote, Look.Dim);
            }
            if (now == 2) RenderArea(sp, area, editable && known);
        }

        void RenderArea(SpawnPoint sp, WanderArea area, bool editable)
        {
            var ctrl = _view.Controller;
            var drawing = ctrl.DrawingArea;

            var others = area.IsOn ? ctrl.SharesArea(sp).Count + area.Elsewhere : 0;
            if (editable && others > 0)
                Look.Wrapped(others == 1 ? "1 other spawn uses this area. It changes for both." : $"{others} other spawns use this area. It changes for all of them.", Look.Orange);
            if (area.IsOn && !area.HasSize) Look.Wrapped("Its area has no size, so it always goes to the same spot.", Look.Red);
            else if (area.IsOn)
            {
                if (ctrl.SpawnsOutside(sp))
                {
                    Look.Wrapped("It spawns outside its area, so it walks off as soon as it appears.", Look.Red);
                    if (editable && !drawing && Look.MainButton($"Fit the area around it###{Id}siFit", new Vector2(200, 24)))
                    {
                        FinishEdits();
                        ctrl.FitAreaAround(sp);
                    }
                }
                AreaText(sp);
            }

            if (editable)
            {
                if (Look.Toggle($"{(drawing ? "Stop drawing" : area.IsOn ? "Draw a new area" : "Draw the area")}###{Id}siDraw", drawing, new Vector2(150, 24)))
                {
                    FinishEdits();
                    if (drawing) ctrl.StopDrawingArea();
                    else ctrl.StartDrawingArea();
                }
                if (drawing) Look.Wrapped("Drag on the ground, corner to corner.", Look.Orange);
                else if (area.IsOn && area.HasSize) Look.Tip("Or drag the white handles: the corners to resize it, the one in the middle to move it");
            }
            if (area.IsOn && sp.Record.Spawn.PathGrid != 0)
                Look.Wrapped($"It also has route {sp.Record.Spawn.PathGrid}. The server ignores that while it wanders.", Look.Dim);
        }

        // What the colors on the ground say.
        void AreaText(SpawnPoint sp)
        {
            var ctrl = _view.Controller;
            var area = ctrl.AreaOf(sp);
            if (!ctrl.Settings.ShowPathGrids)
            {
                Look.Wrapped("The area isn't shown. Turn on \"Routes and areas\" under View.", Look.Dim);
                return;
            }
            var map = ctrl.WanderMapOf(sp);
            if (map == null)
            {
                var error = ctrl.NpcPaths?.Error;
                Look.Wrapped(error != null ? $"Where it can walk isn't known: {error}." : $"Looking where it can walk {Spinner()}", Look.Dim);
                return;
            }
            const float Some = 0.004f, Much = 0.05f;     // the edge of a cliff or a rock is nothing to warn about
            if (map.NoWay > Much) Look.Wrapped("It has no way to the red part. When it picks a spot there, it goes straight through the walls.", Look.Red);
            if (map.TooFar > 0.1f) Look.Wrapped("The area is so big that the server doesn't always find a way through it. A smaller one works better.", Look.Red);
            if (map.NoGround > Some) Look.Wrapped("Part of the area has no ground.", Look.Red);
            if (map.Swims) Look.Wrapped(map.Water > Some ? "It swims, and stays in the water." : "It swims, and can reach all of it.", Look.Dim);
            else if (map.Water > Some) Look.Wrapped("It never stops in the water.", Look.Dim);
            if (!map.Swims && map.NoWay > Some && map.NoWay <= Much) Look.Wrapped("It can reach nearly all of it. The red bits have no way in.", Look.Dim);
            else if (!map.Swims && map.Water <= Some && map.NoWay <= Some && map.TooFar <= 0.1f && map.NoGround <= Some) Look.Wrapped("It can reach all of it.", Look.Dim);
            ImGui.Text($"Area: {area.Width:F0} by {area.Height:F0}", Look.Dim);
        }

        // The closed rows, with those of the rest of the panel.
        void RenderAreaRows(SpawnPoint sp, bool editable)
        {
            var ctrl = _view.Controller;
            var area = ctrl.AreaOf(sp);
            if (!area.IsOn) return;
            if (Row("How it wanders", "ndWander")) RenderWandering(sp, area, editable && ctrl.AreaKnown(sp));

            var shares = ctrl.SharesArea(sp);
            if (shares.Count + area.Elsewhere == 0 || !Row($"Who shares it ({shares.Count + area.Elsewhere})", "ndShares")) return;
            SpawnPoint clicked = null;
            foreach (var other in shares)
            {
                var at = other.Model.Position;
                if (ImGui.Selectable($"{Pretty(other.FocusedNpc?.Name)}, at {at.Y:F0}, {at.X:F0}###{Id}share{other.Record.Spawn.Id}", false)) clicked = other;
            }
            if (area.Elsewhere > 0) ImGui.Text($"And {area.Elsewhere} in other zones", Look.Dim);
            if (clicked == null) return;
            FinishEdits();
            ctrl.SpawnManager.Select(clicked.Model);
            ctrl.FrameSelection();
        }

        // What is typed or dragged now: the area before that, and the field.
        WanderArea _areaBefore;
        SpawnPoint _areaSpawn;
        string _areaField;

        void TryAreaField(SpawnPoint sp, string field, Action<WanderArea> change)
        {
            if (_areaBefore != null && (_areaField != field || _areaSpawn != sp)) FinishAreaEdit();
            var area = _view.Controller.AreaOf(sp);
            if (_areaBefore == null) (_areaBefore, _areaSpawn, _areaField) = (area, sp, field);
            var to = area.Clone();
            change(to);
            _view.Controller.TryArea(sp, to);
        }

        void FinishAreaEdit()
        {
            if (_areaBefore == null) return;
            var (before, sp, field) = (_areaBefore, _areaSpawn, _areaField);
            _areaBefore = null;
            _view.Controller.ChangeArea(sp, $"Changed {field} of", before);
        }

        void RenderWandering(SpawnPoint sp, WanderArea area, bool editable)
        {
            void Number(string label, string field, float value, string format, Action<WanderArea, float> set, string tip)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.Text(label);
                ImGui.SameLine(DoorLabel + 40f);
                if (!editable)
                {
                    ImGui.Text(value.ToString("0.#"));
                    return;
                }
                CimguiRaw.igPushItemWidth(90f);
                var typed = value;
                if (ImGui.DragFloat($"###{Id}wa{field}", ref typed, 0f, 0f, format == "%.0f" ? 1f : 0.1f, format, 1f) && typed != value)
                    TryAreaField(sp, field, a => set(a, typed));
                CimguiRaw.igPopItemWidth();
                Look.Tip(tip + "\nDrag to change it, or double-click to type");
            }
            int Milliseconds(float seconds) => (int)(Math.Min(86400f, Math.Max(0f, MathF.Round(seconds, 1))) * 1000f);

            Number("Waits at least (seconds)", "the waits", area.MinDelay / 1000f, "%.1f", (a, v) => a.MinDelay = Milliseconds(v), "After every walk it stays a while, a different time each time");
            Number("Waits at most (seconds)", "the longest wait", area.Delay / 1000f, "%.1f", (a, v) => a.Delay = Milliseconds(v), "After every walk it stays a while, a different time each time");
            if (!area.WaitVaries)
                Look.Wrapped($"With these numbers the server always waits {WanderArea.FixedWait / 1000} seconds. For other waits, the first has to be above 0 and the second higher.", Look.Dim);

            var anywhere = area.GoesAnywhere;
            if (!editable) ImGui.Text(anywhere ? "Goes anywhere in the area at once" : $"Goes up to {area.Dist:F0} at a time");
            else
            {
                if (ImGui.Checkbox($"Goes anywhere in the area at once###{Id}waAny", ref anywhere))
                {
                    FinishEdits();
                    _view.Controller.ChangeArea(sp, "Changed how far it goes, of", a => a.Dist = MathF.Ceiling(anywhere ? a.LongestSide : Math.Max(5f, a.LongestSide / 4f)));
                }
                Look.Tip("Off: it stays near where it is, and gets around in small steps");
                if (!area.GoesAnywhere || _areaBefore != null && _areaField == "how far it goes")
                    Number("Goes at most", "how far it goes", area.Dist, "%.0f", (a, v) => a.Dist = Math.Max(1f, MathF.Round(v)), "How far away its next spot can be");
            }
        }

        // The handles of the area, above everything in the zone, so that a hill can't hide them.
        void DrawAreaHandles(Gui gui, Vector2 viewMin, Vector2 viewMax)
        {
            var editor = _view.Controller.Engine.AreaEditor;
            var handles = editor.Handles();
            if (handles.Length == 0) return;
            var mouse = ImGui.GetMousePos() * gui.Scale;
            var over = editor.Live != null ? null : editor.HandleAt((int)mouse.X, (int)mouse.Y);
            var draw = ImGui.GetOverlayDrawList();
            draw.PushClipRect(viewMin, viewMax, false);
            for (var i = 0; i < handles.Length; i++)
            {
                if (!(editor.OnScreen(handles[i]) is Vector2 at)) continue;
                at /= gui.Scale;
                if (i == AreaEditor.Middle && editor.OnScreen(handles[i] - new Vector3(0, 0, AreaEditor.MiddleLift)) is Vector2 foot)
                    draw.AddLine(at, foot / gui.Scale, 0xC0FFFFFFu, 2f);
                var half = new Vector2(over == i ? 8f : 6f);
                var round = i == AreaEditor.Middle ? half.X : 0f;
                draw.AddRectFilled(at - half - Vector2.One, at + half + Vector2.One, 0xFF202020u, round);
                draw.AddRectFilled(at - half, at + half, over == i ? 0xFF46ADFFu : 0xFFFFFFFFu, round);
            }
            draw.PopClipRect();
        }

        void RenderPendingAreaRow(Controller ctrl, int groupId, AreaEdit edit)
        {
            var (from, to) = (edit.Original, edit.Current);
            string Size(WanderArea a) => $"{a.Width:F0} by {a.Height:F0}";
            var moved = (from.MinX, from.MaxX, from.MinY, from.MaxY) != (to.MinX, to.MaxX, to.MinY, to.MaxY);
            var what = !to.IsOn ? "doesn't wander any more"
                : !from.IsOn ? $"wanders in an area of {Size(to)}"
                : moved ? Size(from) == Size(to) ? "area moved" : $"area {Size(from)}, now {Size(to)}"
                : "wanders in another way";
            if (ImGui.Button($"Take back###{Id}pcRevA{groupId}", new Vector2(90, 22))) ctrl.RevertArea(groupId);
            ImGui.SameLine();
            ImGui.TextWrapped($"{Pretty(edit.DisplayName)}: {what}");
        }
    }
}

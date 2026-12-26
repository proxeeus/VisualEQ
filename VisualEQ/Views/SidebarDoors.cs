using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using VisualEQ.Database.Models;
using VisualEQ.DoorSystem;
using VisualEQ.EditSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Views
{
    // The Doors tab and the panel of the picked door.
    internal partial class SidebarWidget
    {
        // ─── Doors tab ───────────────────────────────────────────────────────────────

        sealed class DoorLine
        {
            public ZoneDoor Door;
            public string Group, Text, Tip;
            public Vector4? Color;
        }

        static readonly string[] DoorGroups =
            { "Something is wrong", "Teleporters", "Doors", "Levers and buttons", "Traps", "Things", "Not seen by players" };

        readonly byte[] _doorSearch = new byte[64], _doorModelSearch = new byte[64];
        List<DoorLine> _doorLines = new List<DoorLine>();
        string _doorLinesFor;
        float _doorLinesUntil;
        bool _addingDoor;

        // Made again a few times a second, like the NPCs.
        List<DoorLine> DoorLines(string filter)
        {
            if (_doorLinesFor == filter && FrameTime < _doorLinesUntil) return _doorLines;
            _doorLinesFor = filter;
            _doorLinesUntil = FrameTime + 0.3f;
            var ctrl = _view.Controller;
            _doorLines = ctrl.DoorManager.Doors.Select(door =>
            {
                var problem = DoorHealth.ProblemOf(door, ctrl.DoorManager, ctrl.Assets);
                var to = !door.LeadsSomewhere ? "" : door.LandsHere ? $": to {door.Row.DestX:F0}, {door.Row.DestY:F0}, {door.Row.DestZ:F0}" : $": to {door.Row.DestZone}";
                return new DoorLine
                {
                    Door = door,
                    Group = problem != null ? DoorGroups[0] : GroupOf(door),
                    Text = $"{door.Title}{(problem != null ? ": " + problem.Value.Short : to)}###{Id}dl{door.Row.Id}",
                    Tip = door.What + (door.Row.KeyItem > 0 ? $"\nNeeds {KeyName(door.Row.KeyItem)}" : ""),
                    Color = door.IsDirty ? Look.Orange : problem != null ? Look.Red : (Vector4?)null,
                };
            }).Where(l => filter == "" || Has(l.Text.Substring(0, l.Text.IndexOf("###", StringComparison.Ordinal))) || Has(l.Tip) || Has(l.Group))
                .OrderBy(l => Array.IndexOf(DoorGroups, l.Group)).ThenBy(l => l.Door.Row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Door.Row.DoorId).ToList();
            return _doorLines;

            bool Has(string text) => text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string GroupOf(ZoneDoor door)
        {
            if (DoorKind.IsUnseen(door.Row)) return "Not seen by players";
            if (door.LeadsSomewhere) return "Teleporters";
            switch (door.Kind.In)
            {
                case DoorKind.Group.Doors:
                case DoorKind.Group.Sliding:
                case DoorKind.Group.Rising: return "Doors";
                case DoorKind.Group.Switches: return "Levers and buttons";
                case DoorKind.Group.Traps: return "Traps";
                default: return "Things";
            }
        }

        void RenderDoorTab()
        {
            var ctrl = _view.Controller;
            if (!EditingOnly("add a door")) _addingDoor = false;
            else if (Look.Toggle($"{(_addingDoor ? "Cancel" : "Add a door...")}###{Id}doorAdd", _addingDoor, new Vector2(130, 24)))
            {
                _addingDoor = !_addingDoor;
                Array.Clear(_doorModelSearch, 0, _doorModelSearch.Length);
            }
            if (_addingDoor)
            {
                ImGui.Text("How should it look?");
                var model = ModelList("doorAddM", null, ImGui.GetContentRegionAvailable().Y);
                if (model == null) return;
                _addingDoor = false;
                ctrl.AddNewDoor(model);
                return;
            }

            var lines = DoorLines(Search("doorSearch", _doorSearch, "Search by model, number, key or what it does"));
            ImGui.BeginChild($"###{Id}doorList", new Vector2(0, ImGui.GetContentRegionAvailable().Y), true, WindowFlags.Default);
            if (ctrl.DoorManager.Doors.Count == 0) ImGui.Text("This zone has no doors.", Look.Dim);
            else if (lines.Count == 0) ImGui.Text("Nothing found.", Look.Dim);
            string group = null;
            ZoneDoor clicked = null;
            foreach (var line in lines)
            {
                if (group != line.Group)
                {
                    if (group != null) ImGui.Spacing();
                    group = line.Group;
                    ImGui.Text($"{group} ({lines.Count(l => l.Group == group)})", Look.Dim);
                }
                if (line.Color.HasValue) ImGui.PushStyleColor(ColorTarget.Text, line.Color.Value);
                if (ImGui.Selectable(line.Text, ReferenceEquals(line.Door, ctrl.DoorManager.Selected))) clicked = line.Door;
                if (line.Color.HasValue) ImGui.PopStyleColor();
                Look.Tip(line.Tip);
            }
            ImGui.EndChild();
            if (clicked != null) GoToDoor(clicked);
        }

        void GoToDoor(ZoneDoor door)
        {
            FinishEdits();
            _view.Controller.DoorManager.Select(door);
            _view.Controller.FrameDoor(door);
        }

        // The models of the zone's files. Others (IT66) can be typed in full. Returns the clicked one.
        string ModelList(string id, string current, float height)
        {
            var models = _view.Controller.DoorModels;
            var filter = Search(id, _doorModelSearch, "Search by the name of the model");
            string picked = null;
            ImGui.BeginChild($"###{Id}{id}L", new Vector2(0, Math.Max(100, height - 60)), true, WindowFlags.Default);
            if (models != null)
            {
                var shown = models.Own.Where(m => filter == "" || m.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (filter != "" && models.Has(filter) && !shown.Contains(filter, StringComparer.OrdinalIgnoreCase)) shown.Insert(0, filter.ToUpperInvariant());
                foreach (var model in shown)
                    if (ImGui.Selectable($"{model}###{Id}{id}{model}", string.Equals(model, current, StringComparison.OrdinalIgnoreCase))) picked = model;
                if (shown.Count == 0) ImGui.Text("Nothing found.", Look.Dim);
            }
            ImGui.EndChild();
            return picked;
        }

        // ─── One door ────────────────────────────────────────────────────────────────

        // The list that is open under a button of the panel.
        enum DoorChoice { None, Kind, Model, Opens }
        DoorChoice _doorChoice;
        void CloseDoorChoice() => _doorChoice = DoorChoice.None;

        const float DoorLabel = 130f;

        // What is typed or dragged now: the door before that, and the field.
        Door _doorBefore;
        string _doorField;
        readonly Dictionary<string, (int Door, string Shown, byte[] Buffer)> _doorTexts = new Dictionary<string, (int, string, byte[])>();

        void TryDoorField(ZoneDoor door, string field, Action<Door> change)
        {
            if (_doorBefore != null && (_doorField != field || _doorBefore.Id != door.Row.Id)) FinishDoorEdit();
            if (_doorBefore == null) (_doorBefore, _doorField) = (door.Row, field);
            var row = door.Row.Clone();
            change(row);
            _view.Controller.TryDoor(door, row);
        }

        // One change for the whole time a field was used.
        void FinishDoorEdit()
        {
            if (_doorBefore == null) return;
            var (before, field) = (_doorBefore, _doorField);
            _doorBefore = null;
            var door = _view.Controller.DoorManager.Find(before.Id);
            if (door != null) _view.Controller.ChangeDoor(before, $"Changed the {field} of", door.Row);
        }

        // For buttons and lists, which change something at once.
        void ChangeDoor(ZoneDoor door, string field, Action<Door> change)
        {
            FinishEdits();
            _view.Controller.ChangeDoor(door, $"Changed the {field} of", change);
        }

        // What fits into the column, or into what the server sends of it.
        static int Within(float value, int min, int max) => (int)Math.Min(max, Math.Max(min, MathF.Round(value)));

        // The label of a field; its control comes right after.
        void DoorFieldLabel(string label)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(label);
            ImGui.SameLine(DoorLabel);
        }

        void DoorNumber(ZoneDoor door, string label, string field, float value, Action<Door, float> set, bool editable, string format = "%.1f", string tip = null, float width = -1f)
        {
            DoorFieldLabel(label);
            if (!editable)
            {
                ImGui.Text(format == "%.0f" ? value.ToString("F0") : value.ToString("F1"));
                return;
            }
            NsimGui.CimguiRaw.igPushItemWidth(width);
            var typed = value;
            if (ImGui.DragFloat($"###{Id}df{field}", ref typed, 0f, 0f, format == "%.0f" ? 1f : 0.1f, format, 1f) && typed != value)
                TryDoorField(door, field, row => set(row, format == "%.0f" ? MathF.Round(typed) : typed));
            NsimGui.CimguiRaw.igPopItemWidth();
            Look.Tip((tip == null ? "" : tip + "\n") + "Drag to change it, or double-click to type");
        }

        void DoorText(ZoneDoor door, string label, string field, string value, Action<Door, string> set, bool editable, string tip = null)
        {
            DoorFieldLabel(label);
            if (!editable)
            {
                ImGui.Text(value == "" ? "-" : value);
                return;
            }
            // The text in the box stays as it is while somebody types there.
            var typing = _doorBefore != null && _doorField == field;
            if (!_doorTexts.TryGetValue(field, out var box) || box.Door != door.Row.Id || !typing && box.Shown != value)
            {
                var buffer = new byte[field == "destination" ? 33 : 101];
                var bytes = System.Text.Encoding.UTF8.GetBytes(value);
                Array.Copy(bytes, buffer, Math.Min(bytes.Length, buffer.Length - 1));
                _doorTexts[field] = box = (door.Row.Id, value, buffer);
            }
            NsimGui.CimguiRaw.igPushItemWidth(-1f);
            ImGui.InputText($"###{Id}dt{field}", box.Buffer, (uint)box.Buffer.Length, InputTextFlags.Default, null);
            NsimGui.CimguiRaw.igPopItemWidth();
            if (tip != null) Look.Tip(tip);
            var text = ReadBuffer(box.Buffer).Trim();
            if (text == box.Shown) return;
            _doorTexts[field] = (door.Row.Id, text, box.Buffer);
            TryDoorField(door, field, row => set(row, text));
        }

        // A button that shows the value and opens a list under it.
        void DoorPick(string label, string value, DoorChoice choice, bool editable)
        {
            DoorFieldLabel(label);
            if (!editable)
            {
                ImGui.Text(value);
                return;
            }
            if (!Look.Toggle($"{value}###{Id}dp{choice}", _doorChoice == choice, new Vector2(ImGui.GetContentRegionAvailable().X, 24))) return;
            FinishEdits();
            Array.Clear(_doorModelSearch, 0, _doorModelSearch.Length);
            _doorChoice = _doorChoice == choice ? DoorChoice.None : choice;
        }

        void DoorTick(ZoneDoor door, string label, string field, bool value, Action<Door, bool> set, bool editable, string tip = null)
        {
            if (!editable)
            {
                ImGui.Text($"{label}: {(value ? "yes" : "no")}");
                return;
            }
            var ticked = value;
            if (ImGui.Checkbox($"{label}###{Id}dc{field}", ref ticked) && ticked != value) ChangeDoor(door, field, row => set(row, ticked));
            if (tip != null) Look.Tip(tip);
        }

        string KeyName(int item) => _view.Controller.KeyNames.TryGetValue(item, out var name) ? name : $"item {item}";

        void RenderDoorPanel()
        {
            var ctrl = _view.Controller;
            var doors = ctrl.DoorManager;
            var door = doors.Selected;
            if (door == null) return;
            var row = door.Row;
            var kind = door.Kind;
            var editable = ctrl.EditModeEnabled;

            ImGui.Text($"{door.What} {row.Name}");
            // Always there, so nothing below moves away from the mouse with the first change.
            ImGui.Text($"Door {row.DoorId}{(door.Saved == null ? ", new, not saved yet" : door.IsDirty ? ", changed, not saved yet" : "")}", door.IsDirty ? Look.Orange : Look.Dim);
            var problem = DoorHealth.ProblemOf(door, doors, ctrl.Assets);
            if (problem != null) Look.Wrapped(problem.Value.Long, Look.Red);

            if (door.LeadsSomewhere && (door.LandsHere || ctrl.Assets.HasZone(row.DestZone)))
            {
                if (ImGui.Button($"{(ctrl.DoorLandingShown(door) ? "Back to the teleporter" : "See where it leads")}###{Id}doorEnd", new Vector2(200, 24)))
                {
                    FinishEdits();
                    ctrl.GoToDoorLanding(door);
                    return;
                }
                if (!door.LandsHere) Look.Tip($"Opens {row.DestZone}");
            }
            if (kind.Moves)
            {
                var open = door.ShownOpen;
                var label = kind.Spins ? open ? "Stop it" : "Show it moving" : door.StartsOpen ? open ? "Show it open" : "Show it closed" : open ? "Show it closed" : "Show it open";
                if (ImGui.Button($"{label}###{Id}doorShow", new Vector2(200, 24))) door.ShowOpen(!open);
                Look.Tip("Only here: nothing is changed");
            }
            ImGui.Spacing();

            DoorPick("What it does", door.What, DoorChoice.Kind, editable);
            if (_doorChoice == DoorChoice.Kind && editable) RenderDoorKinds(door);
            DoorPick("Model", row.Name == "" ? "none" : row.Name, DoorChoice.Model, editable);
            if (_doorChoice == DoorChoice.Model && editable)
            {
                var model = ModelList("doorModel", row.Name, 280);
                if (model != null && !string.Equals(model, row.Name, StringComparison.OrdinalIgnoreCase))
                    ChangeDoor(door, "model", r => r.Name = model);
            }
            if (kind.Param != null)
                DoorNumber(door, kind.Param.Split(" (")[0], "distance", row.DoorParam, (r, v) => r.DoorParam = Within(v, -32768, 32767), editable, "%.0f", kind.Param);
            DoorNumber(door, "Facing", "facing", row.Heading, (r, v) => r.Heading = (v % 512 + 512) % 512, editable, "%.0f", "512 is a full turn", ImGui.GetContentRegionAvailable().X - DoorLabel - 90f);
            if (editable)
            {
                ImGui.SameLine();
                if (ImGui.Button($"Turn 90°###{Id}doorTurn", new Vector2(80, 0))) ChangeDoor(door, "facing", r => r.Heading = (r.Heading + 128) % 512);
            }

            if (DoorKind.IsUnseen(row))
                Look.Wrapped(kind.IsEffect ? "A spell effect, such as a flame. The frame shows where it is." : "Players don't see it and walk through it. The frame shows where it is.", Look.Dim);

            if (kind.Teleports)
            {
                ImGui.Spacing();
                DoorText(door, "Leads to zone", "destination", ZoneDoor.IsNowhere(row.DestZone) ? "" : row.DestZone, (r, v) => r.DestZone = v == "" ? "NONE" : v, editable,
                    "The short name of the zone, such as freporte. Empty: nowhere");
                if (!door.LeadsSomewhere) Look.Wrapped("It leads nowhere by itself. A quest script may do something when a player clicks it.", Look.Dim);
                if (door.LeadsSomewhere)
                {
                    DoorNumber(door, "Lands at X", "landing X", row.DestX, (r, v) => r.DestX = v, editable);
                    DoorNumber(door, "Y", "landing Y", row.DestY, (r, v) => r.DestY = v, editable);
                    DoorNumber(door, "Z", "landing Z", row.DestZ, (r, v) => r.DestZ = v, editable);
                    DoorNumber(door, "Facing there", "landing direction", row.DestHeading, (r, v) => r.DestHeading = (v % 512 + 512) % 512, editable, "%.0f", "0 is north, 512 a full turn");
                }
                if (editable)
                {
                    if (ImGui.Button($"Land where I am now###{Id}doorLand", new Vector2(200, 24)))
                    {
                        FinishEdits();
                        ctrl.LandHere(door);
                    }
                    Look.Tip("Players come out at your place in this zone and look where you look");
                }
            }
            if (kind.CanBeUsed)
            {
                ImGui.Spacing();
                RenderDoorKey(door, editable);
            }

            if (editable)
            {
                ImGui.Spacing();
                if (ImGui.Button($"Duplicate###{Id}doorDup", new Vector2(130, 24)))
                {
                    FinishEdits();
                    ctrl.DuplicateDoor(door);
                    return;
                }
                Look.Tip("Puts the same one next to it (Ctrl+D)");
                ImGui.SameLine();
                if (DeleteButton("Delete", "door" + row.Id, 130))
                {
                    FinishEdits();
                    ctrl.DeleteDoor(door);
                    return;
                }
            }
            ImGui.Spacing();

            if (Row("Position and tilt", "doorPos"))
            {
                DoorNumber(door, "X", "position", row.PosX, (r, v) => r.PosX = v, editable);
                DoorNumber(door, "Y", "position Y", row.PosY, (r, v) => r.PosY = v, editable);
                DoorNumber(door, "Z", "height", row.PosZ, (r, v) => r.PosZ = v, editable);
                DoorNumber(door, "Tilt", "tilt", row.Incline, (r, v) => r.Incline = Within(v, -32768, 32767), editable, "%.0f", "128 lays it flat");
                if (editable) Look.Wrapped("You can also drag it in the zone. Turn the mouse wheel while you drag to change the height.", Look.Dim);
            }
            if (kind.CanBeUsed)
            {
                if (Row("Lock" + (row.LockPick != 0 || row.Guild != 0 ? " (locked)" : row.KeyItem != 0 ? " (needs a key)" : ""), "doorLock"))
                {
                    DoorNumber(door, "Pick lock skill", "lock", row.LockPick, (r, v) => r.LockPick = Within(v, -1, 32767), editable, "%.0f", "The skill a rogue needs. 0: no lock, -1: nobody can pick it");
                    DoorNumber(door, "Only for guild", "guild", row.Guild, (r, v) => r.Guild = Within(v, 0, 32767), editable, "%.0f", "The number of the guild. 0: everybody");
                    DoorTick(door, "The key doesn't go on the key ring", "key ring", row.NoKeyRing != 0, (r, v) => r.NoKeyRing = v ? 1 : 0, editable);
                }
                if (!kind.Teleports && Row("Opening and closing", "doorTime"))
                {
                    DoorTick(door, "Starts open", "start", door.StartsOpen, (r, v) => (r.DoorIsOpen, r.InvertState) = (0, v ? 1 : 0), editable);
                    DoorTick(door, "Stays open until somebody closes it", "timer", row.DisableTimer != 0, (r, v) => r.DisableTimer = v ? 1 : 0, editable);
                    if (row.DisableTimer == 0)
                        DoorNumber(door, "Closes after (s)", "closing time", row.CloseTimerMs / 1000f, (r, v) => r.CloseTimerMs = Within(v * 1000, 0, 65535), editable);
                }
            }
            var opened = doors.Opens(door);
            var openers = doors.OpenersOf(door).ToList();
            var links = row.TriggerDoor != 0 ? $" (opens {row.TriggerDoor})" : openers.Count > 0 ? $" (opened by {openers[0].Row.DoorId})" : "";
            if (Row("Opens another door" + links, "doorTrig"))
            {
                DoorPick("Opens", row.TriggerDoor == 0 ? "nothing else" : opened?.Title ?? $"door {row.TriggerDoor}", DoorChoice.Opens, editable);
                if (_doorChoice == DoorChoice.Opens && editable) RenderDoorTargets(door);
                if (opened != null) DoorLink("See the door it opens", opened);
                foreach (var opener in openers) DoorLink($"See {opener.Title}, which opens it", opener);
                DoorTick(door, "Only another door can open it", "trigger", row.TriggerType == 255, (r, v) => r.TriggerType = v ? 255 : 0, editable, "A click on it does nothing");
            }
            if (Row("Details", "doorMore")) RenderDoorDetails(door, editable);
        }

        void DoorLink(string label, ZoneDoor other)
        {
            if (ImGui.Button($"{label}###{Id}doorGo{other.Row.Id}", new Vector2(ImGui.GetContentRegionAvailable().X, 24))) GoToDoor(other);
        }

        void RenderDoorKinds(ZoneDoor door)
        {
            ImGui.BeginChild($"###{Id}doorKinds", new Vector2(0, 260), true, WindowFlags.Default);
            DoorKind.Group? group = null;
            foreach (var choice in DoorKind.Choices.OrderBy(k => k.In))
            {
                if (choice.In != group)
                {
                    if (group != null) ImGui.Spacing();
                    group = choice.In;
                    ImGui.Text(DoorKind.NameOf(choice.In), Look.Dim);
                }
                if (!ImGui.Selectable($"{choice.Name}###{Id}dk{choice.Type}", door.Kind.Name == choice.Name) || door.Kind.Name == choice.Name) continue;
                ChangeDoor(door, "kind", r => r.OpenType = choice.Type);
                CloseDoorChoice();
                if (choice.Moves) door.ShowOpen(true);      // shows what was picked
            }
            ImGui.EndChild();
        }

        void RenderDoorTargets(ZoneDoor door)
        {
            ImGui.BeginChild($"###{Id}doorTargets", new Vector2(0, 220), true, WindowFlags.Default);
            var picked = -1;
            if (ImGui.Selectable($"Nothing else###{Id}dg0", door.Row.TriggerDoor == 0)) picked = 0;
            // The nearest first: a lever is seldom far from its door.
            foreach (var other in _view.Controller.DoorManager.Doors
                .Where(d => d != door && d.Row.Version == door.Row.Version && d.Kind.CanBeUsed)
                .OrderBy(d => Vector3.DistanceSquared(d.ScenePosition, door.ScenePosition)))
                if (ImGui.Selectable($"{other.Title}, {Vector3.Distance(other.ScenePosition, door.ScenePosition):F0} away###{Id}dg{other.Row.Id}", door.Row.TriggerDoor == other.Row.DoorId))
                    picked = other.Row.DoorId;
            ImGui.EndChild();
            if (picked < 0) return;
            ChangeDoor(door, "target", r => r.TriggerDoor = picked);
            CloseDoorChoice();
        }

        void RenderDoorKey(ZoneDoor door, bool editable)
        {
            var ctrl = _view.Controller;
            var key = door.Row.KeyItem;
            DoorFieldLabel("Key");
            if (!editable)
            {
                ImGui.Text(key == 0 ? "none" : KeyName(key));
                return;
            }
            var room = ImGui.GetContentRegionAvailable().X;
            if (ImGui.Button($"{(key == 0 ? "none" : KeyName(key))}###{Id}doorKey", new Vector2(key == 0 ? room : room - 78f, 24)) && ctrl.DbFactory != null)
            {
                FinishEdits();
                var items = new Database.Repositories.ItemRepository(ctrl.DbFactory);
                BeginSearchPicker("Which item opens it?", async filter => (await items.SearchItemsAsync(filter, 200)).ToList(), item =>
                {
                    ctrl.KeyNames[item.Id] = item.Name;
                    // The door may have been undone or left meanwhile.
                    if (ctrl.DoorManager.Find(door.Row.Id) is ZoneDoor still) ChangeDoor(still, "key", r => r.KeyItem = item.Id);
                });
            }
            Look.Tip(key == 0 ? "Pick an item that players need" : $"Item {key}");
            if (key == 0) return;
            ImGui.SameLine();
            if (ImGui.Button($"No key###{Id}doorNoKey", new Vector2(70, 24))) ChangeDoor(door, "key", r => r.KeyItem = 0);
        }

        void RenderDoorDetails(ZoneDoor door, bool editable)
        {
            var row = door.Row;
            ImGui.Text(door.Saved == null ? "It gets its row when you save" : $"Row {row.Id} in the table doors");
            DoorNumber(door, "Door number", "number", row.DoorId, (r, v) =>
            {
                // Every number only once in the zone.
                var number = (int)v;
                if (number > 0 && number <= DoorManager.MaxNumber && _view.Controller.DoorManager.ByNumber(number, r.Version) == null) r.DoorId = number;
            }, editable, "%.0f", "Quest scripts and other doors know it by this number");
            DoorNumber(door, "Kind number", "kind", row.OpenType, (r, v) => r.OpenType = Within(v, 0, 255), editable, "%.0f", "opentype");
            if (!SubRow("All other columns", "doorAll")) return;
            Look.Wrapped("The Trilogy client or the server ignores most of these.", Look.Dim);
            void Whole(string column, double value, Action<Door, float> set) => DoorNumber(door, column, column, (float)value, set, editable, "%.0f");
            if (door.Kind.Param == null) Whole("door_param", row.DoorParam, (r, v) => r.DoorParam = Within(v, -32768, 32767));
            Whole("size", row.Size, (r, v) => r.Size = Within(v, 0, 32767));
            Whole("version", row.Version, (r, v) => r.Version = Within(v, -1, 32767));
            Whole("triggertype", row.TriggerType, (r, v) => r.TriggerType = Within(v, 0, 255));
            Whole("dest_instance", row.DestInstance, (r, v) => r.DestInstance = (uint)Math.Max(0, v));
            DoorNumber(door, "buffer", "buffer", row.Buffer, (r, v) => r.Buffer = v, editable);
            Whole("is_ldon_door", row.IsLdonDoor, (r, v) => r.IsLdonDoor = Within(v, 0, 1));
            Whole("dz_switch_id", row.DzSwitchId, (r, v) => r.DzSwitchId = (int)v);
            Whole("min_expansion", row.MinExpansion, (r, v) => r.MinExpansion = Within(v, -1, 99));
            Whole("max_expansion", row.MaxExpansion, (r, v) => r.MaxExpansion = Within(v, -1, 99));
            DoorText(door, "content_flags", "content_flags", row.ContentFlags ?? "", (r, v) => r.ContentFlags = v == "" ? null : v, editable);
            DoorText(door, "..disabled", "content_flags_disabled", row.ContentFlagsDisabled ?? "", (r, v) => r.ContentFlagsDisabled = v == "" ? null : v, editable);
            ImGui.Text($"client_version_mask {row.ClientVersionMask}", Look.Dim);
        }

        // ─── In the list of what isn't saved ─────────────────────────────────────────

        void RenderPendingDoorRow(Controller ctrl, int id, DoorEdit edit)
        {
            var row = edit.Current ?? edit.Original;
            var what = edit.Original == null ? "new" : edit.Current == null ? "removed"
                : string.Join(", ", Door.Differences(edit.Original, edit.Current).Select(c => $"{c.Name} {Shown(c.Get(edit.Original))}, now {Shown(c.Get(edit.Current))}"));
            string Shown(object value) => value is float number ? number.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : value?.ToString() ?? "nothing";
            if (ImGui.Button($"Take back###{Id}pcRevD{id}", new Vector2(90, 22))) ctrl.RevertDoor(id);
            ImGui.SameLine();
            ImGui.TextWrapped($"{row.Name} {row.DoorId}: {what}");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using NsimGui;
using VisualEQ.Engine;
using VisualEQ.Settings;
using VisualEQ.SpawnSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Views
{
    // The frame of the main screen. Look for something on the left, see and change the picked thing on
    // the right, save at the bottom; everything else hides behind the buttons at the top. What goes in
    // the left and right panels is in SidebarPanels.cs.
    //
    // Before you add anything here: new things about an NPC, a route, a zone line or a door belong on the right,
    // in one of the closed rows. The bars only hold what is needed all the time.
    internal partial class SidebarWidget
    {
        const float TopBar = 42f, BottomBar = 42f;
        const float MinLeft = 220f, MinRight = 350f;    // the faction table needs the width on the right
        const float DefaultRight = 440f;
        const float MinView = 200f;                     // what the panels leave for the zone
        const float SaveWidthAfter = 0.5f;

        const WindowFlags Fixed = WindowFlags.NoTitleBar | WindowFlags.NoMove | WindowFlags.NoCollapse |
            WindowFlags.NoBringToFrontOnFocus | WindowFlags.NoSavedSettings | WindowFlags.NoScrollbar;
        const WindowFlags Popup = WindowFlags.NoTitleBar | WindowFlags.NoMove | WindowFlags.NoResize |
            WindowFlags.NoCollapse | WindowFlags.NoSavedSettings;

        enum Tab { Npcs, Routes, Lines, Doors }
        enum Thing { None, Npc, Route, Point, Line, Door }
        enum Drawer { None, GoTo, View, Settings }

        Tab _tab;
        Thing _shown;
        bool _scrollToTop;
        bool _finishFirst;      // something else was picked: record what was being typed before its boxes are reused
        int? _lastGrid;
        Drawer _drawer;
        bool _drawerOpened;
        const float EdgeWidth = 8f;
        int _dragging = -1;     // the panel whose edge is being dragged: 0 left, 1 right
        float _barTop;      // where the bottom bar starts
        bool _reviewOpen;

        float _left, _right;
        float _widthsChangedAt = -1f;

        void SetUpLayout()
        {
            var ctrl = _view.Controller;
            _left = ctrl.Settings.SidebarWidth > 0 ? ctrl.Settings.SidebarWidth : 380f;
            _right = ctrl.Settings.DetailsWidth > 0 ? ctrl.Settings.DetailsWidth : DefaultRight;

            // What was clicked last is what the right side shows, wherever it was clicked. Only one thing is
            // picked at a time, or keys like Delete could hit something that isn't on screen; a route's
            // point is the exception, because the route of an NPC is only drawn while the NPC is picked.
            ctrl.NpcShown = () => _shown == Thing.Npc;
            ctrl.SpawnManager.SpawnSelected += sp =>
            {
                if (sp == null) { Hide(Thing.Npc); return; }
                ctrl.ZonePointManager.ClearSelection();
                ctrl.DoorManager.ClearSelection();
                ctrl.StopDrawingArea();
                _routeWantedFor = null;
                DropRoute();
                Show(Thing.Npc);
            };
            ctrl.Engine.WaypointEditor.OnSelectionChanged += point =>
            {
                if (point.HasValue) Show(Thing.Point);
                else Hide(Thing.Point);
            };
            ctrl.ZonePointManager.ZonePointSelected += line =>
            {
                if (line == null) { Hide(Thing.Line); return; }
                ctrl.Engine.WaypointEditor.ClearSelection();
                ctrl.ModelSelector.ClearSelection();
                ctrl.DoorManager.ClearSelection();
                DropRoute();
                Show(Thing.Line);
            };
            ctrl.DoorManager.DoorSelected += door =>
            {
                CloseDoorChoice();
                if (door == null) { Hide(Thing.Door); return; }
                ctrl.Engine.WaypointEditor.ClearSelection();
                ctrl.ModelSelector.ClearSelection();
                ctrl.ZonePointManager.ClearSelection();
                DropRoute();
                Show(Thing.Door);
            };
            ctrl.SelectionCleared += () =>
            {
                DropRoute();
                Show(Thing.None);
            };
            ctrl.ZoneChanged += zone =>
            {
                _shown = Thing.None;
                _drawer = Drawer.None;
                _reviewOpen = false;
                _npcLinesFor = null;
                _doorLinesFor = null;
                _addingDoor = false;
                DropRoute();
            };
        }

        void DropRoute()
        {
            _routes.Selected = null;
            _lastGrid = null;
            _view.Controller.SelectGrid(null);
        }

        void Show(Thing thing)
        {
            _shown = thing;
            _scrollToTop = true;
            _finishFirst = true;
        }

        // Back to what the thing belonged to: a point to its route or NPC.
        void Hide(Thing thing)
        {
            if (_shown == thing)
                Show(_routes.Selected.HasValue ? Thing.Route : _view.SelectedSpawn != null ? Thing.Npc : Thing.None);
        }

        // A grid can also be picked, made or removed outside the panels: by drawing one, or by undo.
        void FollowGrid()
        {
            var grid = _view.Controller.SelectedGridId;
            if (grid == _lastGrid) return;
            if (grid.HasValue && _routes.Selected != grid)
            {
                _view.Controller.DoorManager.ClearSelection();
                _routes.Selected = grid;
                Show(Thing.Route);
            }
            else if (!grid.HasValue && _routes.Selected == _lastGrid)
            {
                _routes.Selected = null;
                Hide(Thing.Route);
            }
            _lastGrid = grid;
        }

        // Size of the window in ImGui's units: positions beyond it are off the screen.
        static Vector2 Screen(Gui gui) => gui.Dimensions / gui.Scale;

        public override void Render(Gui gui)
        {
            var screen = Screen(gui);
            FollowGrid();
            RenderTopBar(screen);
            RenderLeft(screen);
            if (_finishFirst) FinishEdits();
            _finishFirst = false;
            var details = RenderRight(screen);
            RenderBottomBar(screen);
            _barTop = screen.Y - BottomBar;
            if (_drawer != Drawer.None) RenderDrawer(screen);
            if (_reviewOpen) RenderReview(screen);

            var viewMin = new Vector2(_left, TopBar);
            var viewMax = new Vector2(screen.X - (details ? _right : 0f), screen.Y - BottomBar);
            // Both are drawn above every window, so not while one is over the view.
            if (_drawer == Drawer.None && !_reviewOpen && !DialogOpen)
            {
                if (_view.Controller.EditModeEnabled) DrawEditModeBorder(viewMin, viewMax);
                DrawNameplates(gui, _view.Controller, viewMin, viewMax);
                DrawAreaHandles(gui, viewMin, viewMax);
            }
            RenderDialogs(gui);
            if (!ImGui.IsAnyItemActive() && !_view.Controller.Engine.Gui.KeyboardWanted) FinishEdits();
        }

        bool DialogOpen => _commitPhase != CommitPhase.None || _discardConfirmActive || _view.ShowF10Warning ||
            _npcPickerActive || _fkPickerActive || _searchPickerActive || _cloneConfirmActive ||
            _createEmptyActive || _duplicateConfirmActive || _factionMgrActive;

        // A field records its edit when it is left, but only while it's drawn. A click on another row or NPC
        // takes it off the screen, and a click on Save or Undo comes before it notices, so whatever is still
        // open is recorded here.
        void FinishEdits()
        {
            FlushActiveSpawnEntryChanceIfChanged();
            FlushWpActiveEditIfChanged();
            FlushSpawnPosEdit();
            FlushActiveEditIfChanged();
            FlushNpcActiveEditIfChanged();
            FinishHeadings();
            FinishHeight();
            FinishDoorEdit();
            FinishAreaEdit();
        }

        void FinishHeadings()
        {
            var ctrl = _view.Controller;
            if (_wasHeadingSliderActive && Math.Abs(_headingBeforeEdit - _headingBuffer) > 0.5f)
            {
                var sp = ctrl.SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == _headingBufferSpawnId);
                if (sp != null) ctrl.RecordAction(new EditSystem.SpawnRotateAction(sp, _headingBeforeEdit, _headingBuffer));
            }
            _wasHeadingSliderActive = false;

            void Line(int? id, float before, float after)
            {
                var line = Math.Abs(before - after) > 0.5f ? ctrl.ZonePointManager.AllPoints().FirstOrDefault(z => z.Row.Id == id) : null;
                if (line != null)
                    ctrl.RecordAction(new EditSystem.ZonePointFieldEditAction(line, EditSystem.ZonePointFieldEditAction.Field.Heading, before, after));
            }
            if (_zpOwnedHeadingSliderWasActive) Line(_zpOwnedHeadingRowId, _zpOwnedHeadingBeforeEdit, _zpOwnedHeadingBuffer);
            if (_zpIncHeadingSliderWasActive) Line(_zpIncHeadingRowId, _zpIncHeadingBeforeEdit, _zpIncHeadingBuffer);
            _zpOwnedHeadingSliderWasActive = _zpIncHeadingSliderWasActive = false;
        }

        void RenderTopBar(Vector2 screen)
        {
            var ctrl = _view.Controller;
            ImGui.SetNextWindowPos(Vector2.Zero, Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(screen.X, TopBar), Condition.Always);
            ImGui.BeginWindow($"###{Id}top", Fixed | WindowFlags.NoResize);

            ImGui.AlignTextToFramePadding();
            ImGui.Text($"Zone: {ctrl.CurrentZoneName}");
            ImGui.SameLine();
            if (ImGui.Button($"Change zone###{Id}topZone", new Vector2(110, 24)))
            {
                FinishEdits();
                ctrl.RequestClearCurrentZone();
            }
            Look.Tip("Back to the list of zones (F10)");

            const float buttonW = 80f, editW = 110f, gap = 8f;
            ImGui.SameLine(Math.Max(320f, screen.X - 10f - editW - 4 * (buttonW + gap)));
            var editing = ctrl.EditModeEnabled;
            if (Look.Toggle($"{(editing ? "Editing: on" : "Editing: off")}###{Id}topEdit", editing, new Vector2(editW, 24)))
                ctrl.EditModeEnabled = !editing;
            Look.Tip(editing ? "You can move and change things. Nothing is saved until you press Save. (E)"
                : "You can only look around. Turn this on to change things. (E)");
            DrawerButton("Go to", Drawer.GoTo, buttonW);
            DrawerButton("View", Drawer.View, buttonW);
            DrawerButton("Settings", Drawer.Settings, buttonW);
            ImGui.SameLine();
            if (ImGui.Button($"Help###{Id}topHelp", new Vector2(buttonW, 24))) ctrl.ToggleHelp();
            Look.Tip("All keys and mouse actions (F1)");
            ImGui.EndWindow();
        }

        void DrawerButton(string label, Drawer drawer, float width)
        {
            ImGui.SameLine();
            if (!Look.Toggle($"{label}###{Id}top{drawer}", _drawer == drawer, new Vector2(width, 24))) return;
            _drawer = _drawer == drawer ? Drawer.None : drawer;
            _drawerOpened = _drawer != Drawer.None;
        }

        void RenderDrawer(Vector2 screen)
        {
            const float width = 340f;
            ImGui.SetNextWindowPos(new Vector2(screen.X - width - 8f, TopBar + 4f), Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(width, 0), Condition.Always);
            BeginPopupPanel($"###{Id}drawer{_drawer}", WindowFlags.AlwaysAutoResize);
            switch (_drawer)
            {
                case Drawer.GoTo: RenderGoTo(); break;
                case Drawer.View: RenderViewOptions(); break;
                case Drawer.Settings: RenderSettings(); break;
            }
            var leave = ClickedElsewhere() && !_drawerOpened;
            EndPopupPanel();
            _drawerOpened = false;
            if (leave) _drawer = Drawer.None;
        }

        // What opens from the top or bottom bar, on top of the rest: a bit lighter, with an edge.
        static void BeginPopupPanel(string name, WindowFlags more)
        {
            ImGui.PushStyleVar(StyleVar.WindowBorderSize, 1f);
            ImGui.PushStyleColor(ColorTarget.Border, new Vector4(0.5f, 0.53f, 0.58f, 1f));
            ImGui.PushStyleColor(ColorTarget.WindowBg, new Vector4(0.15f, 0.155f, 0.17f, 1f));
            ImGui.BeginWindow(name, Popup | more);
        }

        static void EndPopupPanel()
        {
            ImGui.EndWindow();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar();
        }

        // A click beside the popup closes it. The bars don't count: their buttons open, close and undo.
        bool ClickedElsewhere()
        {
            if (!ImGui.IsMouseClicked(0, false) || DialogOpen) return false;
            var min = ImGui.GetWindowPosition();
            return !ImGui.IsMouseHoveringRect(min, min + ImGui.GetWindowSize(), false) &&
                ImGui.IsMouseHoveringRect(new Vector2(0, TopBar), new Vector2(100000f, _barTop), false);
        }

        void RenderGoTo()
        {
            ImGui.Text("Type a /loc: X Y Z");
            if (_drawerOpened) ImGui.SetKeyboardFocusHere();
            NsimGui.CimguiRaw.igPushItemWidth(-70f);
            var enter = ImGui.InputText($"###{Id}tCoords", _teleportInputBuf, (uint)_teleportInputBuf.Length,
                InputTextFlags.EnterReturnsTrue, null);
            NsimGui.CimguiRaw.igPopItemWidth();
            ImGui.SameLine();
            if (Look.MainButton($"Go###{Id}tGo", new Vector2(55, 0)) || enter)
            {
                if (SidebarView.TryParseCoords(ReadBuffer(_teleportInputBuf).Trim(), out var x, out var y, out var z))
                {
                    _view.TeleportToCoords(x, y, z);
                    _teleportError = null;
                }
                else _teleportError = "Three numbers are needed, like: 120 -45 3";
            }
            if (_teleportError != null) Look.Wrapped(_teleportError, Look.Red);
            var at = Camera.Position;       // X and Y are the other way around in the scene
            ImGui.Text($"You are at X {at.Y:F1}  Y {at.X:F1}  Z {at.Z:F1}", Look.Dim);
        }

        void RenderViewOptions()
        {
            var engine = _view.Controller.Engine;
            var s = _view.Controller.Settings;
            bool Option(string label, bool on, string tip)
            {
                var value = on;
                ImGui.Checkbox($"{label}###{Id}vo{label}", ref value);
                Look.Tip(tip);
                return value;
            }

            engine.FoliageHidden = !Option("Trees", !engine.FoliageHidden, "Hide them when they block your view (F8)");
            engine.DeferredLightingOn = Option("Lights", engine.DeferredLightingOn, "The zone's own lights (L)");
            PhysicsEnabled = Option("Gravity", PhysicsEnabled, "Walk on the ground instead of flying (P)");
            engine.BackfaceCullingOn = Option("Hide the back of walls", engine.BackfaceCullingOn, "Turn off if parts of a wall are missing (F9)");
            engine.PropsShown = Option("Doors", engine.PropsShown, "Doors, levers, lifts and teleporters");
            if (s.ShowDoors != engine.PropsShown)
            {
                s.ShowDoors = engine.PropsShown;
                SettingsManager.Save(s);
            }
            ImGui.Separator();
            var routes = Option("Routes and areas", s.ShowPathGrids, "Where the picked NPC walks or wanders");
            var areas = Option("All areas", s.ShowAreas, "Everywhere that NPCs wander about. Click one to see whose it is.");
            var picked = Option("Mark the picked NPC", s.ShowSelectedMarker, "Light blue line above it");
            var unsaved = Option("Mark what isn't saved", s.ShowDirtyMarkers, "Orange line above it");
            var stand = Option("Mark stand-ins", s.ShowPlaceholderMarkers, "Yellow line above NPCs whose own model isn't in your client");
            if ((routes, areas, picked, unsaved, stand) == (s.ShowPathGrids, s.ShowAreas, s.ShowSelectedMarker, s.ShowDirtyMarkers, s.ShowPlaceholderMarkers)) return;
            s.ShowPathGrids = routes;
            s.ShowAreas = areas;
            s.ShowSelectedMarker = picked;
            s.ShowDirtyMarkers = unsaved;
            s.ShowPlaceholderMarkers = stand;
            SettingsManager.Save(s);
        }

        void RenderSettings()
        {
            var ctrl = _view.Controller;
            var s = ctrl.Settings;
            void Line(string label, string value)
            {
                ImGui.Text(label, Look.Dim);
                ImGui.TextWrapped(string.IsNullOrEmpty(value) ? "not set" : value);
            }

            Line("EverQuest folder", s.EqInstallPath);
            Line("Server quests folder", s.QuestsPath);
            Line("Database", ctrl.DbFactory != null ? $"{s.Database.Database} on {s.Database.Server}" : "not connected");
            Line("This zone", $"{ctrl.SpawnManager.SpawnPoints.Count} spawns, {ctrl.Engine.FPS:F0} frames a second");
            // They decide what a zone is loaded from, so they are changed without one.
            if (ImGui.Button($"Change these...###{Id}setGo", new Vector2(150, 26)))
            {
                ctrl.OpenSettingsInMenu = true;
                ctrl.RequestClearCurrentZone();
            }
            Look.Tip("Closes the zone and opens the settings on the start screen");
        }

        void RenderLeft(Vector2 screen)
        {
            var height = screen.Y - TopBar - BottomBar;
            ImGui.SetNextWindowPos(new Vector2(0, TopBar), Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(_left, height), Condition.Always);
            ImGui.BeginWindow($"###{Id}left", Fixed | WindowFlags.NoResize);
            DragEdge(0, ref _left, MinLeft, Math.Max(MinLeft, screen.X - MinView - (_shown == Thing.None ? 0f : _right)), height);

            var width = (ImGui.GetContentRegionAvailable().X - 24f) / 4f;
            if (Look.Toggle($"NPCs###{Id}tabN", _tab == Tab.Npcs, new Vector2(width, 26))) _tab = Tab.Npcs;
            ImGui.SameLine();
            if (Look.Toggle($"Routes###{Id}tabR", _tab == Tab.Routes, new Vector2(width, 26))) _tab = Tab.Routes;
            ImGui.SameLine();
            if (Look.Toggle($"Zone lines###{Id}tabL", _tab == Tab.Lines, new Vector2(width, 26))) _tab = Tab.Lines;
            ImGui.SameLine();
            if (Look.Toggle($"Doors###{Id}tabD", _tab == Tab.Doors, new Vector2(width, 26))) _tab = Tab.Doors;
            ImGui.Spacing();

            switch (_tab)
            {
                case Tab.Npcs: RenderNpcTab(); break;
                case Tab.Routes: RenderRouteTab(); break;
                case Tab.Lines: RenderLineTab(); break;
                case Tab.Doors: RenderDoorTab(); break;
            }
            ImGui.EndWindow();
        }

        // False when there is nothing to show; the zone gets the room then.
        bool RenderRight(Vector2 screen)
        {
            var model = _shown == Thing.None && _view.SelectedModel != null && _view.SelectedSpawn == null;
            if (_shown == Thing.None && !model) return false;

            var height = screen.Y - TopBar - BottomBar;
            ImGui.SetNextWindowPos(new Vector2(screen.X - _right, TopBar), Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(_right, height), Condition.Always);
            ImGui.BeginWindow($"###{Id}right", Fixed | WindowFlags.NoResize);
            DragEdge(1, ref _right, MinRight, Math.Max(MinRight, screen.X - MinView - _left), height);

            var room = ImGui.GetContentRegionAvailable();
            if (_shown == Thing.Point)
            {
                if (ImGui.Button($"< Back###{Id}rBack", new Vector2(70, 24))) BackFromPoint();
                ImGui.SameLine();
            }
            ImGui.AlignTextToFramePadding();
            ImGui.Text(model ? "Model" : _shown == Thing.Npc ? "NPC" : _shown == Thing.Route ? "Route" : _shown == Thing.Point ? "Point of a route" : _shown == Thing.Door ? "Door" : "Zone line", Look.Dim);
            ImGui.SameLine(room.X - 50f);
            if (ImGui.Button($"Close###{Id}rClose", new Vector2(60, 24))) _view.Controller.ClearSelection();
            ImGui.Separator();

            ImGui.BeginChild($"###{Id}rBody", new Vector2(0, ImGui.GetContentRegionAvailable().Y), false, WindowFlags.Default);
            if (_scrollToTop) NsimGui.CimguiRaw.igSetScrollY(0f);
            _scrollToTop = false;
            if (model) RenderModelPanel();
            else switch (_shown)
            {
                case Thing.Npc: RenderNpcPanel(); break;
                case Thing.Route: RenderRoutePanel(); break;
                case Thing.Point: RenderPointPanel(); break;
                case Thing.Line: RenderLinePanel(); break;
                case Thing.Door: RenderDoorPanel(); break;
            }
            ImGui.EndChild();
            ImGui.EndWindow();
            return true;
        }

        // The edge between a panel and the zone can be dragged. The strip is inside the panel's margin, so no
        // button is in the way and the zone doesn't get the click.
        void DragEdge(int panel, ref float width, float min, float max, float height)
        {
            var at = ImGui.GetWindowPosition();
            var size = ImGui.GetWindowSize();
            var left = panel == 0 ? at.X + size.X - EdgeWidth : at.X;
            var over = ImGui.IsMouseHoveringRect(new Vector2(left, at.Y), new Vector2(left + EdgeWidth, at.Y + height), false) &&
                ImGui.IsWindowHovered(HoveredFlags.ChildWindows);
            if (over && ImGui.IsMouseClicked(0, false)) _dragging = panel;
            if (_dragging == panel && !ImGui.IsMouseDown(0))
            {
                _dragging = -1;
                _widthsChangedAt = FrameTime;
            }
            if (over && _dragging < 0 || _dragging == panel)
                ImGui.GetOverlayDrawList().AddRectFilled(new Vector2(left, at.Y), new Vector2(left + EdgeWidth, at.Y + height), 0x60E08050u, 0f);

            var wanted = width;
            if (_dragging == panel) wanted = panel == 0 ? ImGui.GetMousePos().X + EdgeWidth / 2f : at.X + size.X - ImGui.GetMousePos().X + EdgeWidth / 2f;
            width = Math.Min(max, Math.Max(min, wanted));
        }

        // Called every frame; saves a new width once the user has let go.
        internal void MaybeFlushSettings()
        {
            if (_widthsChangedAt < 0f || FrameTime - _widthsChangedAt < SaveWidthAfter) return;
            _widthsChangedAt = -1f;
            _view.Controller.Settings.SidebarWidth = _left;
            _view.Controller.Settings.DetailsWidth = _right;
            SettingsManager.Save(_view.Controller.Settings);
        }

        static string Changes(int n) => n == 1 ? "1 change" : $"{n} changes";

        void RenderBottomBar(Vector2 screen)
        {
            var ctrl = _view.Controller;
            var total = ctrl.PendingBuffer?.TotalPending ?? 0;
            ImGui.SetNextWindowPos(new Vector2(0, screen.Y - BottomBar), Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(screen.X, BottomBar), Condition.Always);
            ImGui.BeginWindow($"###{Id}bottom", Fixed | WindowFlags.NoResize);

            ImGui.AlignTextToFramePadding();
            if (ctrl.DbFactory == null) ImGui.Text("No database: changes can't be saved. See Settings.", Look.Red);
            else if (total == 0) ImGui.Text("Everything is saved", Look.Green);
            else ImGui.Text($"{Changes(total)} not saved", Look.Orange);
            ImGui.SameLine(210f);
            var at = Camera.Position;       // X and Y are the other way around in the scene
            ImGui.Text(_view.StatusMessage != "" ? _view.StatusMessage
                : screen.X < 900f ? "" : $"You are at X {at.Y:F0}  Y {at.X:F0}  Z {at.Z:F0}", Look.Dim);

            const float undoW = 90f, reviewW = 80f, saveW = 160f, gap = 8f;
            ImGui.SameLine(Math.Max(330f, screen.X - 10f - 2 * undoW - reviewW - saveW - 3 * gap));
            var history = ctrl.UndoStack;
            if (ImGui.Button($"Undo ({history.UndoCount})###{Id}pcU", new Vector2(undoW, 24)))
            {
                FinishEdits();
                ctrl.TryUndo();
            }
            Look.Tip("Ctrl+Z");
            ImGui.SameLine();
            if (ImGui.Button($"Redo ({history.RedoCount})###{Id}pcR", new Vector2(undoW, 24)))
            {
                FinishEdits();
                ctrl.TryRedo();
            }
            Look.Tip("Ctrl+Y");
            ImGui.SameLine();
            if (Look.Toggle($"Review###{Id}pcRev", _reviewOpen, new Vector2(reviewW, 24))) _reviewOpen = !_reviewOpen;
            Look.Tip("See what isn't saved yet, and take changes back one by one");
            ImGui.SameLine();
            if (Look.Toggle($"Save to database###{Id}pcC", total > 0, new Vector2(saveW, 24))) BeginCommit();
            ImGui.EndWindow();
        }

        void RenderReview(Vector2 screen)
        {
            const float width = 480f, height = 340f;
            ImGui.SetNextWindowPos(new Vector2(screen.X - width - 8f, screen.Y - BottomBar - height - 4f), Condition.Always, Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(width, height), Condition.Always);
            BeginPopupPanel($"###{Id}review", WindowFlags.Default);
            var buffer = _view.Controller.PendingBuffer;
            if (buffer == null || buffer.IsEmpty) ImGui.Text("Nothing to review: everything is saved.");
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.Text($"{Changes(buffer.TotalPending)} not saved");
                ImGui.SameLine(width - 170f);
                if (ImGui.Button($"Take back all...###{Id}pcD", new Vector2(150, 24)))
                {
                    _discardConfirmSnapshot = buffer.TotalPending;
                    _discardConfirmActive = true;
                }
                RenderPendingList(buffer);
            }
            var leave = ClickedElsewhere();
            EndPopupPanel();
            if (leave) _reviewOpen = false;
        }
    }
}

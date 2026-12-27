using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using VisualEQ.Database.Models;
using VisualEQ.Database.Repositories;
using VisualEQ.EditSystem;
using VisualEQ.Engine;
using VisualEQ.SpawnSystem;
using VisualEQ.WanderSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ
{
    // The areas NPCs wander about in.
    public partial class Controller
    {
        // By spawngroup.id, for all groups of the zone; Dist is 0 for those that don't wander.
        readonly Dictionary<int, WanderArea> _wanderAreas = new Dictionary<int, WanderArea>();

        void SetUpAreas()
        {
            var editor = Engine.AreaEditor;
            editor.GroundAt = HandleHeight;
            editor.InWater = at => _waterFinder != null && _waterFinder.InLiquid(new Vector3(at.Y, at.X, at.Z));
            editor.OnDrawn += box =>
            {
                if (SpawnManager.Selected is SpawnPoint sp) DrawArea(sp, box);
            };
            editor.OnChanged += (box, moved) =>
            {
                if (SpawnManager.Selected is SpawnPoint sp) ChangeArea(sp, moved ? "Moved the area of" : "Resized the area of", area => Put(area, box));
            };
            editor.OnGroundClicked += PickAreaAt;
        }

        // Always from the database: a few groups are used by more than one zone.
        public void LoadAreasSync(string zoneName)
        {
            ClearAreas();
            if (DbFactory == null) return;
            try
            {
                foreach (var area in new WanderAreaRepository(DbFactory).GetAreasAsync(zoneName).GetAwaiter().GetResult()) _wanderAreas[area.GroupId] = area;
                Console.WriteLine($"[Controller] Loaded {_wanderAreas.Values.Count(a => a.IsOn)} wander areas.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Area load error: {ex}");
            }
        }

        void ClearAreas()
        {
            _wanderAreas.Clear();
            _areaMaps.Clear();
            _areaShownMap = null;
            _areaShownFor = null;
            Engine.AreaEditor.Cancel();
            Engine.AreaEditor.Drawing = false;
            Engine.AreaEditor.Shown = null;
            Engine.SetAreas(null, null, Array.Empty<Box>());
        }

        // Never null; it isn't on when the NPC doesn't wander. Don't change it, see ChangeArea.
        public WanderArea AreaOf(SpawnPoint sp)
        {
            var spawn = sp.Record.Spawn;
            if (spawn.Id < 0) return PendingBuffer != null && PendingBuffer.SpawnInserts.TryGetValue(spawn.Id, out var insert) && insert.Area != null ? insert.Area : NoArea;
            return _wanderAreas.TryGetValue(spawn.SpawnGroupId, out var area) ? area : NoArea;
        }
        static readonly WanderArea NoArea = new WanderArea();

        // Without its row, a save would have nothing to compare with.
        public bool AreaKnown(SpawnPoint sp) => sp.Record.Spawn.Id < 0 || _wanderAreas.ContainsKey(sp.Record.Spawn.SpawnGroupId);

        // The other spawns that have the same area. New ones never share.
        public List<SpawnPoint> SharesArea(SpawnPoint sp) => sp.Record.Spawn.Id < 0 ? new List<SpawnPoint>()
            : SpawnManager.SpawnPoints.Where(o => o != sp && o.Record.Spawn.Id > 0 && o.Record.Spawn.SpawnGroupId == sp.Record.Spawn.SpawnGroupId).ToList();

        static Vector3 DbPlace(SpawnPoint sp) => new Vector3(sp.Model.Position.Y, sp.Model.Position.X, sp.Model.Position.Z);

        public bool SpawnsOutside(SpawnPoint sp)
        {
            var at = DbPlace(sp);
            return !AreaOf(sp).Contains(at.X, at.Y, 1);
        }

        // ─── Changes ──────────────────────────────────────────────────────────────────

        // For AreaChangeAction.
        internal void SetArea(int groupId, WanderArea area) => _wanderAreas[groupId] = area;

        AreaChangeAction AreaChange(SpawnPoint sp, string what, Action<WanderArea> change)
        {
            var from = AreaOf(sp);
            var to = from.Clone();
            change(to);
            return WanderArea.Differences(from, to).Any() ? new AreaChangeAction(what, sp, from, to) : null;
        }

        // One change that can be undone. `what` is the start of a sentence: "Moved the area of".
        public void ChangeArea(SpawnPoint sp, string what, Action<WanderArea> change)
        {
            if (!EditModeEnabled || !AreaKnown(sp)) return;
            if (AreaChange(sp, what, change) is AreaChangeAction action) RecordAction(action);
        }

        // Whole numbers, and still "anywhere" when it was that.
        static void Put(WanderArea area, Box scene)
        {
            var anywhere = !area.IsOn || area.GoesAnywhere;
            (area.MinX, area.MaxX) = (MathF.Round(scene.Min.Y), MathF.Round(scene.Max.Y));     // X and Y are the other way around in the scene
            (area.MinY, area.MaxY) = (MathF.Round(scene.Min.X), MathF.Round(scene.Max.X));
            if (anywhere) area.Dist = Math.Max(area.Dist, area.LongestSide);
        }

        static Box SceneBox(WanderArea area) => new Box(new Vector2(area.MinY, area.MinX), new Vector2(area.MaxY, area.MaxX));

        // The first area of an NPC also takes it off its route.
        void DrawArea(SpawnPoint sp, Box box)
        {
            if (AreaOf(sp).IsOn) ChangeArea(sp, "Drew a new area for", area => Put(area, box));
            else SetMovement(sp, "Drew an area for", area => Put(area, box), 0);
        }

        // Turns the area it had on again. False when it never had one: then it has to be drawn.
        public bool WanderAgain(SpawnPoint sp)
        {
            if (!AreaOf(sp).HasSize) return false;
            // As far at a time as in the database, when it was only turned off and that isn't saved.
            var before = PendingBuffer != null && PendingBuffer.Areas.TryGetValue(sp.Record.Spawn.SpawnGroupId, out var edit) ? edit.Original.Dist : 0;
            SetMovement(sp, "Let wander:", area => area.Dist = before > 0 ? before : MathF.Ceiling(area.LongestSide), 0);
            return true;
        }

        // Stands still, or walks this route. The server looks at the area first, so that has to go.
        public void StopWandering(SpawnPoint sp, int route) =>
            SetMovement(sp, route == 0 ? "Made stand still:" : "Put on a route:", area => area.Dist = 0, route);

        void SetMovement(SpawnPoint sp, string what, Action<WanderArea> change, int route)
        {
            if (!EditModeEnabled || !AreaKnown(sp)) return;
            var area = AreaChange(sp, what, change);
            var before = sp.Record.Spawn.PathGrid;
            var grid = before == route ? null : new SpawnPathGridAction(sp, before, route);
            if (area != null && grid != null) RecordAction(new CombinedAction(area.Description, area, grid));
            else if (area != null) RecordAction(area);
            else if (grid != null) RecordAction(grid);
        }

        public void FitAreaAround(SpawnPoint sp)
        {
            const float Margin = 20;
            var at = DbPlace(sp);
            ChangeArea(sp, "Fitted the area of", area =>
            {
                var anywhere = area.GoesAnywhere;
                area.MinX = Math.Min(area.MinX, MathF.Floor(at.X - Margin));
                area.MaxX = Math.Max(area.MaxX, MathF.Ceiling(at.X + Margin));
                area.MinY = Math.Min(area.MinY, MathF.Floor(at.Y - Margin));
                area.MaxY = Math.Max(area.MaxY, MathF.Ceiling(at.Y + Margin));
                if (anywhere) area.Dist = Math.Max(area.Dist, area.LongestSide);
            });
        }

        // Shows a state while the user still types or drags a number. Not a change yet.
        public void TryArea(SpawnPoint sp, WanderArea area)
        {
            if (sp.Record.Spawn.Id < 0) PendingBuffer.SpawnInserts[sp.Record.Spawn.Id].Area = area;
            else SetArea(sp.Record.Spawn.SpawnGroupId, area);
        }

        public void ChangeArea(SpawnPoint sp, string what, WanderArea from)
        {
            var to = AreaOf(sp);
            if (WanderArea.Differences(from, to).Any()) RecordAction(new AreaChangeAction(what, sp, from, to));
        }

        // Takes back everything that isn't saved about one area.
        public void RevertArea(int groupId)
        {
            if (PendingBuffer != null && PendingBuffer.Areas.TryGetValue(groupId, out var edit))
                RecordAction(new AreaChangeAction("Took back the area of", edit.DisplayName, groupId, edit.Current, edit.Original));
        }

        // ─── Unsaved changes as a whole ───────────────────────────────────────────────

        // For a copy of the spawn, which gets a group of its own.
        WanderArea AreaForCopy(SpawnPoint sp)
        {
            var area = AreaOf(sp).Clone();
            area.GroupId = area.Elsewhere = 0;
            return area;
        }

        // From an earlier session. The buffer isn't the pending one yet.
        void RestoreAreas(EditBuffer buffer)
        {
            foreach (var (id, edit) in buffer.Areas) SetArea(id, edit.Current.Clone());
        }

        void TakeBackAreas()
        {
            foreach (var (id, edit) in PendingBuffer.Areas) SetArea(id, edit.Original.Clone());
        }

        // The group of a new spawn is in the database now. Before the buffer is emptied.
        void KeepAreaOfNew(int tempSpawnId, int groupId)
        {
            var area = PendingBuffer != null && PendingBuffer.SpawnInserts.TryGetValue(tempSpawnId, out var insert) ? insert.Area?.Clone() : null;
            if (area == null) area = new WanderArea();
            area.GroupId = groupId;
            area.Elsewhere = 0;
            SetArea(groupId, area);
        }

        // ─── What is drawn ────────────────────────────────────────────────────────────

        // The picked NPC wanders, so its route is not what it walks.
        bool WandersNow(SpawnPoint sp) => sp != null && AreaOf(sp).IsOn;

        public bool DrawingArea => Engine.AreaEditor.Drawing;
        public void StartDrawingArea()
        {
            if (!EditModeEnabled || SpawnManager.Selected == null || !AreaKnown(SpawnManager.Selected)) return;
            CancelCreation();
            ExitGridMode();
            Engine.AreaEditor.Drawing = true;
        }
        public void StopDrawingArea() => Engine.AreaEditor.Drawing = false;

        // On the ground that the server would take, starting from where the NPC spawns.
        float HandleHeight(float x, float y)
        {
            var from = SpawnManager.Selected?.Model.Position.Z ?? Camera.Position.Z;
            var key = (x, y, from);
            if (_handleHeights.TryGetValue(key, out var known)) return known;
            if (_handleHeights.Count > 500) _handleHeights.Clear();
            var ground = new Vector3(x, y, new ServerMaps.WayFinder(null, null, Collider).GroundAt(y, x, from) ?? from);
            return _handleHeights[key] = Engine.AreaEditor.Surface(ground + new Vector3(0, 0, 1000), ground).Z;
        }
        readonly Dictionary<(float, float, float), float> _handleHeights = new Dictionary<(float, float, float), float>();
        CollisionManager.CollisionHelper _handleGround;
        ServerMaps.WayFinder _waterFinder;      // only for where the water is

        // Where the picked NPC can go in its area. Finding out takes a moment, so it runs in the background,
        // and again when something about it changes.
        readonly Dictionary<string, (WanderMap Map, GroundMap Ground)> _areaMaps = new Dictionary<string, (WanderMap, GroundMap)>();
        Task<(WanderMap, GroundMap)> _areaTask;
        string _areaAsked;
        ServerMaps.NpcPaths _areaPaths, _areaAskedPaths;
        GroundMap _areaShownMap;            // the last one of this NPC, while the next is made
        SpawnPoint _areaShownFor;

        static string AreaKey(WanderArea a, Vector3 at) =>
            FormattableString.Invariant($"{a.MinX} {a.MaxX} {a.MinY} {a.MaxY} {a.GoesAnywhere} {at.X:F0} {at.Y:F0} {at.Z:F0}");

        // Null while it isn't known yet, or without the server's maps.
        public WanderMap WanderMapOf(SpawnPoint sp) =>
            _areaMaps.TryGetValue(AreaKey(AreaOf(sp), DbPlace(sp)), out var known) ? known.Map : null;

        void WorkOutArea(SpawnPoint sp)
        {
            if (_areaPaths != _npcPaths)
            {
                _areaMaps.Clear();
                _waterFinder = null;
            }
            _areaPaths = _npcPaths;
            if (_waterFinder == null && _npcPaths?.Ready == true && Collider != null)
            {
                _waterFinder = _npcPaths.NewFinder(Collider);
                _handleHeights.Clear();
            }
            if (_areaTask != null && _areaTask.IsCompleted)
            {
                if (_areaTask.IsFaulted) Console.WriteLine($"[WanderMap] {_areaTask.Exception?.GetBaseException()}");
                if (_areaAskedPaths == _npcPaths)
                {
                    if (_areaMaps.Count > 50) _areaMaps.Clear();
                    _areaMaps[_areaAsked] = _areaTask.IsFaulted ? (null, null) : _areaTask.Result;
                }
                _areaTask = null;
            }
            if (sp == null || _areaTask != null || _npcPaths?.Ready != true || Collider == null || _npcPaths.Zone != CurrentZoneName) return;

            var area = AreaOf(sp).Clone();
            var at = DbPlace(sp);
            var key = AreaKey(area, at);
            if (!area.IsOn || !area.HasSize || _areaMaps.ContainsKey(key)) return;
            var ways = _npcPaths.NewFinder(Collider);
            (_areaAsked, _areaAskedPaths) = (key, _npcPaths);
            _areaTask = Task.Run(() =>
            {
                var map = WanderMap.Of(area, at, ways);
                return (map, Painted(map));
            });
        }

        static GroundMap Painted(WanderMap map)
        {
            // As fine as the parts of the squares that have some.
            var side = map.Parts.Count > 0 ? map.Side : 1;
            var (columns, rows) = (map.Columns * side, map.Rows * side);
            var colors = new byte[columns * rows * 4];
            var heights = new float[columns * rows];
            for (var i = 0; i < heights.Length; i++)
            {
                var (column, row) = (i % columns, i / columns);
                var square = row / side * map.Columns + column / side;
                var (place, height) = (map.Places[square], map.Heights[square]);
                if (map.Parts.TryGetValue(square, out var parts))
                {
                    var part = parts[row % side * side + column % side];
                    (place, height) = (part.Place, part.Height);
                }
                if (place == WanderMap.Place.Fine) colors[i * 4] = 255;
                if (place == WanderMap.Place.NoWay) colors[i * 4 + 1] = 255;
                heights[i] = height;
            }
            return new GroundMap
            {
                Corner = new Vector2(map.Y, map.X), Square = map.Size / side, Columns = columns, Rows = rows, Colors = colors,
                Heights = heights, HeightStep = map.Size,
            };
        }

        // Every frame, after the routes.
        void UpdateAreas()
        {
            var editor = Engine.AreaEditor;
            var sp = SpawnManager.Selected;
            if (sp == null || !EditModeEnabled) editor.Drawing = false;
            if (_handleGround != Collider) _handleHeights.Clear();
            _handleGround = Collider;

            var area = sp == null || SelectedGridId.HasValue || !Settings.ShowPathGrids ? null : AreaOf(sp);
            if (area != null && !(area.IsOn && area.HasSize)) area = null;
            editor.Shown = area != null && EditModeEnabled ? SceneBox(area) : (Box?)null;
            WorkOutArea(area == null || editor.Live != null ? null : sp);

            if (_areaShownFor != sp) _areaShownMap = null;
            _areaShownFor = sp;
            if (area != null && _areaMaps.TryGetValue(AreaKey(area, DbPlace(sp)), out var known)) _areaShownMap = known.Ground;

            var others = new List<Box>();
            if (Settings.ShowAreas)
                foreach (var other in SpawnManager.SpawnPoints.Select(AreaOf).Where(a => a.IsOn && a.HasSize && a != area).Distinct())
                    others.Add(SceneBox(other));
            Engine.SetAreas(editor.Live ?? (area == null ? (Box?)null : SceneBox(area)), editor.Drawing ? null : _areaShownMap, others);
        }

        // With all areas shown, a click on one picks an NPC that has it. Where they overlap, the smallest
        // one, and with the next click there the next bigger.
        WanderArea _areaClicked;
        void PickAreaAt(Vector3 scene)
        {
            if (!Settings.ShowAreas || GridModeActive) return;
            var here = SpawnManager.SpawnPoints.Select(p => (Spawn: p, Area: AreaOf(p)))
                .Where(p => p.Area.IsOn && p.Area.HasSize && p.Area.Contains(scene.Y, scene.X))
                .GroupBy(p => p.Area).OrderBy(g => g.Key.Width * g.Key.Height).ToList();
            if (here.Count == 0) return;
            var last = here.FindIndex(g => g.Key == _areaClicked);
            var next = here[(last + 1) % here.Count];
            _areaClicked = next.Key;
            SpawnManager.Select(next.OrderBy(p => Vector3.DistanceSquared(p.Spawn.Model.Position, scene)).First().Spawn.Model);
        }
    }
}

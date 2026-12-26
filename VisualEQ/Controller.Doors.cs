using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.ConverterCore;
using VisualEQ.Database.Models;
using VisualEQ.Database.Repositories;
using VisualEQ.DoorSystem;
using VisualEQ.EditSystem;
using VisualEQ.Engine;
using static VisualEQ.Engine.Globals;

namespace VisualEQ
{
    // Doors, levers, lifts, teleporters: everything in the `doors` table.
    public partial class Controller
    {
        public DoorManager DoorManager { get; } = new DoorManager();

        // The models that doors can have in this zone. Null while no zone is loaded.
        public ObjectModels DoorModels { get; private set; }
        // Names of the items that open doors, as far as they are known.
        public Dictionary<int, string> KeyNames { get; } = new Dictionary<int, string>();

        readonly Dictionary<string, PropModel> _propModels = new Dictionary<string, PropModel>(StringComparer.OrdinalIgnoreCase);

        void SetUpDoors()
        {
            var editor = Engine.PropEditor;
            editor.EditModeEnabled = Settings.EditModeEnabled;
            EditModeChanged += enabled => editor.EditModeEnabled = enabled;
            Engine.PropsShown = Settings.ShowDoors;
            editor.OnClicked += prop => DoorManager.Select(DoorOf(prop));
            editor.OnDragStarted += prop => DoorOf(prop)?.ShowOpen(false);
            editor.OnDragCompleted += (prop, from, to) =>
            {
                var door = DoorOf(prop);
                if (door == null || Vector3.DistanceSquared(from, to) < 0.0001f) return;
                ChangeDoor(door, "Moved", row => (row.PosX, row.PosY, row.PosZ) = (to.Y, to.X, to.Z));
            };
        }

        ZoneDoor DoorOf(Prop prop) => prop == null ? null : DoorManager.Doors.FirstOrDefault(d => ReferenceEquals(d.Prop, prop));

        // After the zone's geometry. GL thread.
        public void LoadDoorsSync(string zoneName)
        {
            ClearDoors();
            if (DbFactory == null) return;
            try
            {
                var rows = new DoorRepository(DbFactory).GetDoorsAsync(zoneName).GetAwaiter().GetResult();
                foreach (var row in rows) AddDoor(new ZoneDoor(row, row));
                var keys = rows.Select(r => r.KeyItem).Where(k => k > 0 && !KeyNames.ContainsKey(k)).Distinct().ToList();
                foreach (var key in new DoorRepository(DbFactory).GetItemNamesAsync(keys).GetAwaiter().GetResult()) KeyNames[key.Id] = key.Name;
                Console.WriteLine($"[Controller] Loaded {rows.Count} doors.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Door load error: {ex}");
            }
        }

        void ClearDoors()
        {
            foreach (var door in DoorManager.Doors) Engine.Props.Remove(door.Prop);
            DoorManager.Clear();
            _doorLandingShown = null;
            _propModels.Clear();
            DoorModels = null;
        }

        void AddDoor(ZoneDoor door)
        {
            DoorManager.Doors.Add(door);
            Engine.Props.Add(door.Prop);
            Dress(door);
            door.Place();
        }

        // Gives the door the model of its name. When the files don't have it the client shows another one.
        void Dress(ZoneDoor door)
        {
            if (DoorModels == null) DoorModels = Assets.ObjectsFor(CurrentZoneName);
            var name = door.Row.Name;
            door.ModelMissing = !DoorModels.Has(name);
            var shown = door.ModelMissing ? ObjectModels.StandIn : name;
            door.Prop.Model = ModelNamed(shown);
            door.Prop.Scale = ZoneDoor.ScaleOf(shown, CurrentZoneName);
        }

        PropModel ModelNamed(string name)
        {
            if (!_propModels.TryGetValue(name, out var model))
            {
                var obj = DoorModels.Get(name);
                _propModels[name] = model = obj == null ? null : Loader.LoadProp(Assets, obj);
            }
            return model;
        }

        // Puts a state of a door into the scene: null takes it away. For DoorChangeAction and restores.
        internal void SetDoor(int id, Door row, Door saved)
        {
            var door = DoorManager.Find(id);
            if (row == null)
            {
                if (door == null) return;
                if (ReferenceEquals(DoorManager.Selected, door)) DoorManager.ClearSelection();
                DoorManager.Doors.Remove(door);
                Engine.Props.Remove(door.Prop);
                return;
            }
            if (door == null)
            {
                AddDoor(new ZoneDoor(row, saved));
                return;
            }
            var renamed = !string.Equals(door.Row.Name, row.Name, StringComparison.OrdinalIgnoreCase);
            door.Set(row);
            door.Saved = saved;
            if (renamed) Dress(door);
        }

        // ─── Changes ──────────────────────────────────────────────────────────────────

        // One change that can be undone. `what` is the start of a sentence: "Moved".
        public void ChangeDoor(ZoneDoor door, string what, Action<Door> change)
        {
            var to = door.Row.Clone();
            change(to);
            ChangeDoor(door.Row, what, to);
        }

        // The same after the door was already shown in its new state, see TryDoor.
        public void ChangeDoor(Door from, string what, Door to)
        {
            if (Door.Differences(from, to).Any()) RecordAction(new DoorChangeAction(what, from, to));
        }

        // Shows a state while the user still drags a slider or types. Not a change yet.
        public void TryDoor(ZoneDoor door, Door row) => SetDoor(row.Id, row, door.Saved);

        // Where nothing stands in the way in front of the camera, on the floor there.
        Vector3 InFrontOfCamera()
        {
            var eye = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var ahead = Vector3.Normalize(Vector3.Transform(FpsCamera.Forward, Camera.LookRotation));
            var distance = 25f;
            var wall = Collider?.FindIntersection(eye, ahead);
            if (wall.HasValue) distance = Math.Min(distance, Math.Max(3, (wall.Value.Item2 - eye).Length() - 1));
            foreach (var prop in Engine.Props)
                if (!prop.Unseen && prop.Hit(eye, ahead) is float hit) distance = Math.Min(distance, Math.Max(3, hit - 2));
            var at = eye + ahead * distance;
            var floor = Collider?.FindIntersection(at + new Vector3(0, 0, 1), new Vector3(0, 0, -1));
            return floor.HasValue && at.Z - floor.Value.Item2.Z < 60 ? new Vector3(at.X, at.Y, floor.Value.Item2.Z) : at;
        }

        const string NoNumberLeft = "This zone already has 255 doors, more than that the game can't tell apart";

        // Adds a door in front of the camera and picks it. It does what others with this model do here.
        public void AddNewDoor(string model)
        {
            if (!EditModeEnabled || CurrentZoneName == null) return;
            var openType = DoorManager.Doors.Where(d => string.Equals(d.Row.Name, model, StringComparison.OrdinalIgnoreCase))
                .GroupBy(d => d.Row.OpenType).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key
                ?? (model.IndexOf("DOOR", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 56);
            var version = DoorManager.Doors.GroupBy(d => d.Row.Version).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
            if (!(FreeDoorNumber(version) is int number))
            {
                Note?.Invoke(NoNumberLeft);
                return;
            }
            var at = InFrontOfCamera();

            // A quarter turn that shows its front.
            var look = Vector3.Transform(FpsCamera.Forward, Camera.LookRotation);
            var heading = Math.Abs(look.X) > Math.Abs(look.Y) ? 0 : 128;
            Add(new Door
            {
                DoorId = number, Zone = CurrentZoneName, Version = version, Name = model, OpenType = openType,
                PosX = at.Y, PosY = at.X, PosZ = at.Z, Heading = heading,
            }, "Added");
        }

        void Add(Door row, string what)
        {
            row.Id = DoorManager.NextTempId();
            RecordAction(new DoorChangeAction(what, null, row));
            DoorManager.Select(DoorManager.Find(row.Id));
        }

        // Not one that comes free with the next save: taking that deletion back would need it again.
        public int? FreeDoorNumber(int version)
        {
            var leaving = PendingBuffer?.Doors.Values.Where(e => e.Original != null && e.Original.Version == version).Select(e => e.Original.DoorId);
            return DoorManager.FreeNumber(version, leaving ?? Enumerable.Empty<int>());
        }

        // Puts a copy next to the door and picks it.
        public void DuplicateDoor(ZoneDoor door)
        {
            if (!EditModeEnabled) return;
            if (!(FreeDoorNumber(door.Row.Version) is int number))
            {
                Note?.Invoke(NoNumberLeft);
                return;
            }
            var prop = door.Prop;
            var width = Math.Max(2, (prop.Max.Y - prop.Min.Y) * prop.Scale + 1);
            var side = Vector3.Transform(Vector3.UnitY, prop.Rotation);
            side.Z = 0;
            side = side.LengthSquared() < 0.01f ? Vector3.UnitX : Vector3.Normalize(side);
            // To the right as the user sees it.
            if (Vector3.Dot(side, Vector3.Transform(FpsCamera.Right, Camera.LookRotation)) < 0) side = -side;

            // Next to a door is mostly a wall. Then the copy goes in front of it, where the user can grab it.
            var move = side * width;
            var eye = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var way = prop.Middle + move - eye;
            var wall = way.LengthSquared() < 1 ? null : Collider?.FindIntersection(eye, Vector3.Normalize(way));
            if (wall.HasValue && (wall.Value.Item2 - eye).Length() < way.Length() - 0.5f)
            {
                var closer = new Vector3(eye.X - prop.Middle.X, eye.Y - prop.Middle.Y, 0);
                var distance = closer.Length();
                if (distance > 2) move = closer / distance * Math.Min(4, distance / 2);
            }

            var row = door.Row.Clone();
            row.DoorId = number;
            row.PosY += move.X;     // the scene's X is the database's Y
            row.PosX += move.Y;
            Add(row, "Copied");
        }

        // Players land where the user is now. A bit above the floor: the client sends back whoever is below it.
        public void LandHere(ZoneDoor door)
        {
            var eye = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var floor = Collider?.FindIntersection(eye, new Vector3(0, 0, -1));
            var z = floor.HasValue ? floor.Value.Item2.Z + 3 : eye.Z;
            var look = Vector3.Transform(FpsCamera.Forward, Camera.LookRotation);
            var heading = MathF.Round(MathF.Atan2(look.Y, look.X) * 256 / MathF.PI);
            ChangeDoor(door, "Set the landing of", row =>
            {
                (row.DestZone, row.DestX, row.DestY, row.DestZ) = (CurrentZoneName, MathF.Round(eye.Y, 1), MathF.Round(eye.X, 1), MathF.Round(z, 1));
                row.DestHeading = heading < 0 ? heading + 512 : heading;
            });
        }

        public void DeleteDoor(ZoneDoor door)
        {
            if (EditModeEnabled) RecordAction(new DoorChangeAction("Deleted", door.Row, null));
        }

        // Takes back everything that isn't saved about one door.
        public void RevertDoor(int id)
        {
            if (PendingBuffer != null && PendingBuffer.Doors.TryGetValue(id, out var edit))
                RecordAction(new DoorChangeAction("Took back the change of", edit.Current, edit.Original));
        }

        // ─── Unsaved changes as a whole ───────────────────────────────────────────────

        // From an earlier session. The buffer isn't the pending one yet.
        void RestoreDoors(EditBuffer buffer)
        {
            foreach (var (id, edit) in buffer.Doors)
            {
                if (id < 0) DoorManager.ReserveTempId(id);
                SetDoor(id, edit.Current, edit.Original);
            }
        }

        void TakeBackDoors()
        {
            foreach (var (id, edit) in PendingBuffer.Doors) SetDoor(id, edit.Original, edit.Original);
        }

        // After a save, before the buffer is emptied.
        void KeepSavedDoors(Dictionary<int, int> newIds)
        {
            if (PendingBuffer == null) return;
            foreach (var id in PendingBuffer.Doors.Keys)
            {
                var door = DoorManager.Find(id);
                if (door == null) continue;
                if (newIds != null && newIds.TryGetValue(id, out var real)) door.Row.Id = real;
                door.Saved = door.Row;
            }
        }

        // ─── Camera ───────────────────────────────────────────────────────────────────

        // From the side with room, a bit from above, with all of it in view.
        public void FrameDoor(ZoneDoor door)
        {
            _doorLandingShown = null;
            var prop = door.Prop;
            var middle = prop.Middle;
            var wanted = Math.Min(250, Math.Max(18, prop.Radius * 3.2f));
            var front = Vector3.Transform(Vector3.UnitX, prop.Rotation);
            front.Z = 0;
            front = front.LengthSquared() < 0.01f ? Vector3.UnitX : Vector3.Normalize(front);

            // Signs hang on a wall and some doors are inside one, so start right at the middle. What the door
            // itself is thick doesn't count when it stands in its frame.
            float Room(Vector3 way)
            {
                var wall = Collider?.FindIntersection(middle + way * 0.05f, way);
                return wall.HasValue ? Math.Min(wanted, (wall.Value.Item2 - middle).Length() - 2) : wanted;
            }
            // Rays only meet the front of a wall, so out of one they meet nothing: look back as well.
            bool Hidden(Vector3 way)
            {
                var from = middle + way * Math.Max(4, Room(way));
                var wall = Collider?.FindIntersection(from, -way);
                return wall.HasValue && (wall.Value.Item2 - middle).Length() > 1.5f && (wall.Value.Item2 - from).Length() < (middle - from).Length();
            }
            var side = new Vector3(-front.Y, front.X, 0);
            var slant = new Vector3(0, 0, 1);
            var ways = new[]
            {
                front, -front, side, -side,
                Vector3.Normalize(front + side), Vector3.Normalize(front - side), Vector3.Normalize(side - front), Vector3.Normalize(-front - side),
                Vector3.Normalize(front + slant), Vector3.Normalize(-front + slant),
            };
            // The side the camera is on already, unless another one has a lot more room. Its two faces before
            // the rest.
            var near = Camera.Position - middle;
            var best = ways.Select((way, i) => (Way: way, Score: Room(way) + (Vector3.Dot(way, near) > 0 ? 3 : 0) - (i < 2 ? 0 : i < 4 ? 8 : 6) - (Hidden(way) ? 1000 : 0)))
                .OrderByDescending(w => w.Score).First().Way;
            var eye = middle + best * Math.Max(4, Room(best)) + new Vector3(0, 0, best.Z > 0 ? 0 : Math.Min(4, prop.Radius * 0.5f));
            Camera.Position = eye - new Vector3(0, 0, FpsCamera.CameraHeight);
            Camera.LookAt(middle);
        }

        // The camera is at the landing of this door, so the way goes back now.
        ZoneDoor _doorLandingShown;
        public bool DoorLandingShown(ZoneDoor door) => ReferenceEquals(_doorLandingShown, door);

        // To where a teleporter leads and back, also when that is in another zone.
        public void GoToDoorLanding(ZoneDoor door)
        {
            if (!door.LeadsSomewhere) return;
            if (door.LandsHere)
            {
                if (DoorLandingShown(door))
                {
                    FrameDoor(door);
                    return;
                }
                _doorLandingShown = door;
                LookAtLanding(door.SceneLanding, door.SceneFacing, false);
                return;
            }
            _nextEnd = new LineEnd { From = door.Row.Zone, Zone = door.Row.DestZone, IsLanding = true, At = door.SceneLanding, Facing = door.SceneFacing };
            RequestClearCurrentZone();
        }

        // Every frame.
        void UpdateDoors()
        {
            foreach (var door in DoorManager.Doors)
                if (door.ShownOpen) door.Place();
            var lines = new List<(Vector3, Vector3, Vector4)>();
            var onTop = new List<(Vector3, Vector3, Vector4)>();
            if (Engine.PropsShown) DoorLines.Build(DoorManager, Settings.ShowDirtyMarkers, lines, onTop);
            Engine.SetPropLines(lines, onTop);
        }
    }
}

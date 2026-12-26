using System;
using System.Collections.Generic;
using System.Numerics;
using VisualEQ.Database.Models;
using VisualEQ.Engine;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.DoorSystem
{
    // One door of the zone: its row, with the unsaved changes, and what is drawn for it.
    public class ZoneDoor
    {
        public Door Row { get; private set; }

        // How the database has it. Null for a door that isn't saved yet.
        public Door Saved { get; internal set; }

        public readonly Prop Prop = new Prop();

        // The client's files have no such model, so players see a small bag in its place.
        public bool ModelMissing { get; internal set; }

        public DoorKind Kind => DoorKind.Of(Row.OpenType);
        public bool IsDirty => Saved == null || !ReferenceEquals(Row, Saved);

        // Rows sent open: a click then closes them.
        public bool StartsOpen => !IsKelethinLift(Row.Name) && (Row.DoorIsOpen != 0) != (Row.InvertState != 0);

        // Since when it is shown open, or null.
        float? OpenedAt;

        public ZoneDoor(Door row, Door saved)
        {
            Row = row;
            Saved = saved;
        }

        internal void Set(Door row)
        {
            Row = row;
            OpenedAt = null;
            Place();
        }

        // Rows of the scene are swapped: X here is Y in the database.
        public static Vector3 ToScene(float x, float y, float z) => new Vector3(y, x, z);
        public Vector3 ScenePosition => ToScene(Row.PosX, Row.PosY, Row.PosZ);
        public Vector3 SceneLanding => ToScene(Row.DestX, Row.DestY, Row.DestZ);

        // Where players look after a teleport. 0 is north, which is +X in the scene.
        public Vector3 SceneFacing => Vector3.Normalize(Vector3.Transform(Vector3.UnitX, SpawnSystem.SpawnManager.HeadingToRotation(Row.DestHeading)));

        public bool LeadsSomewhere => Kind.Teleports && !IsNowhere(Row.DestZone);
        public bool LandsHere => LeadsSomewhere && string.Equals(Row.DestZone, Row.Zone, StringComparison.OrdinalIgnoreCase);
        public static bool IsNowhere(string zone) => string.IsNullOrEmpty(zone) || zone.Equals("none", StringComparison.OrdinalIgnoreCase);

        // Shows what a player sees after a click, until it is called again.
        public bool ShownOpen => OpenedAt != null;
        public void ShowOpen(bool open)
        {
            OpenedAt = open ? FrameTime : (float?)null;
            Place();
        }

        // Puts the model where it belongs at this moment.
        public void Place()
        {
            var pose = new DoorPose();
            if (Kind.Moves)
            {
                var open = Kind.OpenPose(Row);
                if (OpenedAt is float since)
                {
                    pose = Kind.PoseAt(Row, FrameTime - since);
                    if (StartsOpen && !Kind.Spins)
                        pose = new DoorPose { Offset = open.Offset - pose.Offset, Heading = open.Heading - pose.Heading, Incline = open.Incline - pose.Incline };
                }
                else if (StartsOpen) pose = open;
            }
            Prop.Position = ScenePosition;
            Prop.Offset = pose.Offset;
            Prop.Rotation = Turned(Row.Heading + pose.Heading, Row.Incline + pose.Incline);
            Prop.Unseen = DoorKind.IsUnseen(Row);
        }

        // The same as for the zone's own objects, see Converter.BuildWldZone.
        static Quaternion Turned(float heading, float incline) =>
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, heading * MathF.PI / 256) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, incline * MathF.PI / 256);

        // The server always sends these two at rest (BuildTrilogyDoorWire).
        static bool IsKelethinLift(string name) =>
            name.StartsWith("FELE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FAYLEVATOR", StringComparison.OrdinalIgnoreCase);

        // The client makes a few models bigger or smaller (0x4112df). It compares the start of the name.
        static readonly HashSet<string> SmallCities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kaladima", "kaladimb", "rivervale", "akanon" };
        public static float ScaleOf(string model, string zone)
        {
            bool Is(string start) => model.StartsWith(start, StringComparison.OrdinalIgnoreCase);
            if (Is("BBBOARD")) return 1.5f;
            if (SmallCities.Contains(zone)) return Is("IT70") || Is("IT74") ? 0.8f : 1f;
            return Is("IT66") || Is("IT69") || Is("IT73") ? 1.5f : Is("IT74") ? 1.3f : 1f;
        }

        // Without a destination a teleporter only tells quest scripts that somebody clicked it.
        public string What => !Kind.Teleports ? Kind.Name : LeadsSomewhere ? "Teleporter" : "Thing to click";
        public string Title => $"{Row.Name} {Row.DoorId}";
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;

namespace VisualEQ.DoorSystem
{
    // Where a door is while it opens, next to where it rests. Heading and incline have 512 to a turn.
    public struct DoorPose
    {
        public Vector3 Offset; // scene axes
        public float Heading, Incline;
    }

    // What the Trilogy client does with each `opentype`. Read from its code: the motion at 0x408482 and
    // 0x4082f0, the sounds at 0x4bdf41, the times at 0x4bddf1, the look at 0x4bd55f.
    public sealed class DoorKind
    {
        public enum Group { Doors, Sliding, Rising, Switches, Teleporters, Still, Hidden, Turning, Traps, Other }

        public readonly int Type;
        public readonly Group In;
        public readonly string Name;

        // What `door_param` means here, or null when the client ignores it.
        public readonly string Param;

        // How far the door is from rest once open, for a row and its heading, and the seconds that takes.
        readonly Func<Door, DoorPose> Opened;
        readonly Func<Door, float> OpenSeconds;

        // Turns of 512 per second, for what turns as long as it is on.
        readonly float SpinSpeed;
        readonly bool SpinsIncline;

        DoorKind(int type, Group group, string name, Func<Door, DoorPose> opened = null, Func<Door, float> seconds = null, string param = null,
            float spin = 0, bool spinsIncline = false)
        {
            Type = type;
            In = group;
            Name = name;
            Opened = opened;
            OpenSeconds = seconds;
            Param = param;
            SpinSpeed = spin;
            SpinsIncline = spinsIncline;
        }

        public bool Teleports => Type == 57 || Type == 58;
        public bool IsEffect => Type == 53;
        public bool Moves => Opened != null || SpinSpeed != 0;
        public bool Spins => SpinSpeed != 0;
        public bool CanBeUsed => Type < 53 || Type > 56;

        // A spell effect has no model, and the client hides two more kinds of doors (0x4bd55f).
        public static bool IsUnseen(Door d) => d.OpenType == 53 || d.OpenType == 54 || d.OpenType == 57 && d.Incline == 1;

        // The pose `seconds` after someone opened it.
        public DoorPose PoseAt(Door d, float seconds)
        {
            var pose = new DoorPose();
            if (Opened != null)
            {
                var open = Opened(d);
                var part = Math.Min(1, seconds / Math.Max(0.01f, OpenSeconds(d)));
                pose = new DoorPose { Offset = open.Offset * part, Heading = open.Heading * part, Incline = open.Incline * part };
            }
            var turned = SpinSpeed * seconds % 512;
            if (SpinsIncline) pose.Incline += turned;
            else pose.Heading += turned;
            return pose;
        }

        public float Seconds(Door d) => OpenSeconds == null ? 0 : OpenSeconds(d);

        public DoorPose OpenPose(Door d) => Opened == null ? new DoorPose() : Opened(d);

        // ─── The table ────────────────────────────────────────────────────────────────

        // The client moves doors by a speed for every 20 milliseconds.
        const float Steps = 50;

        static DoorKind Swing(int type, string name, float by, float speed = 8) =>
            new DoorKind(type, Group.Doors, name, d => new DoorPose { Heading = by }, d => Math.Abs(by) / (speed * Steps));

        static DoorKind Tilt(int type, Group group, string name, float speed, float by = 128) =>
            new DoorKind(type, group, name, d => new DoorPose { Incline = -by }, d => by / (speed * Steps));

        // Along its own width. The client only knows the four straight headings; anything else goes like 0.
        static Vector3 Along(Door d, float distance) =>
            d.Heading == 128 ? new Vector3(distance, 0, 0) : d.Heading == 256 ? new Vector3(0, distance, 0)
            : d.Heading == 384 ? new Vector3(-distance, 0, 0) : new Vector3(0, -distance, 0);

        // Along its thickness (0x408bf5).
        static Vector3 Through(Door d, float distance) =>
            d.Heading == 0 ? new Vector3(distance, 0, 0) : d.Heading == 128 ? new Vector3(0, distance, 0)
            : d.Heading == 256 ? new Vector3(-distance, 0, 0) : new Vector3(0, -distance, 0);

        static DoorKind Slide(int type, string name, float distance) =>
            new DoorKind(type, Group.Sliding, name, d => new DoorPose { Offset = Along(d, distance) }, d => distance / (0.35f * Steps));

        static DoorKind Rise(int type, Group group, string name, Func<Door, float> distance, float speed = 0.45f, string param = null) =>
            new DoorKind(type, group, name, d => new DoorPose { Offset = new Vector3(0, 0, distance(d)) }, d => Math.Abs(distance(d)) / (speed * Steps), param);

        static DoorKind Push(int type, Group group, string name, float distance, float speed) =>
            new DoorKind(type, group, name, d => new DoorPose { Offset = Through(d, distance) }, d => Math.Abs(distance) / (speed * Steps));

        static DoorKind SlideAndLift(int type, string name, int side, int up) => new DoorKind(type, Group.Sliding, name,
            d => new DoorPose { Offset = Along(d, side * Distance22(d)) + new Vector3(0, 0, up * d.DoorParam) },
            d => Math.Max(Distance22(d) / (0.35f * Steps), Math.Abs(d.DoorParam) / (0.45f * Steps)), "Distance");

        static float Distance22(Door d) => d.DoorParam > 0 ? d.DoorParam : 22;

        static DoorKind Spin(int type, Group group, string name, float speed, bool incline) =>
            new DoorKind(type, group, name, spin: speed * Steps, spinsIncline: incline);

        static readonly Dictionary<int, DoorKind> All = Build().ToDictionary(k => k.Type);

        static IEnumerable<DoorKind> Build()
        {
            yield return Swing(0, "Wooden door", 128);
            yield return Swing(5, "Wooden door, other way", -128);
            yield return Swing(1, "Metal door", 128);
            yield return Swing(6, "Metal door, other way", -128);
            yield return Swing(2, "Stone door", 128);
            yield return Swing(7, "Stone door, other way", -128);
            yield return Swing(3, "Silent door", 128);
            yield return Swing(4, "Silent door", 128);

            foreach (var type in new[] { 10, 11, 12 }) yield return Slide(type, "Slides 8 units", 8);
            foreach (var type in new[] { 15, 16, 17 }) yield return Slide(type, "Slides 10 units", 10);
            foreach (var type in new[] { 20, 21, 22 }) yield return Slide(type, "Slides 14 units", 14);
            foreach (var type in new[] { 25, 26, 27 })
                yield return new DoorKind(type, Group.Sliding, "Slides as far as you set",
                    d => new DoorPose { Offset = Along(d, Distance22(d)) }, d => Distance22(d) / (0.35f * Steps), "Distance (0 is 22)");
            yield return SlideAndLift(78, "Slides and rises", 1, 1);
            yield return SlideAndLift(79, "Slides the other way and rises", -1, 1);
            yield return SlideAndLift(80, "Slides and sinks", 1, -1);
            yield return SlideAndLift(81, "Slides the other way and sinks", -1, -1);

            foreach (var type in new[] { 60, 61, 62 }) yield return Rise(type, Group.Rising, "Gate, rises 8 units", d => 8);
            foreach (var type in new[] { 65, 66, 67 }) yield return Rise(type, Group.Rising, "Gate, rises 10 units", d => 10);
            foreach (var type in new[] { 70, 71, 72 }) yield return Rise(type, Group.Rising, "Gate, rises 14 units", d => 14);
            foreach (var type in new[] { 75, 76, 77 }) yield return Rise(type, Group.Rising, "Gate, rises as far as you set", Distance22, param: "Distance (0 is 22)");
            yield return Rise(59, Group.Rising, "Lift", d => d.DoorParam, param: "Rises");
            yield return Tilt(30, Group.Rising, "Drawbridge", 10);
            yield return Tilt(35, Group.Rising, "Hatch", 16);

            yield return Tilt(40, Group.Switches, "Lever", 8);
            foreach (var type in new[] { 45, 109 }) yield return Push(type, Group.Switches, "Button", -1, 0.05f);

            yield return new DoorKind(58, Group.Teleporters, "Teleporter, or thing to click");
            yield return new DoorKind(57, Group.Teleporters, "Teleporter, or thing to click"); // the server treats both the same

            yield return new DoorKind(56, Group.Still, "Stands there");
            yield return new DoorKind(55, Group.Still, "Stands there, or message board");
            yield return new DoorKind(54, Group.Hidden, "Unseen block");
            yield return new DoorKind(53, Group.Hidden, "Spell effect", param: "Spell number");

            yield return Spin(100, Group.Turning, "Turns slowly", 3, false);
            yield return Spin(101, Group.Turning, "Turns", 9, false);
            yield return Spin(102, Group.Turning, "Turns fast", 15, false);
            yield return Spin(105, Group.Turning, "Wheel, turns slowly", 3, true);
            yield return Spin(106, Group.Turning, "Wheel, turns", 9, true);
            yield return Spin(107, Group.Turning, "Wheel, turns fast", 15, true);

            yield return new DoorKind(115, Group.Traps, "Blade, moves 20 units", d => new DoorPose { Offset = Through(d, 20) }, d => 20 / (0.75f * Steps), spin: 45 * Steps, spinsIncline: true);
            yield return new DoorKind(116, Group.Traps, "Blade, moves 40 units", d => new DoorPose { Offset = Through(d, 40) }, d => 40 / (0.75f * Steps), spin: 45 * Steps, spinsIncline: true);
            yield return Rise(120, Group.Traps, "Spears", d => -10, 1);
            yield return Push(125, Group.Traps, "Darts", 10, 0.75f);
            yield return Tilt(130, Group.Traps, "Swinging blade", 16, 248);
            yield return new DoorKind(135, Group.Traps, "Trap that stands still");
            yield return Rise(140, Group.Traps, "Floor that drops", d => -10, 1);
            yield return Rise(145, Group.Traps, "Floor that sinks slowly", d => -10, 0.25f);
            yield return Rise(146, Group.Traps, "Deadly floor that drops", d => -10, 1);
            yield return Push(150, Group.Traps, "Wall that moves", 10, 1);
            yield return Push(151, Group.Traps, "Wall that moves slowly", 10, 0.25f);
            yield return Push(152, Group.Traps, "Deadly wall that moves", 10, 1);
        }

        public static DoorKind Of(int type) =>
            All.TryGetValue(type, out var kind) ? kind : new DoorKind(type, Group.Other, "Does nothing");

        // One kind for each thing it can do: 11 and 12 do the same as 10. In the order of the table.
        public static readonly IReadOnlyList<DoorKind> Choices = All.Values.GroupBy(k => k.Name).Select(g => g.First()).ToList();

        // The choice that does the same as this kind.
        public DoorKind Choice => Choices.FirstOrDefault(k => k.Name == Name) ?? this;

        public static string NameOf(Group group)
        {
            switch (group)
            {
                case Group.Doors: return "Swing open";
                case Group.Sliding: return "Slide";
                case Group.Rising: return "Rise or tilt";
                case Group.Switches: return "Levers and buttons";
                case Group.Teleporters: return "Teleporters";
                case Group.Still: return "Stand there";
                case Group.Hidden: return "Unseen";
                case Group.Turning: return "Keep turning";
                case Group.Traps: return "Traps";
                default: return "Others";
            }
        }
    }
}

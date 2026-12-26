using System;
using System.Collections.Generic;
using System.Numerics;
using VisualEQ.Engine;

namespace VisualEQ.DoorSystem
{
    // The lines around doors: a frame around the picked one, an outline for what players don't see,
    // and where a teleporter leads.
    static class DoorLines
    {
        static readonly Vector4 Picked = new Vector4(0.25f, 1f, 0.35f, 0.95f);      // the same green as a picked NPC
        static readonly Vector4 Unsaved = new Vector4(1f, 0.55f, 0.15f, 0.95f);
        static readonly Vector4 Unseen = new Vector4(0.72f, 0.5f, 1f, 0.8f);
        static readonly Vector4 Missing = new Vector4(1f, 0.35f, 0.3f, 0.95f);
        static readonly Vector4 Way = new Vector4(0.3f, 0.95f, 1f, 0.95f);          // like the landings of zone lines

        public static void Build(DoorManager doors, bool markUnsaved,
            List<(Vector3, Vector3, Vector4)> lines, List<(Vector3, Vector3, Vector4)> onTop)
        {
            foreach (var door in doors.Doors)
            {
                if (ReferenceEquals(door, doors.Selected))
                {
                    var color = door.IsDirty && markUnsaved ? Unsaved : Picked;
                    Box(onTop, door.Prop, color, 0.15f);
                    if (door.LandsHere) Landing(onTop, door);
                    // What a lever opens belongs to it.
                    if (doors.Opens(door) is ZoneDoor opened) Link(onTop, door, opened);
                    foreach (var opener in doors.OpenersOf(door)) Link(onTop, opener, door);
                    continue;
                }
                if (door.IsDirty && markUnsaved) Box(lines, door.Prop, Unsaved, 0.1f);
                else if (door.ModelMissing) Box(lines, door.Prop, Missing, 0.1f);
                else if (door.Prop.Unseen || door.Prop.Model == null) Box(lines, door.Prop, Unseen, 0);
            }
        }

        static void Box(List<(Vector3, Vector3, Vector4)> lines, Prop prop, Vector4 color, float margin)
        {
            var (min, max, transform) = (prop.Min - new Vector3(margin), prop.Max + new Vector3(margin), prop.Transform);
            var corners = new Vector3[8];
            for (var i = 0; i < 8; i++)
                corners[i] = Vector3.Transform(new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z), transform);
            for (var i = 0; i < 8; i++)
                foreach (var side in new[] { 1, 2, 4 })
                    if ((i & side) == 0) lines.Add((corners[i], corners[i | side], color));
        }

        static void Link(List<(Vector3, Vector3, Vector4)> lines, ZoneDoor opener, ZoneDoor opened) =>
            Arrow(lines, opener.Prop.Middle, opened.Prop.Middle, Way);

        static void Landing(List<(Vector3, Vector3, Vector4)> lines, ZoneDoor door)
        {
            var at = door.SceneLanding;
            lines.Add((door.Prop.Middle, at, Way));
            const float size = 3;
            for (var i = 0; i < 16; i++)
            {
                Vector3 Edge(int step) => at + new Vector3(MathF.Cos(step * MathF.PI / 8), MathF.Sin(step * MathF.PI / 8), 0) * size;
                lines.Add((Edge(i), Edge(i + 1), Way));
            }
            Arrow(lines, at, at + door.SceneFacing * 8, Way);
        }

        static void Arrow(List<(Vector3, Vector3, Vector4)> lines, Vector3 from, Vector3 to, Vector4 color)
        {
            lines.Add((from, to, color));
            var way = to - from;
            if (way.LengthSquared() < 0.01f) return;
            var length = Math.Min(2.5f, way.Length() * 0.4f);
            way = Vector3.Normalize(way);
            var side = Math.Abs(way.Z) > 0.95f ? Vector3.UnitX : Vector3.Normalize(Vector3.Cross(way, Vector3.UnitZ));
            lines.Add((to, to - way * length + side * length * 0.6f, color));
            lines.Add((to, to - way * length - side * length * 0.6f, color));
        }
    }
}

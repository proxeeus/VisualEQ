using System;
using System.Collections.Generic;
using System.Linq;

namespace VisualEQ.Database.Models
{
    // Where the NPCs of a spawn group wander about: a box from above, in database coordinates. The server
    // calls it a roambox and keeps it in `spawngroup`, so all spawns of the group share it.
    //
    // What the server does with it is in NPC::AI_DoMovement; keep WanderSystem in step with that.
    public class WanderArea
    {
        public int GroupId { get; set; }

        // How far they go at a time, along each axis. 0: they don't wander, whatever the box is.
        public float Dist { get; set; }
        public float MinX { get; set; }
        public float MaxX { get; set; }
        public float MinY { get; set; }
        public float MaxY { get; set; }

        // How long they wait in between, in milliseconds.
        public int MinDelay { get; set; } = 15000;
        public int Delay { get; set; } = 45000;

        // Not a column: how many spawns of other zones have this group.
        public int Elsewhere { get; set; }

        public bool IsOn => Dist > 0;
        public float Width => MaxX - MinX;
        public float Height => MaxY - MinY;
        public float LongestSide => Math.Max(Width, Height);
        public bool HasSize => Width >= 1 && Height >= 1;
        public bool GoesAnywhere => Dist >= LongestSide;

        public bool Contains(float x, float y, float slack = 0) =>
            x >= MinX - slack && x <= MaxX + slack && y >= MinY - slack && y <= MaxY + slack;

        // The server draws a time in between only when they differ and none is 0.
        public const int FixedWait = 14000;
        public bool WaitVaries => MinDelay > 0 && Delay > MinDelay;

        public WanderArea Clone() => (WanderArea)MemberwiseClone();

        public sealed class Column
        {
            public readonly string Name;
            public readonly Func<WanderArea, object> Get;
            public Column(string name, Func<WanderArea, object> get) { Name = name; Get = get; }
        }

        public static readonly IReadOnlyList<Column> Columns = new[]
        {
            new Column("dist", a => a.Dist), new Column("min_x", a => a.MinX), new Column("max_x", a => a.MaxX),
            new Column("min_y", a => a.MinY), new Column("max_y", a => a.MaxY),
            new Column("mindelay", a => a.MinDelay), new Column("delay", a => a.Delay),
        };

        public static IEnumerable<Column> Differences(WanderArea a, WanderArea b) => Columns.Where(c => !Same(c.Get(a), c.Get(b)));

        static bool Same(object a, object b) =>
            a is float x && b is float y ? Math.Abs(x - y) <= 0.0005f + Math.Abs(y) * 1e-6f : Equals(a, b);
    }
}

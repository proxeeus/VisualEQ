using System;
using System.Collections.Generic;
using System.Linq;

namespace VisualEQ.Database.Models
{
    // One row of `doors`: a door, a lever, a lift, a teleporter, or a thing that only stands there.
    // Positions are in database coordinates, like every other table; scene code swaps X and Y.
    public class Door
    {
        public int Id { get; set; }
        public int DoorId { get; set; }
        public string Zone { get; set; }
        public int Version { get; set; }
        public string Name { get; set; } = "";

        public float PosY { get; set; }
        public float PosX { get; set; }
        public float PosZ { get; set; }
        public float Heading { get; set; }     // 512 is a full turn
        public int Incline { get; set; }       // the same units, tilted forward
        public int Size { get; set; } = 100;   // the Trilogy client never hears of it

        public int OpenType { get; set; }      // see DoorKind
        public int DoorParam { get; set; }     // how far, how long or which spell: it depends on OpenType
        public int InvertState { get; set; }
        public int DoorIsOpen { get; set; }
        public int CloseTimerMs { get; set; } = 5000;
        public int DisableTimer { get; set; }

        public int Guild { get; set; }
        public int LockPick { get; set; }
        public int KeyItem { get; set; }
        public int NoKeyRing { get; set; }

        public int TriggerDoor { get; set; }
        public int TriggerType { get; set; }

        public string DestZone { get; set; } = "NONE";
        public uint DestInstance { get; set; }
        public float DestX { get; set; }
        public float DestY { get; set; }
        public float DestZ { get; set; }
        public float DestHeading { get; set; }

        public float Buffer { get; set; }
        public uint ClientVersionMask { get; set; } = 4294967295;
        public int IsLdonDoor { get; set; }
        public int DzSwitchId { get; set; }
        public int MinExpansion { get; set; } = -1;
        public int MaxExpansion { get; set; } = -1;
        public string ContentFlags { get; set; }
        public string ContentFlagsDisabled { get; set; }

        public Door Clone() => (Door)MemberwiseClone();

        public sealed class Column
        {
            public readonly string Name;
            public readonly Func<Door, object> Get;
            public Column(string name, Func<Door, object> get) { Name = name; Get = get; }
        }

        // Every column but the id.
        public static readonly IReadOnlyList<Column> Columns = new[]
        {
            new Column("doorid", d => d.DoorId), new Column("zone", d => d.Zone), new Column("version", d => d.Version), new Column("name", d => d.Name),
            new Column("pos_y", d => d.PosY), new Column("pos_x", d => d.PosX), new Column("pos_z", d => d.PosZ), new Column("heading", d => d.Heading),
            new Column("opentype", d => d.OpenType), new Column("guild", d => d.Guild), new Column("lockpick", d => d.LockPick),
            new Column("keyitem", d => d.KeyItem), new Column("nokeyring", d => d.NoKeyRing), new Column("triggerdoor", d => d.TriggerDoor),
            new Column("triggertype", d => d.TriggerType), new Column("disable_timer", d => d.DisableTimer), new Column("doorisopen", d => d.DoorIsOpen),
            new Column("door_param", d => d.DoorParam), new Column("dest_zone", d => d.DestZone), new Column("dest_instance", d => d.DestInstance),
            new Column("dest_x", d => d.DestX), new Column("dest_y", d => d.DestY), new Column("dest_z", d => d.DestZ), new Column("dest_heading", d => d.DestHeading),
            new Column("invert_state", d => d.InvertState), new Column("incline", d => d.Incline), new Column("size", d => d.Size), new Column("buffer", d => d.Buffer),
            new Column("client_version_mask", d => d.ClientVersionMask), new Column("is_ldon_door", d => d.IsLdonDoor),
            new Column("close_timer_ms", d => d.CloseTimerMs), new Column("dz_switch_id", d => d.DzSwitchId),
            new Column("min_expansion", d => d.MinExpansion), new Column("max_expansion", d => d.MaxExpansion),
            new Column("content_flags", d => d.ContentFlags), new Column("content_flags_disabled", d => d.ContentFlagsDisabled),
        };

        // The columns in which two rows differ. A float that went through a slider and back counts as the same.
        public static IEnumerable<Column> Differences(Door a, Door b) => Columns.Where(c => !Same(c.Get(a), c.Get(b)));

        static bool Same(object a, object b) =>
            a is float x && b is float y ? Math.Abs(x - y) <= 0.0005f + Math.Abs(y) * 1e-6f : Equals(a, b);
    }
}

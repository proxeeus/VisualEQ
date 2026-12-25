namespace VisualEQ.Database.Models
{
    // Grid-level metadata from the `grid` table. Waypoints (grid_entries) reference this
    // via (gridid, zoneid).
    //
    // Type — wander behavior (the server's grid types, zone/common.h):
    //   0=Circular, 1=Random (10 nearest), 2=Random, 3=Patrol, 4=One-way then respawn,
    //   5=Random (5 nearest in sight), 6=One-way then depop, 7=Center point,
    //   8=Random center point, 9=Random along path
    // Type2 — pause behavior:
    //   0=Half-random pause, 1=Full pause, 2=Full-random pause
    public class Grid
    {
        public int Id { get; set; }
        public int ZoneId { get; set; }
        public int Type { get; set; }
        public int Type2 { get; set; }
    }
}

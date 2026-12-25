using System;
using System.Numerics;
using CollisionManager;

namespace VisualEQ.GridHealth
{
    // Tells whether an NPC can go from one waypoint to the next in a straight line. The server routes
    // around walls by itself (nav mesh), so a blocked line isn't fatal: the NPC just takes another way
    // than the line shows.
    //
    // Walks the line in small steps on the zone's collision geometry, following the floor, so a hill
    // or a flight of stairs isn't taken for a wall. Takes DB coordinates; the geometry has X and Y swapped.
    public sealed class WallCheck
    {
        const float Step = 4f;
        const float Chest = 3.5f;           // height above the floor that has to be free
        const float ClimbReach = 5f;        // highest step up between two steps
        const float DropReach = 15f;        // floor farther down than this: the NPC swims or flies
        const float SteepNormal = 0.6f;     // surfaces flatter than this are floor, not wall
        const float FloorMismatch = 6f;

        static readonly Vector3 Down = new Vector3(0, 0, -1);
        readonly CollisionHelper _collider;

        public WallCheck(CollisionHelper collider) => _collider = collider;

        public bool IsClear(Vector3 from, Vector3 to)
        {
            var a = new Vector3(from.Y, from.X, from.Z);
            var b = new Vector3(to.Y, to.X, to.Z);
            var flat = new Vector2(b.X - a.X, b.Y - a.Y).Length();
            if (flat < 0.5f) return true;

            var floor = Floor(a);
            if (floor == null || Floor(b) == null) return !Hits(a, b);

            var steps = (int)MathF.Ceiling(flat / Step);
            var here = new Vector3(a.X, a.Y, floor.Value);
            for (var i = 1; i <= steps; i++)
            {
                var next = Vector3.Lerp(a, b, i / (float)steps);
                next.Z = here.Z;
                var ground = Floor(next);
                if (ground == null) return !Hits(a, b);
                next.Z = ground.Value;
                if (Hits(here + new Vector3(0, 0, Chest), next + new Vector3(0, 0, Chest))) return false;
                here = next;
            }
            // Ending up on another storey means the straight line isn't the way.
            return MathF.Abs(here.Z - Floor(b).Value) <= FloorMismatch;
        }

        float? Floor(Vector3 p)
        {
            var hit = _collider.FindIntersection(p + new Vector3(0, 0, ClimbReach), Down);
            if (hit == null || p.Z - hit.Value.Item2.Z > DropReach) return null;
            return hit.Value.Item2.Z;
        }

        // Triangles only stop rays on their front, so look from both ends.
        bool Hits(Vector3 a, Vector3 b) => HitsOneWay(a, b) || HitsOneWay(b, a);

        bool HitsOneWay(Vector3 a, Vector3 b)
        {
            var length = Vector3.Distance(a, b);
            if (length < 0.01f) return false;
            var hit = _collider.FindIntersection(a, (b - a) / length);
            return hit != null && Vector3.Distance(a, hit.Value.Item2) < length &&
                   MathF.Abs(hit.Value.Item1.Normal.Z) < SteepNormal;
        }
    }
}

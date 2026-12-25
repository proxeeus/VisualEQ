using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;
using VisualEQ.ServerMaps;

namespace VisualEQ.ZonePointSystem
{
    // Finds zone line walls that zone the wrong people.
    //
    // The server doesn't look at which way a player walks. A wall above 0 fires for everyone on its
    // higher side, one below 0 for everyone on its lower side (TrilogyClient::CheckTrilogyZoneLines).
    // That is right at the outer edge of a zone. Where the zone itself lies on that side, the wall
    // zones the people inside and misses those who leave. And a wall has no end on that side: where the
    // zone goes on somewhere behind it, it catches the people there too (Cabilis West, until 2026-12-25:
    // a wall across the tunnel to Cabilis East also covered the south of the city). Neither can be put
    // right with a wall: only boxes, just past it, do the job there.
    //
    // Which side is the inside: the one the zone's NPCs reach first, on the server's own maps.
    public static class WallSide
    {
        public sealed class Finding
        {
            public bool WrongWay;               // it catches the people inside, not those who leave
            public bool TooFar;                 // it also catches people in another part of the zone
            public List<TrilogyZonePoint> Boxes;    // the same line as boxes that work; null when none were found

            public bool Bad => WrongWay || TooFar;
        }

        const int Places = 7;                   // along the wall
        const int Neighbors = 10;               // NPCs asked, for each place
        const float SameFloor = 8f;
        const float ChestHigh = 5f;
        const float WidestWall = 300f;          // for boxes in its place
        const float FarBehind = 200f;           // NPCs nearer than this stand at the edge of the zone
        const int Half = 15;                    // of a box. The server lets people go straight back only after
                                                // twice that (ArmTrilogyZoneInGuard), so big ones seem broken
        const float Past = 6f;                  // from the wall to a box
        const int MostBoxes = 6;
        static readonly float[] Steps = { 8f, 16f, 30f };

        // Null when the maps don't tell. DB coordinates. Slow: not for the main thread.
        public static Finding Check(TrilogyZonePoint wall, IReadOnlyList<Vector3> npcs, WayFinder ways)
        {
            if (wall.UseNewZoning != 1 && wall.UseNewZoning != 2) return null;
            var line = wall.UseNewZoning == 1 ? wall.X : wall.Y;
            if (ZonePointWildcards.IsWildcard(line) || line == 0) return null;
            var firing = line > 0 ? 1f : -1f;

            float safeVotes = 0, firingVotes = 0;
            foreach (var along in PlacesAlong(wall, npcs))
            {
                var pair = BothSides(wall, line, along, ways);
                if (pair == null) continue;
                var (low, high) = pair.Value;
                var apart = Vector3.Distance(low, high);
                foreach (var npc in npcs.OrderBy(n => Vector3.DistanceSquared(n, low)).Take(Neighbors))
                {
                    var toLow = ways.Length(npc, low);
                    var toHigh = ways.Length(npc, high);
                    if (toLow == null || toHigh == null || Math.Abs(toLow.Value - toHigh.Value) < apart * 0.5f) continue;
                    if (toLow < toHigh == firing > 0) safeVotes++;
                    else firingVotes++;
                }
            }

            var votes = safeVotes + firingVotes;
            if (votes >= 5 && firingVotes >= votes * 0.75f)
                return new Finding { WrongWay = true, Boxes = BoxesFor(wall, line, -firing, npcs, ways) };
            if (npcs.Any(n => (Across(wall, n) - line) * firing > FarBehind && InBand(wall, n)))
                return new Finding { TooFar = true, Boxes = BoxesFor(wall, line, firing, npcs, ways) };
            return votes >= 5 && safeVotes >= votes * 0.75f ? new Finding() : null;
        }

        static float Across(TrilogyZonePoint wall, Vector3 p) => wall.UseNewZoning == 1 ? p.X : p.Y;
        static float Along(TrilogyZonePoint wall, Vector3 p) => wall.UseNewZoning == 1 ? p.Y : p.X;

        static bool InBand(TrilogyZonePoint wall, Vector3 p) =>
            (wall.MinVert == 0 || Along(wall, p) >= wall.MinVert) && (wall.MaxVert == 0 || Along(wall, p) <= wall.MaxVert);

        static Vector3 At(TrilogyZonePoint wall, float across, float along, float z) =>
            wall.UseNewZoning == 1 ? new Vector3(across, along, z) : new Vector3(along, across, z);

        static bool HasEnds(TrilogyZonePoint wall) => wall.MinVert != 0 && wall.MaxVert != 0 && wall.MaxVert > wall.MinVert;

        static IEnumerable<float> PlacesAlong(TrilogyZonePoint wall, IReadOnlyList<Vector3> npcs)
        {
            var own = wall.UseNewZoning == 1 ? wall.Y : wall.X;
            // A wall without ends runs through the whole zone.
            var min = wall.MinVert != 0 ? wall.MinVert : npcs.Count > 0 ? npcs.Min(n => Along(wall, n)) : own - 300f;
            var max = wall.MaxVert != 0 ? wall.MaxVert : npcs.Count > 0 ? npcs.Max(n => Along(wall, n)) : own + 300f;
            if (own >= min && own <= max) yield return own;
            for (var i = 0; i < Places; i++) yield return min + (max - min) * (i + 0.5f) / Places;
        }

        // A place on either side of the wall with a straight way between them: on the lower side, on the higher.
        static (Vector3 Low, Vector3 High)? BothSides(TrilogyZonePoint wall, float line, float along, WayFinder ways)
        {
            foreach (var step in Steps)
            {
                var low = At(wall, line - step, along, 0);
                var high = At(wall, line + step, along, 0);
                foreach (var a in ways.HeightsAt(low.X, low.Y))
                    foreach (var b in ways.HeightsAt(high.X, high.Y))
                    {
                        if (Math.Abs(a - b) > SameFloor) continue;
                        low.Z = a;
                        high.Z = b;
                        if (ways.Length(low, high) < step * 2f * 1.5f) return (low, high);
                    }
            }
            return null;
        }

        // Small boxes right behind the wall, for every way through: a canal and the paths beside it each
        // get their own. Null when somebody could still walk through unnoticed.
        static List<TrilogyZonePoint> BoxesFor(TrilogyZonePoint wall, float line, float outward,
            IReadOnlyList<Vector3> npcs, WayFinder ways)
        {
            if (!HasEnds(wall) || wall.MaxVert - wall.MinVert > WidestWall) return null;

            // The first step behind the wall, wherever one can step through it.
            var behind = new List<Vector3>();
            for (var a = wall.MinVert; a <= wall.MaxVert; a += 3f)
            {
                var before = At(wall, line - outward * 3f, a, 0);
                var after = At(wall, line + outward * 3f, a, 0);
                foreach (var h in ways.HeightsAt(before.X, before.Y))
                    foreach (var g in ways.HeightsAt(after.X, after.Y))
                        if (Math.Abs(g - h) < SameFloor &&
                            ways.Length(new Vector3(before.X, before.Y, h), new Vector3(after.X, after.Y, g)) < 12f)
                            behind.Add(new Vector3(after.X, after.Y, g));
            }

            // Where people come through, on land and in the water.
            var land = new List<Vector3>();
            var water = new List<Vector3>();
            for (var d = 0f; d <= Half * 2f; d += 5f)
                for (var a = wall.MinVert; a <= wall.MaxVert; a += 3f)
                {
                    var p = At(wall, line + outward * (Past + d), a, 0);
                    foreach (var h in ways.HeightsAt(p.X, p.Y))
                    {
                        // Not on the roof, or in the passage next door.
                        var step = new Vector3(p.X, p.Y, h);
                        if (behind.Any(b => ways.Length(b, step) < Half * 6f))
                            Add(step);
                    }
                }
            behind.ForEach(Add);
            void Add(Vector3 p) => (ways.InLiquid(p + new Vector3(0, 0, 1f)) ? water : land).Add(p);

            var boxes = new List<TrilogyZonePoint>();
            foreach (var steps in new[] { land, water })
                foreach (var way in Ways(wall, steps))
                {
                    // Everybody has to meet a box soon after the wall.
                    var first = way.Where(p => Math.Abs(Across(wall, p) - line) <= Past + 14f && Math.Abs(Across(wall, p) - line) >= Past).ToList();
                    var free = first;
                    while (free.Count > first.Count * 0.05f)
                    {
                        var box = Box(wall, line + outward * (Past + Half), free, way, npcs, ways);
                        if (box == null || boxes.Count >= MostBoxes) return null;
                        boxes.Add(box);
                        free = free.Where(p => !Fires(box, p, ways)).ToList();
                    }
                }
            // Without those that catch nobody the others don't.
            var all = land.Concat(water).ToList();
            for (var i = boxes.Count - 1; i >= 0; i--)
            {
                var others = boxes.Where((_, o) => o != i).ToList();
                if (all.All(p => !Fires(boxes[i], p, ways) || others.Any(b => Fires(b, p, ways)))) boxes.RemoveAt(i);
            }
            return boxes.Count == 0 || boxes.Count > MostBoxes ? null : boxes;
        }

        // Splits what people walk on where there is a gap along the wall.
        static IEnumerable<List<Vector3>> Ways(TrilogyZonePoint wall, List<Vector3> steps)
        {
            List<Vector3> way = null;
            foreach (var p in steps.OrderBy(p => Along(wall, p)))
            {
                if (way != null && Along(wall, p) - Along(wall, way[way.Count - 1]) > 7f)
                {
                    yield return way;
                    way = null;
                }
                (way = way ?? new List<Vector3>()).Add(p);
            }
            if (way != null) yield return way;
        }

        // The server wants to see the middle of a box from the player's eyes, and doesn't take players more
        // than 10 below it.
        static bool Fires(TrilogyZonePoint box, Vector3 p, WayFinder ways) =>
            Math.Abs(p.X - box.X) <= box.Zrange && Math.Abs(p.Y - box.Y) <= box.Zrange && p.Z + 10f >= box.Z &&
            ways.Sees(p + new Vector3(0, 0, ChestHigh), new Vector3(box.X, box.Y, box.Z + 1.25f));

        // The box that catches most of `free`, and then most of the whole way; null when there is none.
        static TrilogyZonePoint Box(TrilogyZonePoint wall, float across, List<Vector3> free, List<Vector3> way,
            IReadOnlyList<Vector3> npcs, WayFinder ways)
        {
            TrilogyZonePoint best = null;
            var most = 0f;
            var last = free.Max(p => Along(wall, p));
            for (var along = free.Min(p => Along(wall, p)); along <= last; along += 4f)
            {
                // A part of the zone where NPCs live is no place for it.
                bool Inside(Vector3 p) => Math.Abs(Across(wall, p) - across) <= Half && Math.Abs(Along(wall, p) - along) <= Half;
                if (npcs.Any(n => Inside(n) && way.Any(p => Math.Abs(p.Z - n.Z) < 20f))) continue;
                foreach (var floor in free.Select(p => MathF.Round(p.Z)).Distinct())
                    foreach (var lift in new[] { 1f, 4f, 8f })
                    {
                        var center = At(wall, across, along, floor + lift);
                        var box = new TrilogyZonePoint
                        {
                            X = center.X, Y = center.Y, Z = center.Z, Zrange = Half, UseNewZoning = 0,
                            Zone = wall.Zone, TargetZone = wall.TargetZone, Heading = wall.Heading,
                            TargetX = wall.TargetX, TargetY = wall.TargetY, TargetZ = wall.TargetZ,
                            // A wall keeps only the place along it. A box looks at all three.
                            KeepX = wall.UseNewZoning == 2 ? wall.KeepX : 0,
                            KeepY = wall.UseNewZoning == 1 ? wall.KeepY : 0,
                        };
                        var caught = free.Count(p => Fires(box, p, ways));
                        if (caught == 0) continue;
                        var score = caught + way.Count(p => Fires(box, p, ways)) / (way.Count + 1f);
                        if (score <= most) continue;
                        most = score;
                        best = box;
                    }
            }
            return best;
        }
    }
}

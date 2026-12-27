using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VisualEQ.Database.Models;
using VisualEQ.ServerMaps;

namespace VisualEQ.WanderSystem
{
    // Where an NPC goes in its area, worked out square by square from the server's own maps the way
    // NPC::AI_DoMovement does it: it picks a place anywhere in the box, on the ground there; it turns down
    // water, unless it was spawned in it; and without a way to the place it goes there in a straight line,
    // through whatever is in between. Made on a background thread.
    public sealed class WanderMap
    {
        const int Squares = 128;            // along the longer side
        const float SmallestSquare = 3f;    // nothing in the maps is finer
        const float SmallestPart = 8f;      // smaller than a hut

        public enum Place : byte { Fine, NoWay, Water, NoGround }

        // DB coordinates of the first square's corner; the squares go on to where X and Y grow.
        public readonly float X, Y, Size;
        public readonly int Columns, Rows;
        // By row, then column.
        public readonly Place[] Places;
        public readonly float[] Heights;

        // Squares with something out of reach are looked at in Side by Side parts, by row, then column.
        public struct Part { public Place Place; public float Height; }
        public readonly int Side;
        public readonly Dictionary<int, Part[]> Parts = new Dictionary<int, Part[]>();

        public readonly bool Swims;
        // How much of the area each of them is, 0 to 1.
        public float NoWay => Enumerable.Range(0, Places.Length).Sum(i =>
            Parts.TryGetValue(i, out var parts) ? parts.Count(p => p.Place == Place.NoWay) / (float)parts.Length : Places[i] == Place.NoWay ? 1 : 0) / Places.Length;
        public float Water => Share(Place.Water);
        public float NoGround => Share(Place.NoGround);
        // Out of ways between two places it can reach, those that are too long for the server.
        public readonly float TooFar;

        // Where in the square its height is from, when that's not the middle.
        readonly Dictionary<int, Vector2> _spots = new Dictionary<int, Vector2>();

        WanderMap(WanderArea area, Vector3 spawn, WayFinder ways)
        {
            Size = Math.Max(SmallestSquare, area.LongestSide / Squares);
            Side = Math.Clamp((int)Math.Round(Size / SmallestPart), 1, 5);
            X = area.MinX;
            Y = area.MinY;
            Columns = Math.Max(1, (int)Math.Ceiling(area.Width / Size));
            Rows = Math.Max(1, (int)Math.Ceiling(area.Height / Size));
            Places = new Place[Columns * Rows];
            Heights = new float[Columns * Rows];
            Swims = ways.InLiquid(spawn);

            var home = ways.PolyAt(spawn);
            var polys = new long[Places.Length];
            for (var i = 0; i < Places.Length; i++)
            {
                var (x, y) = Middle(i);
                var ground = ways.GroundAt(x, y, spawn.Z);
                Heights[i] = ground ?? spawn.Z;
                if (Swims) Places[i] = ways.InLiquid(new Vector3(x, y, spawn.Z + 15)) ? Place.Fine : Place.Water;
                else if (ground == null) Places[i] = Place.NoGround;
                else if (ways.InLiquid(new Vector3(x, y, ground.Value))) Places[i] = Place.Water;
                else polys[i] = ways.PolyAt(new Vector3(x, y, ground.Value));
            }
            if (Swims) return;

            var reached = home == 0 ? new HashSet<long>() : ways.ConnectedTo(home);
            // Spawned where nothing can walk, or on a ledge with no way down, it still gets into the area,
            // and from then on it finds its way there.
            if (polys.Count(p => p != 0 && reached.Contains(p)) * 50 < polys.Count(p => p != 0))
            {
                home = polys.Where(p => p != 0).GroupBy(p => p).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
                if (home != 0) reached = ways.ConnectedTo(home);
            }
            var fine = new List<int>();
            for (var i = 0; i < Places.Length; i++)
            {
                if (Places[i] != Place.Fine) continue;
                if (reached.Contains(polys[i]) || MostlyReached(i, spawn.Z, ways, reached)) fine.Add(i);
                else Places[i] = Place.NoWay;
            }
            LookAround(spawn.Z, ways, reached);
            TooFar = area.GoesAnywhere ? FarWays(fine, ways) : 0;
        }

        // The middle of a square can be the roof of a hut with open ground all around it, so before a square
        // counts as out of reach, look at the parts of it. It does when half of them are; otherwise its height
        // is that of the ground, not the roof's.
        bool MostlyReached(int square, float z, WayFinder ways, HashSet<long> reached)
        {
            if (Side < 2) return false;
            var (middleX, middleY) = Middle(square);
            var parts = new Part[Side * Side];
            int all = 0, good = 0;
            var (height, nearest, spot) = (Heights[square], float.MaxValue, new Vector2(middleX, middleY));
            for (var i = 0; i < parts.Length; i++)
            {
                var (offX, offY) = (((i % Side + 0.5f) / Side - 0.5f) * Size, ((i / Side + 0.5f) / Side - 0.5f) * Size);
                var at = new Vector2(middleX + offX, middleY + offY);
                var ground = ways.GroundAt(at.X, at.Y, z);
                parts[i] = new Part { Place = Place.NoGround, Height = ground ?? Heights[square] };
                if (ground == null) continue;
                var place = new Vector3(at, ground.Value);
                parts[i].Place = ways.InLiquid(place) ? Place.Water : reached.Contains(ways.PolyAt(place)) ? Place.Fine : Place.NoWay;
                if (parts[i].Place == Place.Water) continue;
                all++;
                if (parts[i].Place != Place.Fine) continue;
                good++;
                var distance = offX * offX + offY * offY;
                if (distance >= nearest) continue;
                (height, nearest, spot) = (ground.Value, distance, at);
            }
            Parts[square] = parts;
            if (good * 2 <= all) return false;
            Heights[square] = height;
            _spots[square] = spot;
            return true;
        }

        // What is out of reach often goes on into squares whose middle is fine, such as the rest of a roof.
        void LookAround(float z, WayFinder ways, HashSet<long> reached)
        {
            var open = new Queue<int>(Parts.Keys);
            var seen = new HashSet<int>(Parts.Keys);
            while (open.Count > 0)
            {
                var square = open.Dequeue();
                var (column, row) = (square % Columns, square / Columns);
                foreach (var (x, y) in new[] { (column - 1, row), (column + 1, row), (column, row - 1), (column, row + 1) })
                {
                    var next = y * Columns + x;
                    if (x < 0 || y < 0 || x >= Columns || y >= Rows || Places[next] != Place.Fine || !seen.Add(next)) continue;
                    MostlyReached(next, z, ways, reached);
                    if (Parts[next].Any(p => p.Place == Place.NoWay)) open.Enqueue(next);
                    else Parts.Remove(next);
                }
            }
        }

        // The server gives up on a way after so many polygons, so in a big area some are too far. Tries a few.
        float FarWays(List<int> fine, WayFinder ways)
        {
            const int Tries = 60;
            if (fine.Count < Tries) return 0;
            var random = new Random(1);
            Vector3 Any()
            {
                var i = fine[random.Next(fine.Count)];
                var (x, y) = _spots.TryGetValue(i, out var spot) ? (spot.X, spot.Y) : Middle(i);
                return new Vector3(x, y, Heights[i]);
            }
            return Enumerable.Range(0, Tries).Count(_ => ways.Check(Any(), Any()) != ServerMaps.NoWay.Fine) / (float)Tries;
        }

        (float X, float Y) Middle(int i) => (X + (i % Columns + 0.5f) * Size, Y + (i / Columns + 0.5f) * Size);

        float Share(Place place) => Places.Count(p => p == place) / (float)Places.Length;

        // `spawn` is in DB coordinates. Null for an area without a size.
        public static WanderMap Of(WanderArea area, Vector3 spawn, WayFinder ways) =>
            area.HasSize ? new WanderMap(area, spawn, ways) : null;
    }
}

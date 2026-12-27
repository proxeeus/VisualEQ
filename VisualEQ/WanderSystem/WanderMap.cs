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

        public enum Place : byte { Fine, NoWay, Water, NoGround }

        // DB coordinates of the first square's corner; the squares go on to where X and Y grow.
        public readonly float X, Y, Size;
        public readonly int Columns, Rows;
        // By row, then column.
        public readonly Place[] Places;
        public readonly float[] Heights;

        public readonly bool Swims;
        // How much of the area each of them is, 0 to 1.
        public float NoWay => Share(Place.NoWay);
        public float Water => Share(Place.Water);
        public float NoGround => Share(Place.NoGround);
        // Out of ways between two places it can reach, those that are too long for the server.
        public readonly float TooFar;

        WanderMap(WanderArea area, Vector3 spawn, WayFinder ways)
        {
            Size = Math.Max(SmallestSquare, area.LongestSide / Squares);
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
                if (reached.Contains(polys[i])) fine.Add(i);
                else Places[i] = Place.NoWay;
            }
            TooFar = area.GoesAnywhere ? FarWays(fine, ways) : 0;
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
                var (x, y) = Middle(i);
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

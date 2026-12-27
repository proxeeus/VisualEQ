using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;

namespace VisualEQ.ServerMaps
{
    // The server's navigation mesh of a zone (maps/nav/<zone>.nav): where NPCs can walk. Finds the same
    // way as the server does, so keep it in step with PathfinderNavmesh::FindPath and
    // MobMovementManager::UpdatePathGround in the server's zone folder.
    //
    // Takes and returns DB coordinates. Not thread-safe: one query object, as in Detour.
    public sealed class NavMesh
    {
        const int VertsPerPoly = 6;
        const int MaxPolys = 256;
        const int MaxCorners = 2048;
        const int MaxNodes = 4092;                                  // the rule Pathing:MaxNavmeshNodes
        const int Walkable = 65535 ^ 2048 ^ 8;                      // all but disabled and zone lines
        static readonly float[] AreaCosts = { 1f, 3f, 5f, 1f, 1f, 2f, 2f, 4f, 1f, 0.1f, 0.1f };
        static readonly RcVec3f SearchBox = new RcVec3f(10f, 200f, 10f);

        readonly DtNavMesh _mesh;
        readonly DtNavMeshQuery _query;
        readonly LimitedFilter _search;
        readonly DtQueryDefaultFilter _filter = new DtQueryDefaultFilter(Walkable, 0, AreaCosts);
        readonly long[] _polys = new long[MaxPolys];
        readonly DtStraightPath[] _corners = new DtStraightPath[MaxCorners];

        public NavMesh(string file) : this(Read(file)) { }

        NavMesh(DtNavMesh mesh)
        {
            _mesh = mesh;
            _query = new DtNavMeshQuery(_mesh);
            _search = new LimitedFilter(_filter, _query);
        }

        // The same mesh for another thread.
        public NavMesh Another() => new NavMesh(_mesh);

        static DtNavMesh Read(string file)
        {
            var mesh = new DtNavMesh();
            byte[] raw;
            using (var f = new BinaryReader(File.OpenRead(file)))
            {
                if (new string(f.ReadChars(9)) != "EQNAVMESH") throw new InvalidDataException($"{file} is not a navigation mesh");
                var version = f.ReadUInt32();
                if (version != 2) throw new InvalidDataException($"{file}: version {version} is not supported");
                var packed = f.ReadInt32();
                f.ReadInt32();                                      // unpacked size
                using (var zip = new ZLibStream(new MemoryStream(f.ReadBytes(packed)), CompressionMode.Decompress))
                using (var all = new MemoryStream())
                {
                    zip.CopyTo(all);
                    raw = all.ToArray();
                }
            }

            var r = new BinaryReader(new MemoryStream(raw));
            var tiles = r.ReadInt32();
            var p = new DtNavMeshParams
            {
                orig = new RcVec3f(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                tileWidth = r.ReadSingle(), tileHeight = r.ReadSingle(),
                maxTiles = r.ReadInt32(), maxPolys = r.ReadInt32(),
            };
            if (mesh.Init(p, VertsPerPoly).Failed()) throw new InvalidDataException($"{file}: bad header");
            for (var i = 0; i < tiles; i++)
            {
                r.ReadUInt32();                                     // tile reference
                var data = r.ReadBytes(r.ReadInt32());
                var tile = new DtMeshDataReader().Read32Bit(new BinaryReader(new MemoryStream(data)), VertsPerPoly);
                mesh.AddTile(tile, 0, 0, out _);
            }
            return mesh;
        }

        // Whether there is walkable ground close enough to a place for the server to start from there.
        public bool IsNear(Vector3 p) => PolyAt(p) != 0;

        // The polygon the server takes for a place, or 0 when nothing walkable is close enough.
        public long PolyAt(Vector3 p)
        {
            _query.FindNearestPoly(ToMesh(p), SearchBox, _filter, out var poly, out _, out _);
            return poly;
        }

        // Every polygon that can be walked to from this one, itself included, however far it is.
        public HashSet<long> ConnectedTo(long from)
        {
            var found = new HashSet<long> { from };
            var open = new Stack<long>();
            open.Push(from);
            while (open.Count > 0)
            {
                if (_mesh.GetTileAndPolyByRef(open.Pop(), out var tile, out var poly).Failed()) continue;
                for (var i = poly.firstLink; i != DtDetour.DT_NULL_LINK; i = tile.links[i].next)
                {
                    var next = tile.links[i].refs;
                    if (next == 0 || found.Contains(next) || _mesh.GetTileAndPolyByRef(next, out var nextTile, out var nextPoly).Failed() ||
                        !_filter.PassFilter(next, nextTile, nextPoly)) continue;
                    found.Add(next);
                    open.Push(next);
                }
            }
            return found;
        }

        // The height of every walkable floor at a place, on all storeys.
        public List<float> HeightsAt(float x, float y)
        {
            var heights = new List<float>();
            var found = new long[MaxPolys];
            var place = new RcVec3f(x, 0f, y);
            _query.QueryPolygons(place, new RcVec3f(0.5f, 20000f, 0.5f), _filter, found, out var count, MaxPolys);
            for (var i = 0; i < count; i++)
                if (_mesh.GetTileAndPolyByRef(found[i], out var tile, out var poly).Succeeded() &&
                    poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION &&
                    _mesh.GetPolyHeight(tile, poly, place, out var h) && !heights.Exists(o => Math.Abs(o - h) < 2f))
                    heights.Add(h);
            return heights;
        }

        // The corners from `from` to `to`, polygon edges included, or null when either end is too far
        // from the mesh. `complete` is false when the way ends before `to`. Heights are those of the mesh.
        public List<Vector3> FindPath(Vector3 from, Vector3 to, out bool complete)
        {
            complete = false;
            var start = ToMesh(from);
            var end = ToMesh(to);
            _query.FindNearestPoly(start, SearchBox, _filter, out var startPoly, out _, out _);
            _query.FindNearestPoly(end, SearchBox, _filter, out var endPoly, out _, out _);
            if (startPoly == 0 || endPoly == 0) return null;

            _query.FindPath(startPoly, endPoly, start, end, _search, _polys, out var polys, MaxPolys);
            if (polys == 0) return null;
            complete = _polys[polys - 1] == endPoly;
            if (!complete) _query.ClosestPointOnPoly(_polys[polys - 1], end, out end, out _);

            var status = _query.FindStraightPath(start, end, _polys, polys, _corners, out var corners, MaxCorners,
                DtStraightPathOptions.DT_STRAIGHTPATH_AREA_CROSSINGS | DtStraightPathOptions.DT_STRAIGHTPATH_ALL_CROSSINGS);
            if (status.Failed() || corners == 0) return null;

            var path = new List<Vector3>(corners);
            for (var i = 0; i < corners; i++)
            {
                var c = _corners[i].pos;
                if ((_corners[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) == 0 && HeightAt(c, polys, out var h))
                    c.Y = h;
                path.Add(new Vector3(c.X, c.Z, c.Y));
            }
            return path;
        }

        bool HeightAt(RcVec3f p, int polys, out float height)
        {
            for (var i = 0; i < polys; i++)
                if (_mesh.GetTileAndPolyByRef(_polys[i], out var tile, out var poly).Succeeded() &&
                    poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION &&
                    _mesh.GetPolyHeight(tile, poly, p, out height))
                    return true;
            height = 0;
            return false;
        }

        // Detour has height second.
        static RcVec3f ToMesh(Vector3 p) => new RcVec3f(p.X, p.Z, p.Y);

        // The server gives up on far or unreachable places after so many polygons, and its NPCs get lost
        // there. This library has no such limit, so the filter turns down new polygons beyond it.
        sealed class LimitedFilter : IDtQueryFilter
        {
            readonly DtQueryDefaultFilter _inner;
            readonly DtNavMeshQuery _query;

            public LimitedFilter(DtQueryDefaultFilter inner, DtNavMeshQuery query)
            {
                _inner = inner;
                _query = query;
            }

            public bool PassFilter(long poly, DtMeshTile tile, DtPoly data) =>
                _inner.PassFilter(poly, tile, data) &&
                (_query.GetNodePool().GetNodeCount() < MaxNodes || _query.GetNodePool().FindNode(poly) != null);

            public float GetCost(RcVec3f a, RcVec3f b, long beforePoly, DtMeshTile beforeTile, DtPoly before,
                long poly, DtMeshTile tile, DtPoly data, long nextPoly, DtMeshTile nextTile, DtPoly next) =>
                _inner.GetCost(a, b, beforePoly, beforeTile, before, poly, tile, data, nextPoly, nextTile, next);
        }
    }
}

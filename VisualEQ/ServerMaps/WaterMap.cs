using System.IO;
using System.Numerics;

namespace VisualEQ.ServerMaps
{
    // The server's map of a zone's water and lava (maps/water/<zone>.wtr), as WaterMapV1 reads it.
    public sealed class WaterMap
    {
        const int Water = 1, Lava = 2;

        struct Node
        {
            public Vector3 Normal;
            public float Distance;
            public int Special, Left, Right;
        }

        readonly Node[] _nodes;

        public WaterMap(string file)
        {
            using (var r = new BinaryReader(File.OpenRead(file)))
            {
                if (new string(r.ReadChars(10)) != "EQEMUWATER") throw new InvalidDataException($"{file} is not a water map");
                var version = r.ReadUInt32();
                // Version 2 only comes with zones of later expansions.
                if (version != 1) throw new InvalidDataException($"{file}: version {version} is not supported");
                _nodes = new Node[r.ReadInt32()];
                for (var i = 0; i < _nodes.Length; i++)
                {
                    r.ReadInt32();                                  // its own number
                    _nodes[i].Normal = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    _nodes[i].Distance = r.ReadSingle();
                    r.ReadInt32();                                  // region
                    _nodes[i].Special = r.ReadInt32();
                    _nodes[i].Left = r.ReadInt32();
                    _nodes[i].Right = r.ReadInt32();
                }
            }
        }

        // Takes DB coordinates; the tree has X and Y swapped and counts its nodes from 1.
        public bool InLiquid(Vector3 p)
        {
            p = new Vector3(p.Y, p.X, p.Z);
            var number = 1;
            while (number > 0 && number <= _nodes.Length)
            {
                var n = _nodes[number - 1];
                if (n.Left == 0 && n.Right == 0) return n.Special == Water || n.Special == Lava;
                var side = Vector3.Dot(p, n.Normal) + n.Distance;
                if (side == 0) return false;
                number = side > 0 ? n.Left : n.Right;
            }
            return false;
        }
    }
}

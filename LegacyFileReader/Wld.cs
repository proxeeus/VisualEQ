using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using VisualEQ.Common;
using static System.Console;

namespace VisualEQ.LegacyFileReader
{
    public class Reference<T> where T : class
    {
        readonly Wld Wld;
        public readonly int Ref;

        public Reference(Wld wld, int @ref)
        {
            Wld = wld;
            Ref = wld.PreResolveRef(@ref);
        }

        public string Name => Wld.GetReferenceName(Ref);
        public T Value
        {
            get
            {
                var v = Wld.GetReference(Ref);
                if (v is T tv)
                    return tv;
                WriteLine($"Reference not found? {Ref} '{v}' {typeof(T)}");
                return null;
            }
        }

        public override string ToString()
        {
            switch (Value)
            {
                case null:
                    return $"Ref<{typeof(T).Name}>(unknown)";
                case string s:
                    return $"Ref(\"{s}\")";
                case var val:
                    return $"Ref({(string.IsNullOrEmpty(Name) ? "" : $"{Name}: ")}{val})";
            }
        }
    }

    public class Fragment03
    {
        public string[] Filenames;

        public override string ToString() => $"Fragment03(Filenames=[{string.Join(", ", Filenames.Select(x => $"'{x}'"))}]";
    }

    public class Fragment04
    {
        public uint FrameTime;
        public Reference<Fragment03>[] References;

        public override string ToString() => $"Fragment04(FrameTime={FrameTime}, References={References.Stringify()})";
    }

    public class Fragment05
    {
        public Reference<Fragment04> Reference;

        public override string ToString() => $"Fragment05(Reference={Reference})";
    }

    public class Fragment10
    {
        public (string Name, uint Flags, Reference<Fragment13> PieceTrack, Reference<Fragment2D> Mesh, int[] Children)[] Tracks;
        public Reference<Fragment2D>[] Meshes;

        public override string ToString() => $"Fragment10(Tracks={Tracks.Stringify()}, Meshes={Meshes.Stringify()})";
    }

    public class Fragment11
    {
        public Reference<Fragment10> Reference;

        public override string ToString() => $"Fragment11(Reference={Reference})";
    }

    public class Fragment12
    {
        public uint Flags;
        // Per-frame bone transform. Scale is the classic S3D "shiftDenom" reinterpreted per
        // LANTERN (LanternExtractor/EQ/Wld/Fragments/TrackDefFragment.cs isS3dTrack2 branch):
        // shiftDenom / 256 is the bone's local scale, NOT the divisor for shiftXYZ. Fish and
        // sea-horse root bones ship with a small shiftDenom so their whole skeleton shrinks
        // uniformly — this is how the classic client sizes those meshes.
        public (Quaternion Rotation, Vector3 Shift, float Scale)[] Frames;

        public override string ToString() => $"Fragment12(Flags=0x{Flags:X}, Frames={Frames.Length})";
    }

    public class Fragment13
    {
        public Reference<Fragment12> Reference;
        public uint? MaybeSpeed; // TODO Determine

        public override string ToString() => $"Fragment13(Reference={Reference}, MaybeSpeed={MaybeSpeed?.ToString() ?? "null"})";
    }

    public class Fragment14
    {
        public Reference<string> Magic;
        public Reference<object>[] References;

        public override string ToString() => $"Fragment14(Magic={Magic}, References={References.Stringify()})";
    }

    public class Fragment15
    {
        public Reference<string> Reference;
        public Vector3 Position, Rotation, Scale;

        public override string ToString() => $"Fragment15(Reference={Reference}, Position={Position}, Rotation={Rotation}, Scale={Scale})";
    }

    public class Fragment1B
    {
        public uint? Attenuation;
        public Vector3 Color;

        public override string ToString() => $"Fragment1B(Attenuation={Attenuation}, Color={Color})";
    }

    public class Fragment1C
    {
        public Reference<Fragment1B> Reference;

        public override string ToString() => $"Fragment1C(Reference={Reference})";
    }

    public class Fragment22
    {
        public override string ToString() => $"{GetType().Name} UNIMPLEMENTED";
    }

    public class Fragment28
    {
        public Reference<Fragment1C> Reference;
        public uint Flags;
        public Vector3 Pos;
        public float Radius;

        public override string ToString() => $"Fragment28(Reference={Reference}, Flags=0x{Flags:X}, Pos={Pos}, Radius={Radius})";
    }

    public class Fragment29
    {
        public override string ToString() => $"{GetType().Name} UNIMPLEMENTED";
    }

    public class Fragment2A
    {
        public override string ToString() => $"{GetType().Name} UNIMPLEMENTED";
    }

    public class Fragment2D
    {
        public Reference<Fragment36> Reference;

        public override string ToString() => $"Fragment2D(Reference={Reference})";
    }

    public class Fragment2F
    {
        public override string ToString() => $"{GetType().Name} UNIMPLEMENTED";
    }

    public class Fragment30
    {
        public Reference<Fragment05> Reference;
        public uint Flags;

        public override string ToString() => $"Fragment30(Reference={Reference}, Flags=0x{Flags:X8})";
    }

    public class Fragment31
    {
        public Reference<Fragment30>[] References;

        public override string ToString() => $"Fragment31(References={References.Stringify()})";
    }

    public class Fragment36
    {
        public Reference<Fragment31> TextureListReference;
        // Raw center offset from the WLD header. Already folded into `Vertices` by the
        // parser (see Read36). Exposed separately because skeletal-static actors need to
        // undo the fold before applying a bone matrix — the classic-client formula is
        // `bone_matrix * raw_vertex + center`, and `bone * (raw + center)` double-shifts.
        public Vector3 Center;
        public Vector3[] Vertices, Normals;
        public Vector2[] TexCoords;
        public (bool Collidable, uint A, uint B, uint C)[] Polygons;
        public (uint Count, uint Index)[] PolyTexs;
        public (uint Count, uint Index)[] VertBones;

        public override string ToString() => $"Fragment36(Vertices={Vertices.Length}, Polygons={Polygons.Length}, Textures={PolyTexs.Length}, Bones={VertBones.Length})";
    }

    public class Fragment37
    {
        public override string ToString() => $"{GetType().Name} UNIMPLEMENTED";
    }

    public class FragmentIgnored
    {
        public uint Type;

        public override string ToString() => $"Fragment{Type:X02} ignored";
    }

    public class Wld
    {
        static readonly byte[] StringHashKey = { 0x95, 0x3A, 0xC5, 0x2A, 0x95, 0x7A, 0x95, 0x6A };

        public readonly S3D S3D;
        public readonly string Filename;

        readonly Stream Fp;
        readonly BinaryReader Br;
        readonly bool NewFormat;

        readonly string StringHash;

        // Where each fragment is and what it is called. The contents are parsed the first time
        // somebody asks for them: opening a file for a single model, or only for its list of
        // models, must not cost as much as reading all of it.
        readonly (uint Type, string Name, long Start, uint Size)[] Index;
        readonly object[] Parsed;
        readonly Dictionary<string, List<int>> NameIndex = new Dictionary<string, List<int>>();
        readonly object ParseLock = new object();
        int Parsing; // the fragment being parsed; its references by name only look backwards

        static readonly Dictionary<Type, uint> TypeCodes = new Dictionary<Type, uint>
        {
            [typeof(Fragment03)] = 0x03, [typeof(Fragment04)] = 0x04, [typeof(Fragment05)] = 0x05,
            [typeof(Fragment10)] = 0x10, [typeof(Fragment11)] = 0x11, [typeof(Fragment12)] = 0x12,
            [typeof(Fragment13)] = 0x13, [typeof(Fragment14)] = 0x14, [typeof(Fragment15)] = 0x15,
            [typeof(Fragment1B)] = 0x1B, [typeof(Fragment1C)] = 0x1C, [typeof(Fragment22)] = 0x22,
            [typeof(Fragment28)] = 0x28, [typeof(Fragment29)] = 0x29, [typeof(Fragment2A)] = 0x2A,
            [typeof(Fragment2D)] = 0x2D, [typeof(Fragment2F)] = 0x2F, [typeof(Fragment30)] = 0x30,
            [typeof(Fragment31)] = 0x31, [typeof(Fragment36)] = 0x36, [typeof(Fragment37)] = 0x37,
        };

        public Wld(S3D s3d, string fn)
        {
            S3D = s3d;
            Filename = fn;
            Fp = s3d.Open(fn);
            Br = new BinaryReader(Fp);

            var magic = Br.ReadUInt32();
            Debug.Assert(magic == 0x54503D02);
            NewFormat = Br.ReadUInt32() != 0x00015500;

            var fragCount = Br.ReadUInt32();
            Fp.Position += 8;
            var stringHashSize = Br.ReadUInt32();
            Fp.Position += 4;

            StringHash = ReadDecodeString((int)stringHashSize);

            while (Fp.Position % 4 != 0)
                Fp.Position++;

            Index = new (uint, string, long, uint)[fragCount];
            Parsed = new object[fragCount];

            for (var i = 0; i < fragCount; ++i)
            {
                var size = Br.ReadUInt32();
                var type = Br.ReadUInt32();
                var spos = Fp.Position;
                var nr = Br.ReadInt32();
                if (IsKnown(type))
                {
                    var name = nr <= 0 && type != 0x35 ? GetString(-nr) : "";
                    Index[i] = (type, name, Fp.Position, size);
                    if (!NameIndex.TryGetValue(name, out var same))
                        NameIndex[name] = same = new List<int>();
                    same.Add(i);
                }
                else
                {
                    WriteLine($"Unhandled fragment type 0x{type:X02}");
                    Index[i] = (type, null, Fp.Position, size);
                }
                Fp.Position = spos + size;
            }
        }

        static bool IsKnown(uint type) => TypeCodes.ContainsValue(type) || IsIgnored(type);

        static bool IsIgnored(uint type)
        {
            switch (type)
            {
                case 0x08:
                case 0x09:
                case 0x16:
                case 0x21:
                case 0x26: // TODO: Figure out -- totally unknown
                case 0x32:
                case 0x33:
                case 0x34: // TODO: Figure out -- totally unknown
                case 0x35:
                    return true;
                default:
                    return false;
            }
        }

        object GetFragment(int i)
        {
            lock (ParseLock)
                return Parsed[i] ?? (Parsed[i] = Parse(i));
        }

        object Parse(int i)
        {
            var (type, _, start, size) = Index[i];
            Fp.Position = start;
            Parsing = i;
            var fragment = Parse(type);
            Debug.Assert(Fp.Position <= start - 4 + size); // Make sure we didn't read past the end of a fragment
            return fragment;
        }

        object Parse(uint type)
        {
            switch (type)
            {
                case 0x03: return Read03();
                case 0x04: return Read04();
                case 0x05: return Read05();
                case 0x10: return Read10();
                case 0x11: return Read11();
                case 0x12: return Read12();
                case 0x13: return Read13();
                case 0x14: return Read14();
                case 0x15: return Read15();
                case 0x1B: return Read1B();
                case 0x1C: return Read1C();
                case 0x22: return Read22();
                case 0x28: return Read28();
                case 0x29: return Read29();
                case 0x2A: return Read2A();
                case 0x2D: return Read2D();
                case 0x2F: return Read2F();
                case 0x30: return Read30();
                case 0x31: return Read31();
                case 0x36: return Read36();
                case 0x37: return Read37();
                default: return IsIgnored(type) ? new FragmentIgnored { Type = type } : null;
            }
        }

        // Every fragment, parsed. For dumps.
        internal IEnumerable<(string Name, object Fragment)> AllFragments() =>
            Enumerable.Range(0, Index.Length).Select(i => (Index[i].Name, GetFragment(i)));

        // The names alone, without parsing anything.
        public IEnumerable<string> GetNames<T>()
        {
            var type = TypeCodes[typeof(T)];
            return Index.Where(x => x.Type == type).Select(x => x.Name);
        }

        public IEnumerable<(string Name, T Fragment)> GetFragments<T>() => GetFragments<T>(_ => true);

        // Only parses the fragments whose name is wanted.
        public IEnumerable<(string Name, T Fragment)> GetFragments<T>(Func<string, bool> wanted)
        {
            var type = TypeCodes[typeof(T)];
            for (var i = 0; i < Index.Length; ++i)
                if (Index[i].Type == type && wanted(Index[i].Name))
                    yield return (Index[i].Name, (T)GetFragment(i));
        }

        public bool HasFragment<T>(string name) =>
            NameIndex.TryGetValue(name, out var same) && Index[same[same.Count - 1]].Type == TypeCodes[typeof(T)];

        public T GetFragment<T>(string name) where T : class =>
            HasFragment<T>(name) ? (T)GetFragment(NameIndex[name][NameIndex[name].Count - 1]) : null;

        Fragment03 Read03() =>
            new Fragment03
            {
                Filenames = (Br.ReadInt32() + 1).Times(() => ReadDecodeString(Br.ReadUInt16()).TrimEnd('\0')).ToArray()
            };

        Fragment04 Read04()
        {
            var flags = Br.ReadUInt32();
            var refCount = Br.ReadInt32();
            if ((flags & (1 << 2)) != 0)
                Br.ReadUInt32();
            var frameTime = (flags & (1 << 3)) != 0 ? Br.ReadUInt32() : 0;
            var refs = refCount.Times(ReadRef<Fragment03>).ToArray();
            return new Fragment04
            {
                FrameTime = frameTime,
                References = refs
            };
        }

        Fragment05 Read05()
        {
            var reference = ReadRef<Fragment04>();
            Br.ReadUInt32();
            return new Fragment05 { Reference = reference };
        }

        Fragment10 Read10()
        {
            var flags = Br.ReadUInt32();
            var trackCount = Br.ReadUInt32();
            var polyAniRef = ReadRef<object>(); // TODO: Should point to Fragment18
            if (flags.HasBit(0))
                for (var i = 0; i < 3; ++i)
                    Br.ReadUInt32();
            if (flags.HasBit(1))
                Br.ReadSingle();
            var tracks = trackCount.Times(() =>
            {
                var name = (string)GetReference(Br.ReadInt32());
                var tflags = Br.ReadUInt32();
                var sref = ReadRef<Fragment13>();
                var mref = ReadRef<Fragment2D>();
                var children = Br.ReadUInt32().Times(() => Br.ReadInt32()).ToArray();

                return (name, tflags, sref, mref, children);
            }).ToArray();

            var meshes = flags.HasBit(9)
                ? Br.ReadUInt32().Times(ReadRef<Fragment2D>).ToArray()
                : tracks.Select(x => x.Item4).ToArray();

            return new Fragment10 { Tracks = tracks, Meshes = meshes };
        }

        Fragment11 Read11() => new Fragment11 { Reference = ReadRef<Fragment10>() };

        Fragment12 Read12() =>
            new Fragment12
            {
                Flags = Br.ReadUInt32(),
                Frames = Br.ReadUInt32().Times(() =>
                {
                    var rotW = (float)Br.ReadInt16();
                    var rotX = (float)Br.ReadInt16();
                    var rotY = (float)Br.ReadInt16();
                    var rotZ = (float)Br.ReadInt16();
                    var shiftX = (float)Br.ReadInt16();
                    var shiftY = (float)Br.ReadInt16();
                    var shiftZ = (float)Br.ReadInt16();
                    var shiftDenom = (float)Br.ReadInt16();

                    // Match LANTERN: translation = shift/256, scale = shiftDenom/256.
                    // shiftDenom == 0 → zero-translation, identity scale (1.0). Humanoids
                    // and most creatures ship with shiftDenom == 256 so scale = 1.0 and the
                    // translation math is unchanged; only races with a non-256 denom (fish,
                    // sea horse) had been silently ignored.
                    var translation = shiftDenom == 0f
                        ? Vector3.Zero
                        : new Vector3(shiftX / 256f, shiftY / 256f, shiftZ / 256f);
                    var scale = shiftDenom == 0f ? 1f : shiftDenom / 256f;

                    return (
                        new Quaternion(rotX / 16384, rotY / 16384, rotZ / 16384, rotW / 16384),
                        translation,
                        scale
                    );
                }).ToArray()
            };

        Fragment13 Read13()
        {
            var reference = ReadRef<Fragment12>();
            var flags = Br.ReadUInt32();
            uint? speed = null;
            if ((flags & 1 << 0) != 0)
                speed = Br.ReadUInt32();
            return new Fragment13 { Reference = reference, MaybeSpeed = speed };
        }

        Fragment14 Read14()
        {
            var flags = Br.ReadUInt32();
            var magic = ReadRef<string>();
            var size = Br.ReadUInt32();
            var numRefs = Br.ReadInt32();
            var frag2 = Br.ReadUInt32();
            if ((flags & (1 << 0)) != 0)
                Br.ReadUInt32();
            if ((flags & (1 << 1)) != 0)
                for (var i = 0; i < 7; ++i)
                    Br.ReadUInt32();
            for (var i = 0; i < size; ++i)
            {
                var count = Br.ReadUInt32();
                for (var j = 0; j < count; ++j)
                {
                    Br.ReadUInt32();
                    Br.ReadSingle();
                }
            }

            var refs = numRefs.Times(ReadRef<object>).ToArray();

            // TODO: Read and understand the encoded string that follows.  See wlddoc

            return new Fragment14 { Magic = magic, References = refs };
        }

        Fragment15 Read15()
        {
            var reference = ReadRef<string>();
            Br.ReadUInt32();
            Br.ReadUInt32();
            var pos = Br.ReadVec3();
            var rot = Br.ReadVec3();
            var scale = Br.ReadVec3();

            scale = scale.Z > 0.0001 ? new Vector3(scale.Z) : Vector3.One;
            rot = new Vector3(rot.Z / 256 * MathF.PI, rot.Y / 256 * MathF.PI, rot.X / 256 * MathF.PI);

            return new Fragment15
            {
                Reference = reference,
                Position = pos,
                Rotation = rot,
                Scale = scale
            };
        }

        Fragment1B Read1B()
        {
            var flags = Br.ReadUInt32();
            Br.ReadUInt32();
            uint? attenuation = null;
            Vector3 color;
            if ((flags & (1 << 4)) != 0)
            {
                if ((flags & (1 << 3)) != 0)
                    attenuation = Br.ReadUInt32();
                Br.ReadSingle();
                color = Br.ReadVec3();
            }
            else
                color = new Vector3(Br.ReadSingle());
            return new Fragment1B { Attenuation = attenuation, Color = color };
        }

        Fragment1C Read1C()
        {
            var reference = ReadRef<Fragment1B>();
            Br.ReadUInt32();
            return new Fragment1C { Reference = reference };
        }

        Fragment22 Read22()
        {
            return new Fragment22();
        }

        Fragment28 Read28()
        {
            var reference = ReadRef<Fragment1C>();
            var flags = Br.ReadUInt32();
            return new Fragment28
            {
                Reference = reference,
                Flags = flags,
                Pos = Br.ReadVec3(),
                Radius = Br.ReadSingle()
            };
        }

        Fragment29 Read29()
        {
            return new Fragment29();
        }

        Fragment2A Read2A()
        {
            return new Fragment2A();
        }

        Fragment2D Read2D() => new Fragment2D { Reference = ReadRef<Fragment36>() };

        Fragment2F Read2F()
        {
            return new Fragment2F();
        }

        Fragment30 Read30()
        {
            var existenceFlags = Br.ReadUInt32();
            var texFlags = Br.ReadUInt32();
            Br.ReadUInt32();
            Br.ReadSingle();
            Br.ReadSingle();
            if ((existenceFlags & (1 << 1)) != 0)
            {
                Br.ReadUInt32();
                Br.ReadSingle();
            }

            var reference = ReadRef<Fragment05>();
            return new Fragment30
            {
                Reference = reference,
                Flags = texFlags
            };
        }

        Fragment31 Read31()
        {
            Br.ReadUInt32();
            return new Fragment31
            {
                References = Br.ReadInt32().Times(ReadRef<Fragment30>).ToArray()
            };
        }

        Fragment36 Read36()
        {
            Br.ReadUInt32();
            var texRef = ReadRef<Fragment31>();
            var aniRef = ReadRef<Fragment2F>();
            Br.ReadUInt32();
            Br.ReadInt32();
            var center = Br.ReadVec3();
            Br.ReadUInt32();
            Br.ReadUInt32();
            Br.ReadUInt32();
            var maxDist = Br.ReadSingle();
            var mins = Br.ReadVec3();
            var maxs = Br.ReadVec3();
            var vertCount = Br.ReadUInt16();
            var tcCount = Br.ReadUInt16();
            var normalCount = Br.ReadUInt16();
            var colorCount = Br.ReadUInt16();
            var polyCount = Br.ReadUInt16();
            var vertPieceCount = Br.ReadUInt16();
            var polyTexCount = Br.ReadUInt16();
            var vertTexCount = Br.ReadUInt16();

            Br.ReadUInt16();
            var scale = (float)(1UL << Br.ReadUInt16());
            var vertices = vertCount.Times(() => new Vector3(Br.ReadInt16(), Br.ReadInt16(), Br.ReadInt16()) / scale + center).ToArray();
            var texcoords = tcCount.Times(() => NewFormat ? Br.ReadVec2() : new Vector2(Br.ReadInt16(), Br.ReadInt16()) / 256).Concat((vertCount - tcCount).Times(() => Vector2.Zero)).ToArray();
            var normals = normalCount.Times(() => new Vector3(Br.ReadSByte(), Br.ReadSByte(), Br.ReadSByte()) / 127).Concat((vertCount - normalCount).Times(() => Vector3.One)).ToArray();
            var colors = colorCount.Times(() => Br.ReadUInt32()).ToArray();
            var polygons = polyCount.Times(() => (Br.ReadUInt16() == 0, (uint)Br.ReadUInt16(), (uint)Br.ReadUInt16(), (uint)Br.ReadUInt16())).ToArray();
            var vertPieces = vertPieceCount.Times(() => ((uint)Br.ReadUInt16(), (uint)Br.ReadUInt16())).ToArray();
            var polyTex = polyTexCount.Times(() => ((uint)Br.ReadUInt16(), (uint)Br.ReadUInt16())).ToArray();

            return new Fragment36
            {
                TextureListReference = texRef,
                Center = center,
                Vertices = vertices,
                Normals = normals,
                TexCoords = texcoords,
                Polygons = polygons,
                PolyTexs = polyTex,
                VertBones = vertPieces
            };
        }

        Fragment37 Read37()
        {
            return new Fragment37();
        }

        Reference<T> ReadRef<T>() where T : class => Br.ReadRef<T>(this);

        // A reference by name means the last fragment of that name before the one that holds it.
        public int PreResolveRef(int reference)
        {
            if (reference > 0) return reference;
            if (!NameIndex.TryGetValue(GetString(-reference), out var same)) return reference;
            var pos = same.BinarySearch(Parsing);
            if (pos < 0) pos = ~pos;
            return pos > 0 ? same[pos - 1] + 1 : reference;
        }

        public string GetReferenceName(int reference) => reference > 0 ? Index[reference - 1].Name : GetString(-reference);
        public object GetReference(int reference) => reference > 0 ? GetFragment(reference - 1) : GetString(-reference);

        string ReadDecodeString(int size)
        {
            var data = Br.ReadBytes(size);
            for (var i = 0; i < data.Length; ++i)
                data[i] ^= StringHashKey[i % 8];
            return Encoding.ASCII.GetString(data);
        }

        string GetString(int pos)
        {
            var end = StringHash.IndexOf('\0', pos);
            return end < 0 ? StringHash.Substring(pos) : StringHash.Substring(pos, end - pos);
        }
    }
}

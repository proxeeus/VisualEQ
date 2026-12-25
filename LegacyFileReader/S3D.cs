using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace VisualEQ.LegacyFileReader
{
    public class S3D : IEnumerable<string>, IDisposable
    {
        public readonly string Filename;
        readonly Stream Fp;
        readonly BinaryReader Br;

        readonly Dictionary<string, (uint Offset, uint Size)> Files = new Dictionary<string, (uint Offset, uint Size)>();

        public S3D(string fn, Stream fp)
        {
            Filename = fn;
            Fp = fp;
            Br = new BinaryReader(fp);

            var offset = Br.ReadUInt32();
            var magic = Br.ReadUInt32();
            // Was Debug.Assert(magic == 0x20534650). Debug.Assert tears the process down
            // (no CLR exception hook, both console + game windows close instantly, no
            // entry in crash.log) — awful UX and impossible to recover from. Throw a real
            // exception so the caller's try/catch can report the failure gracefully.
            if (magic != 0x20534650)
                throw new InvalidDataException(
                    $"S3D/PFS header magic mismatch in '{fn}': got 0x{magic:X8}, expected 0x20534650 ('PFS ').");

            fp.Position = offset;
            var chunks = Enumerable.Range(0, Br.ReadInt32()).Select(
                _ => (Crc: Br.ReadUInt32(), Offset: Br.ReadUInt32(), Size: Br.ReadUInt32())
            ).ToList();

            var dchunk = chunks.First(x => x.Crc == 0x61580AC9);

            // Same rule as the Trilogy client (eqgfx_dx7.dll, FUN_10051f60): files are found by the
            // CRC of their name, never by position, and the first entry wins if a CRC is repeated.
            var byCrc = new Dictionary<uint, (uint Offset, uint Size)>();
            foreach (var chunk in chunks)
                if (!byCrc.ContainsKey(chunk.Crc))
                    byCrc[chunk.Crc] = (chunk.Offset, chunk.Size);

            var dir = DecompressChunk(dchunk.Offset, dchunk.Size);
            using (var dms = new MemoryStream(dir))
            {
                using (var dbr = new BinaryReader(dms))
                {
                    var fileCount = dbr.ReadUInt32();
                    for (var i = 0; i < fileCount; ++i)
                    {
                        var str = Encoding.ASCII.GetString(dbr.ReadBytes(dbr.ReadInt32())).TrimEnd('\0').ToLower();
                        // The client never reads this list of names, so it can hold one with no
                        // data: greatdivide_chr still lists growthplane_chr.wld and velketor_chr
                        // still lists kael_chr.wld. The client can't open those, so skip them.
                        if (byCrc.TryGetValue(NameCrc(str), out var chunk))
                            Files[str] = chunk;
                    }
                }
            }
        }

        // The client's file name hash (eqgfx_dx7.dll, FUN_10054b80): CRC-32, polynomial 0x04C11DB7,
        // most significant bit first, starting at 0, over the lowercase name and its null.
        static uint NameCrc(string name)
        {
            uint crc = 0;
            foreach (var b in Encoding.ASCII.GetBytes(name + '\0'))
            {
                crc ^= (uint) b << 24;
                for (var i = 0; i < 8; ++i)
                    crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
            return crc;
        }

        // A chunk is a run of zlib blocks, each with its compressed and inflated length in front.
        // The client (eqgfx_dx7.dll, FUN_10051e80) inflates each block in full and rejects damaged
        // ones. We also require the exact declared length, so no part of a file is left at zero.
        byte[] DecompressChunk(uint offset, uint tsize)
        {
            Fp.Position = offset;
            var arr = new byte[tsize];
            var off = 0;
            while (off < tsize)
            {
                var bpos = Fp.Position;
                InvalidDataException Bad(string why, Exception inner = null) => new InvalidDataException(
                    $"Damaged data in '{Filename}': the block at offset {bpos} {why}.", inner);

                if (Fp.Length - bpos < 8)
                    throw Bad("is cut off by the end of the archive");
                var dlen = Br.ReadUInt32();
                var ilen = Br.ReadUInt32();
                if (dlen > Fp.Length - Fp.Position)
                    throw Bad("is cut off by the end of the archive");
                if (ilen == 0 || ilen > tsize - off)
                    throw Bad($"declares {ilen} bytes where the file has {tsize - off} left");

                var got = 0;
                bool tooLong;
                try
                {
                    using (var zs = new ZLibStream(new MemoryStream(Br.ReadBytes((int) dlen)), CompressionMode.Decompress))
                    {
                        // One Read can return less than asked for, so read until the block is full.
                        int n;
                        while (got < ilen && (n = zs.Read(arr, off + got, (int) ilen - got)) > 0)
                            got += n;
                        // Reading past the end also makes zlib verify the block's checksum.
                        tooLong = got == ilen && zs.ReadByte() != -1;
                    }
                }
                catch (InvalidDataException e)
                {
                    throw Bad("can't be inflated", e);
                }
                if (got != ilen || tooLong)
                    throw Bad($"doesn't inflate to the {ilen} bytes it declares");
                off += got;
            }
            return arr;
        }

        byte[] DecompressChunk((uint, uint) file) => DecompressChunk(file.Item1, file.Item2);

        public byte[] this[string fn] => DecompressChunk(Files[fn.ToLower()]);
        public Stream Open(string fn) => new MemoryStream(this[fn.ToLower()], writable: false);

        public IEnumerator<string> GetEnumerator() => Files.Keys.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public bool Contains(string fn) => Files.ContainsKey(fn.ToLower());

        public IEnumerable<(string, byte[])> GetAllFiles() => Files.Keys.Select(fn => (fn, this[fn]));

        // Closes the underlying file handle. The Converter previously leaked one file per
        // S3D per decode — for a Velious zone (3-5 S3Ds) that's a modest handle leak, but
        // it accumulates across a session and adds to the memory pressure that has been
        // implicated in second-decode crashes on Parallels-VM installs.
        public void Dispose()
        {
            Br?.Dispose();
        }
    }
}

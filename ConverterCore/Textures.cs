using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using ImageLib;
using VisualEQ.LegacyFileReader;

namespace VisualEQ.ConverterCore
{
    // Where a zone or a character puts the textures its materials use.
    public interface ITextureStore
    {
        // Returns the name the material keeps. It starts with the texture's own name, then a
        // dash: the armor and face variants are looked up by that first part.
        string Add(S3D archive, string filename);
    }

    static class TextureDecoder
    {
        // Some material lists carry more than the file name after the extension.
        public static string Clean(string filename) => filename.Substring(0, filename.IndexOf('.') + 4);

        public static string Stem(string filename) => filename.Split('.', 2)[0];

        // Bright yellow, for a texture that is missing or damaged.
        public static Image Placeholder() => new Image(ColorMode.Rgb, (1, 1), new byte[] { 0xff, 0xff, 0 });

        public static Image Decode(string filename, byte[] data)
        {
            try
            {
                return data[0] == 'B' && data[1] == 'M'
                    ? Bmp.Load(filename, data).FlipY()
                    : Dds.Load(filename, data).Images[0];
            }
            catch (Exception)
            {
                return Placeholder();
            }
        }
    }

    // Leaves the textures in the client's archives and reads each one when it is used.
    public class ClientTextures : ITextureStore
    {
        readonly ConcurrentDictionary<string, (S3D Archive, string Filename)> Sources =
            new ConcurrentDictionary<string, (S3D, string)>(StringComparer.OrdinalIgnoreCase);

        public string Add(S3D archive, string filename)
        {
            filename = TextureDecoder.Clean(filename);
            // The archive is part of the name, so the same name always means the same picture,
            // whichever zone or character uses it.
            var name = $"{TextureDecoder.Stem(filename)}-{archive.Filename}-{filename.Substring(filename.IndexOf('.') + 1)}";
            Sources[name] = (archive, filename);
            return name;
        }

        public Image Load(string name)
        {
            var (archive, filename) = Sources[name];
            if (archive.Contains(filename))
                return TextureDecoder.Decode(filename, archive[filename]);

            // fearplane's `maywall.bmp` is one: the materials name it, no archive has it.
            Console.WriteLine($"[Textures] '{filename}' missing from {archive.Filename}, using a placeholder");
            return TextureDecoder.Placeholder();
        }
    }

    // Writes the textures into a zip as PNG files, for ConverterApp.
    class ZipTextures : ITextureStore
    {
        readonly ZipArchive Zip;

        public ZipTextures(ZipArchive zip) => Zip = zip;

        public string Add(S3D archive, string filename)
        {
            filename = TextureDecoder.Clean(filename);
            var stem = TextureDecoder.Stem(filename);
            string name;
            Image image;
            if (archive.Contains(filename))
            {
                var data = archive[filename];
                using (var md5 = MD5.Create())
                    name = $"{stem}-{string.Concat(md5.ComputeHash(data).Take(5).Select(x => $"{x:X02}"))}.png";
                image = TextureDecoder.Decode(filename, data);
            }
            else
            {
                name = $"{stem}-{Path.GetFileNameWithoutExtension(archive.Filename)}-MISSING.png";
                image = TextureDecoder.Placeholder();
            }

            using (var entry = Zip.CreateEntry(name, CompressionLevel.Optimal).Open())
                Png.Encode(image, entry);
            return name;
        }
    }
}

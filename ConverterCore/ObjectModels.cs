using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VisualEQ.Common;
using VisualEQ.LegacyFileReader;
using static System.Console;

namespace VisualEQ.ConverterCore
{
    // The models that a door of one zone can have: everything in the files that the client has open
    // there. Safe to use from several threads.
    public class ObjectModels
    {
        readonly string BasePath;
        readonly ClientTextures Textures;
        readonly Dictionary<string, (Wld Wld, Fragment14 Actor)> Actors =
            new Dictionary<string, (Wld, Fragment14)>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, OESObject> Built = new Dictionary<string, OESObject>(StringComparer.OrdinalIgnoreCase);

        // What the client shows for a model it doesn't have (0x4112df).
        public const string StandIn = "IT63";

        // The models in the zone's own files, by name. The others are weapons and monsters: they
        // work too, but nobody looks for a door there.
        public readonly IReadOnlyList<string> Own;

        internal ObjectModels(string basePath, string zone, IEnumerable<Wld> shared, ClientTextures textures)
        {
            BasePath = basePath;
            Textures = textures;

            // 0x4093f8, 0x40a5e6: <zone>2_chr is only there for nine zones, and qeynos2_chr is
            // not one of them: it belongs to the zone qeynos2.
            var second = File.Exists(PathOf($"{zone}2")) ? null : $"{zone}2_chr";
            foreach (var wld in new[] { $"{zone}_obj", $"{zone}_2_obj" }.SelectMany(Open)) Add(wld);
            Own = Actors.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var wld in new[] { zone, $"{zone}_chr", second }.SelectMany(Open).Concat(shared)) Add(wld);
        }

        string PathOf(string archive) => Path.Join(BasePath, $"{archive}.s3d");

        IEnumerable<Wld> Open(string archive) => Open(BasePath, archive);

        internal static IEnumerable<Wld> Open(string basePath, string archive)
        {
            var path = Path.Join(basePath, $"{archive}.s3d");
            if (archive == null || !File.Exists(path)) return Enumerable.Empty<Wld>();
            try
            {
                var s3d = new S3D(path);
                // lights.wld has none, and is big in some zones.
                return s3d.Where(fn => fn.EndsWith(".wld") && fn != "lights.wld").Select(fn => new Wld(s3d, fn)).ToList();
            }
            catch (Exception ex)
            {
                WriteLine($"[ObjectModels] Cannot read '{archive}': {ex.Message}");
                return Enumerable.Empty<Wld>();
            }
        }

        void Add(Wld wld)
        {
            foreach (var (name, actor) in wld.GetFragments<Fragment14>())
            {
                var model = Converter.CharacterName(name);
                if (model != "" && !Actors.ContainsKey(model)) Actors[model] = (wld, actor);
            }
        }

        public bool Has(string model) => !string.IsNullOrEmpty(model) && Actors.ContainsKey(model);

        // Null when the client's files don't have it, or it has nothing to draw.
        public OESObject Get(string model)
        {
            if (!Has(model)) return null;
            lock (Built)
            {
                if (!Built.TryGetValue(model, out var built))
                {
                    var (wld, actor) = Actors[model];
                    Built[model] = built = new Converter(BasePath).BuildObject(wld, model, actor, Textures);
                }
                return built;
            }
        }
    }
}

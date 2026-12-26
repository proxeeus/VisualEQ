using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VisualEQ.Common;
using VisualEQ.LegacyFileReader;
using static System.Console;

namespace VisualEQ.ConverterCore
{
    // The zones and characters of an EverQuest client, read straight from its files. Nothing is
    // written to disk. Safe to use from several threads.
    public class ClientAssets
    {
        public readonly string BasePath;
        public readonly ClientTextures Textures = new ClientTextures();

        // Empty when BasePath isn't an EverQuest client.
        public readonly IReadOnlyList<string> Zones;

        readonly IReadOnlyDictionary<string, List<string>> ArchiveFiles;
        readonly List<CharacterArchive> Armor = new List<CharacterArchive>();
        readonly Dictionary<string, CharacterArchive> Archives = new Dictionary<string, CharacterArchive>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<(string Archive, string Name, bool Seated), Lazy<OESCharacter>> Characters =
            new Dictionary<(string, string, bool), Lazy<OESCharacter>>();
        readonly Task<Dictionary<string, Dictionary<string, int>>> Models;

        // What the client has open in every zone (0x4093f8): items first, then monsters.
        static readonly string[] SharedObjectNames = { "gequip", "gequip2", "gequip3", "sky", "global4_chr", "global6_chr", "global_chr" };
        readonly Lazy<List<Wld>> SharedObjects;

        public ClientAssets(string basePath)
        {
            BasePath = basePath;
            var exists = !string.IsNullOrEmpty(basePath) && Directory.Exists(basePath);
            Zones = exists ? new Converter(basePath).FindZones() : new List<string>();
            ArchiveFiles = (exists ? Directory.GetFiles(basePath, "*_chr*.s3d") : new string[0])
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => (Path: path, Name: Path.GetFileNameWithoutExtension(path).TrimEnd("0123456789".ToCharArray())))
                .Where(x => x.Name.EndsWith("_chr", StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Name, x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (var name in Converter.ArmorNames.Where(_ => exists))
            {
                var path = Path.Join(basePath, $"{name}.s3d");
                if (File.Exists(path)) Armor.Add(new CharacterArchive(name, new[] { path }, None, None));
            }
            Models = Task.Run(() => IndexModels());
            SharedObjects = new Lazy<List<Wld>>(() => SharedObjectNames.SelectMany(x => ObjectModels.Open(basePath, x)).ToList());
        }

        public bool HasZone(string name) => Zones.Contains(name, StringComparer.OrdinalIgnoreCase);

        public OESZone BuildZone(string name) =>
            new Converter(BasePath).BuildZone(name, Textures)
            ?? throw new FileNotFoundException($"No zone '{name}' in '{BasePath}'.");

        // The models that doors can have in a zone. Opens the zone's files, so keep the result.
        public ObjectModels ObjectsFor(string zone) => new ObjectModels(BasePath, zone, SharedObjects.Value, Textures);

        // Everything a character needs in one pose, or null when its data is damaged. Kept until
        // ReleaseCharacters, because each armor and face of a race asks for the same one.
        public OESCharacter GetCharacter(string archiveName, string name, bool seated)
        {
            Lazy<OESCharacter> character;
            lock (Characters)
            {
                var key = (archiveName, name, seated);
                if (!Characters.TryGetValue(key, out character))
                    Characters[key] = character = new Lazy<OESCharacter>(() => BuildCharacter(archiveName, name, seated));
            }
            return character.Value;
        }

        OESCharacter BuildCharacter(string archiveName, string name, bool seated)
        {
            var archive = GetArchive(archiveName);
            foreach (var wld in archive.Wlds)
                foreach (var (aname, actor) in wld.GetFragments<Fragment14>(x => Converter.CharacterName(x) == name))
                    return Converter.BuildCharacter(
                        archive, wld, aname, actor, Textures, seated ? AnimationPlan.SeatedFor(name) : AnimationPlan.Standing);
            throw new KeyNotFoundException($"No model '{name}' in {archiveName}.");
        }

        // Call when a zone is left. What nearly every zone uses stays.
        public void ReleaseCharacters()
        {
            lock (Characters)
                foreach (var key in Characters.Keys.Where(x => !IsGlobal(x.Archive)).ToList())
                    Characters.Remove(key);
            lock (Archives)
                foreach (var name in Archives.Keys.Where(x => !IsGlobal(x)).ToList())
                    Archives.Remove(name);
        }

        // Model name to archive name, for everything that can be shown in a zone.
        //   1. What the zone's own files declare: freporte's PRE is the ship SirensBane, and
        //      overthere's PRE, with more animations, is another one.
        //   2. The files the client loads everywhere, if the model is animated there.
        //   3. Any other zone, the one with the most animations first. The client would show
        //      nothing; the editor borrows the model so that you still see the spawn.
        public Dictionary<string, string> ModelsFor(string zone)
        {
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"{zone}_chr" };
            // butcher2_chr, skyshrine2_chr, ... are the zone's second file. qeynos2 is a zone.
            if (!HasZone($"{zone}2")) own.Add($"{zone}2_chr");

            int Rank(string archive, int score) =>
                own.Contains(archive) ? 0 : score < AnimationScore ? 3 : IsGlobal(archive) ? 1 : 2;

            return Models.Result
                .SelectMany(archive => archive.Value.Select(model => (Archive: archive.Key, Model: model.Key, Score: model.Value)))
                .GroupBy(x => x.Model, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(x => Rank(x.Archive, x.Score)).ThenByDescending(x => x.Score)
                        .ThenBy(x => x.Archive, StringComparer.OrdinalIgnoreCase).First().Archive,
                    StringComparer.OrdinalIgnoreCase);
        }

        public static bool IsOwn(string archive, string zone) =>
            string.Equals(archive, $"{zone}_chr", StringComparison.OrdinalIgnoreCase);

        static bool IsGlobal(string archive) => archive.StartsWith("global", StringComparison.OrdinalIgnoreCase);

        CharacterArchive GetArchive(string name)
        {
            lock (Archives)
            {
                if (!Archives.TryGetValue(name, out var archive))
                    Archives[name] = archive = OpenArchive(name);
                return archive;
            }
        }

        CharacterArchive OpenArchive(string name) =>
            new CharacterArchive(name, ArchiveFiles[name], () => Converter.DonorNames
                .Where(x => ArchiveFiles.ContainsKey(x) && !string.Equals(x, name, StringComparison.OrdinalIgnoreCase))
                .Select(GetArchive), () => Armor);

        static IEnumerable<CharacterArchive> None() => Enumerable.Empty<CharacterArchive>();

        const int AnimationScore = 1000;

        // Archive to model to score: its animations, then its meshes. Reads little more than the
        // names in each file, and lets go of all but the global ones.
        Dictionary<string, Dictionary<string, int>> IndexModels()
        {
            var index = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
            Parallel.ForEach(ArchiveFiles.Keys, options, name =>
            {
                try
                {
                    var archive = IsGlobal(name) ? GetArchive(name) : OpenArchive(name);
                    var models = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (wld, aname, actor) in archive.Actors())
                    {
                        var model = Converter.CharacterName(aname);
                        if (models.ContainsKey(model)) continue; // the first of a name is the one that gets built
                        var (animations, meshes) = Converter.Inspect(archive, wld, model, actor);
                        models[model] = animations * AnimationScore + meshes;
                    }
                    lock (index) index[name] = models;
                }
                catch (Exception ex)
                {
                    WriteLine($"[ClientAssets] Cannot read '{name}': {ex.Message}");
                }
            });
            return index;
        }
    }
}

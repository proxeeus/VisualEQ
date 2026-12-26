using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Runtime.Serialization;
using MoreLinq;
using VisualEQ.Common;
using VisualEQ.LegacyFileReader;
using static System.Console;
using Extensions = VisualEQ.Common.Extensions;

namespace VisualEQ.ConverterCore
{
    public enum ConvertedType
    {
        None,
        Zone,
        Characters
    }

    // Turns the client's files into the scene chunks VisualEQ works with (OESZone, OESCharacter).
    // The app keeps the result in memory, see ClientAssets. Convert() writes it to a zip
    // instead, for ConverterApp and the tools that read such zips.
    public class Converter
    {
        public string BasePath;

        // Directory where Convert() writes `{name}_oes.zip`.
        public string OutputPath;

        Dictionary<(string, string), string> TextureMap;

        public Converter(string basePath) : this(basePath, ".") { }

        public Converter(string basePath, string outputPath)
        {
            BasePath = basePath;
            OutputPath = outputPath ?? ".";
        }

        string OutputZip(string name) => Path.Combine(OutputPath, $"{name}_oes.zip");

        // Where a conversion writes until it is complete.
        string PartialZip(string name) => OutputZip(name) + ".partial";

        // Short names of the zones in BasePath that BuildZone() can build. Opens every .eqg to
        // tell zones from model archives (the Trilogy client has none).
        public List<string> FindZones() =>
            FindFiles("*_obj.s3d")
                .Select(fn => fn.Substring(0, fn.Length - "_obj.s3d".Length))
                // cobaltscar_2_obj.s3d is a second object archive of cobaltscar, not a zone.
                .Where(name => Exists($"{name}.s3d"))
                .Concat(FindFiles("*.eqg").Select(Path.GetFileNameWithoutExtension).Where(IsEqgZone))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        bool IsEqgZone(string name)
        {
            if (Exists($"{name}.zon")) return true;
            try
            {
                return new S3D(Filename($"{name}.eqg")).Contains($"{name}.zon");
            }
            catch (Exception ex)
            {
                WriteLine($"[Converter] Cannot read '{name}.eqg': {ex.Message}");
                return false;
            }
        }

        // The zip gets its final name only once it is complete, so a conversion that fails or is
        // cut short never leaves a broken one behind.
        public ConvertedType Convert(string name)
        {
            var partial = PartialZip(name);
            try
            {
                OESChunk root;
                using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
                {
                    root = name.EndsWith("_chr")
                        ? BuildCharacters(name, new ZipTextures(zip))
                        : (OESChunk)BuildZone(name, new ZipTextures(zip));
                    if (root != null)
                        using (var entry = zip.CreateEntry("main.oes", CompressionLevel.Optimal).Open())
                            OESFile.Write(entry, root);
                }
                if (root == null) return ConvertedType.None;
                File.Move(partial, OutputZip(name), overwrite: true);
                return root is OESZone ? ConvertedType.Zone : ConvertedType.Characters;
            }
            finally
            {
                if (File.Exists(partial)) File.Delete(partial);
            }
        }

        // The zone's geometry, objects, lights and liquids, or null when the client doesn't have it.
        public OESZone BuildZone(string name, ITextureStore textures) =>
            BuildWldZone(name, textures) ?? BuildEqgZone(name, textures);

        OESZone BuildWldZone(string name, ITextureStore textures)
        {
            var fns = FindFiles($"{name}.s3d").Concat(FindFiles($"{name}_*.s3d")).Where(fn => !fn.Contains("_chr")).ToList();
            if (!fns.Contains($"{name}_obj.s3d")) return null;
            return BuildWldZone(name, fns.Select(fn => new S3D(Filename(fn))).ToList(), textures);
        }

        OESZone BuildWldZone(string name, List<S3D> s3ds, ITextureStore textures)
        {
            var wlds = s3ds.Select(s3d => s3d.Where(fn => fn.EndsWith(".wld")).Select(fn => new Wld(s3d, fn)))
                .SelectMany(x => x).ToList();

            var texs = wlds
                .Select(x =>
                    x.GetFragments<Fragment03>().Select(y => y.Fragment.Filenames.Select(z => (x.S3D, z))))
                .SelectMany(x => x).SelectMany(x => x).Distinct();
            TextureMap = texs.Select(x => ((x.Item1.Filename, x.Item2), textures.Add(x.Item1, x.Item2)))
                .ToDictionary(t => t.Item1, t => t.Item2);

            var zone = new OESZone(name);

            foreach (var wld in wlds)
            {
                if (wld.Filename != name + ".wld") continue;
                CreateMeshAndSkin(
                    wld, zone,
                    wld.GetFragments<Fragment36>().Select(mesh => new MeshPiece(mesh.Fragment))
                );
                break;
            }

            var objMap = new Dictionary<string, OESObject>();
            foreach (var wld in wlds)
            {
                if (wld.Filename == name + ".wld") continue;

                // Walk Fragment14 (ACTORDEFs), not raw Fragment36s. Fragment15 instances
                // reference actors by name — for static Fragment2D actors (BALLISTAE,
                // CBTENT101, ...) that used to map 1:1 to a Fragment36 name, but Kunark+
                // introduced skeletal-static actors (TREE102, WARDPINE101, ...) where a
                // single ACTORDEF composes a Fragment11 skeleton with several bone-
                // attached Fragment36 branch/trunk meshes. The old converter, keyed by
                // Fragment36 name (TR102BR10, TR102TNK1, ...), never matched the
                // TREE102_ACTORDEF the instance pointed at — so every Kunark tree was
                // silently skipped. LANTERN resolves this the same way via Actor.cs +
                // ObjectInstance.cs (see reference-lantern-extractor memory).
                foreach (var (actorName, actor) in wld.GetFragments<Fragment14>())
                {
                    var objname = actorName;
                    if (objname.EndsWith("_ACTORDEF"))
                        objname = objname.Substring(0, objname.Length - "_ACTORDEF".Length);
                    if (string.IsNullOrEmpty(objname) || objMap.ContainsKey(objname)) continue;

                    var obj = BuildObject(wld, objname, actor);
                    if (obj == null) continue;
                    objMap[objname] = obj;
                    zone.Add(obj);
                }
            }

            foreach (var wld in wlds)
            {
                if (wld.Filename == name + ".wld") continue;

                foreach (var (instname, instance) in wld.GetFragments<Fragment15>())
                {
                    var objname = instance.Reference.Value?.Replace("_ACTORDEF", "");
                    if (objname == null || !objMap.ContainsKey(objname)) continue;
                    var rot = Quaternion.CreateFromAxisAngle(new Vector3(0, 0, 1), instance.Rotation.Z) *
                              Quaternion.CreateFromAxisAngle(new Vector3(0, 1, 0), instance.Rotation.Y) *
                              Quaternion.CreateFromAxisAngle(new Vector3(1, 0, 0), instance.Rotation.X);
                    zone.Add(new OESInstance(objMap[objname], instance.Position, instance.Scale, rot));

                    // Transform each region defined in the object's local space into
                    // world space for this instance, and emit onto the zone. Rotation
                    // + scale + translation, then re-AABB the 8 corners so the world
                    // AABB is still axis-aligned. Query API only cares about world XY.
                    var obj = objMap[objname];
                    var xform = Matrix4x4.CreateScale(instance.Scale) *
                                Matrix4x4.CreateFromQuaternion(rot) *
                                Matrix4x4.CreateTranslation(instance.Position);
                    foreach (var lr in obj.Find<OESRegion>())
                    {
                        var (wMin, wMax) = TransformAabb(lr.Min, lr.Max, xform);
                        zone.Add(new OESRegion(lr.Name, lr.Kind, wMin, wMax));
                    }
                }
            }

            var lights = wlds.FirstOrDefault(x => x.Filename == "lights.wld");
            if (lights != null)
            {
                var fragments = lights.GetFragments<Fragment28>();
                if (fragments != null && fragments.Count() > 0)
                {
                    foreach (var lf in fragments)
                    {
                        var light = lf.Fragment;
                        var sl = light.Reference.Value.Reference.Value;
                        zone.Add(new OESLight(light.Pos, sl.Color, light.Radius, sl.Attenuation ?? 200));
                    }
                }
            }


            return zone;
        }

        // An object that doesn't move, such as a tree, a door or a sword on the ground. Null when it
        // has nothing to draw. TextureMap must hold the textures of `wld`.
        OESObject BuildObject(Wld wld, string name, Fragment14 actor)
        {
            var pieces = new List<MeshPiece>();
            foreach (var r in actor.References)
            {
                if (r.Value is Fragment2D f2d)
                {
                    var mesh36 = f2d.Reference.Value;
                    if (mesh36?.TextureListReference.Value != null)
                        pieces.Add(new MeshPiece(mesh36));
                }
                else if (r.Value is Fragment11 f11)
                {
                    pieces.AddRange(BakeSkeletalObjectPieces(f11));
                }
            }
            if (pieces.Count == 0) return null;

            var obj = new OESObject(name);
            CreateMeshAndSkin(wld, obj, pieces);
            return obj;
        }

        // One object on its own, or null when it is damaged or has nothing to draw.
        public OESObject BuildObject(Wld wld, string name, Fragment14 actor, ITextureStore textures)
        {
            try
            {
                TextureMap = wld.GetFragments<Fragment03>().SelectMany(x => x.Fragment.Filenames).Distinct()
                    .ToDictionary(fn => (wld.S3D.Filename, fn), fn => textures.Add(wld.S3D, fn));
                return BuildObject(wld, name, actor);
            }
            catch (Exception ex)
            {
                WriteLine($"[Converter] Skipping object '{name}' in {wld.S3D.Filename}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        // Every character of an archive set with every idle animation, for Convert().
        OESRoot BuildCharacters(string name, ITextureStore textures)
        {
            var fns = FindFiles($"{name}*.s3d");
            if (fns.Count == 0) return null;
            var donors = DonorNames
                .Where(x => !string.Equals(x, name, StringComparison.OrdinalIgnoreCase) && Exists($"{x}.s3d"))
                .Select(x => new CharacterArchive(x, new[] { Filename($"{x}.s3d") }, Enumerable.Empty<CharacterArchive>, Enumerable.Empty<CharacterArchive>))
                .ToList();
            var armor = ArmorNames
                .Where(x => Exists($"{x}.s3d"))
                .Select(x => new CharacterArchive(x, new[] { Filename($"{x}.s3d") }, Enumerable.Empty<CharacterArchive>, Enumerable.Empty<CharacterArchive>))
                .ToList();
            var archive = new CharacterArchive(name, fns.Select(Filename), () => donors, () => armor);

            var root = new OESRoot();
            foreach (var (wld, aname, actor) in archive.Actors())
            {
                var model = BuildCharacter(archive, wld, aname, actor, textures, AnimationPlan.Everything);
                if (model != null) root.Add(model);
            }
            return root;
        }

        // Zone chr files (freporte_chr, qeynos_chr, ...) declare skeletons like
        // FPM/QCF/QCM/FEM/etc. whose animation tracks (Fragment13) actually live
        // in global_chr.wld under the ELM/ELF donor prefix, and the client
        // resolves them across files (eqgame.exe 0x48dbb9). Without global_chr
        // as a donor, FPM/QCF/QCM end up with ONLY a bind pose: a T-pose.
        //
        // global3_chr has no models at all, only what was added to those shared skeletons later:
        // the sitting idle P07, for one.
        public static readonly string[] DonorNames = { "global_chr", "global3_chr" };

        // The Velious armor of the player races, one file for each armor number. No models, only
        // materials (DAMCH1901). The client loads them at startup (0x40940f).
        public static readonly string[] ArmorNames = Enumerable.Range(17, 7).Select(i => $"global{i}_amr").ToArray();

        const string ActorSuffix = "_ACTORDEF";

        public static string CharacterName(string actorName) =>
            actorName.EndsWith(ActorSuffix, StringComparison.Ordinal)
                ? actorName.Substring(0, actorName.Length - ActorSuffix.Length)
                : actorName;

        // Null when the model is damaged: one bad actor must not cost the others of its archive.
        public static OESCharacter BuildCharacter(
            CharacterArchive archive, Wld wld, string aname, Fragment14 actor, ITextureStore textures, AnimationPlan plan)
        {
            var model = new OESCharacter(CharacterName(aname));
            try
            {
                var skin = new OESSkin();
                model.Add(skin);
                foreach (var elem in actor.References)
                    switch (elem.Value)
                    {
                        case Fragment11 f11:
                            GenerateAnimatedMeshes(wld, textures, model, skin, f11.Reference.Value, archive, plan);
                            break;
                        case Fragment2D f2d:
                            // Non-skeletal actor (BOAT, SHIP, EYE, ...). The Fragment14
                            // references a Fragment2D directly, which points at a
                            // Fragment36 static mesh. Emit it as a single-frame animated
                            // mesh so the runtime loader still finds a bind pose under
                            // `animations[""]`.
                            if (f2d.Reference.Value is Fragment36 f36)
                                GenerateStaticMesh(wld, textures, model, skin, f36);
                            else
                                WriteLine($"[Converter] Fragment2D on '{aname}' resolved to null Fragment36");
                            break;
                        default:
                            WriteLine($"Unknown reference from 0x14 fragment on '{aname}' to {elem.Value}");
                            break;
                    }
                return model;
            }
            catch (Exception ex)
            {
                WriteLine($"[Converter] Skipping character '{model.Name}' in {archive.Name}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        class AniTreePrecursor
        {
            public uint Index;
            public (Quaternion Rotate, Vector3 Translate, float Scale)[] Frames;
            public uint? FrameTime; // milliseconds
            public AniTreePrecursor[] Children;
        }

        class AniTreeFrame
        {
            public uint Index;
            public (Quaternion Rotate, Vector3 Translate, float Scale) Transform;
            public AniTreeFrame[] Children;
        }

        // LANTERN's `ClientData/animationsources.txt` — maps a character model
        // code to the model whose animation tracks it should inherit. Classic
        // EQ's global_chr.s3d only stores animated pose tracks for a handful
        // of "donor" models (ELM/ELF for humans, DWM/DWF for stubby races,
        // OGF for large humanoids, etc.). Every other playable race + a lot
        // of NPC races carry only a bind pose in their own tracks; the client
        // resolves this at load time via this same mapping. If we don't apply
        // it here, HAM/DAM/HIM/etc. render as T-poses because the OES emits
        // zero OESAnimationSets for them. Kept as a static table (~90 entries,
        // stable over ~20 years) to avoid runtime file I/O.
        static readonly Dictionary<string, string> AnimationSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "HUM", "ELM" }, { "HUF", "ELF" },
            { "BAM", "ELM" }, { "BAF", "ELF" },
            { "ERM", "ELM" }, { "ERF", "ELF" },
            { "HIM", "ELM" }, { "HIF", "ELF" },
            { "DAM", "ELM" }, { "DAF", "ELF" },
            { "HAM", "ELM" }, { "HAF", "ELF" },
            { "TRM", "OGF" }, { "TRF", "OGF" },
            { "OGM", "OGF" },
            { "HOM", "DWM" }, { "HOF", "DWF" },
            { "GNM", "DWM" }, { "GNF", "DWF" },
            { "BRM", "ELM" }, { "BRF", "ELF" },
            { "GOM", "GIA" }, { "GOL", "GIA" },
            { "BET", "SPI" },
            { "CPF", "CPM" },
            { "FRG", "FRO" },
            { "GAM", "GAR" },
            { "GHU", "GOB" },
            { "FPM", "ELM" },
            { "IMP", "GAR" },
            { "GRI", "DRK" },
            { "KOB", "WER" },
            { "LIF", "LIM" },
            { "MIN", "GNN" },
            { "BGM", "ELM" },
            { "PIF", "FAF" },
            { "BGG", "KGO" },
            { "SKE", "ELM" },
            { "TIG", "LIM" },
            { "HHM", "ELM" },
            { "ZOM", "ELM" }, { "ZOF", "ELF" },
            { "QCM", "ELM" }, { "QCF", "ELF" },
            { "PUM", "LIM" },
            { "NGM", "ELM" },
            { "EGM", "ELM" },
            { "RIM", "DWM" }, { "RIF", "DWF" },
            { "SKU", "RAT" },
            { "SPH", "DRK" },
            { "ARM", "RAT" },
            { "CLM", "DWM" }, { "CLF", "DWF" }, { "CL", "DWM" },
            { "HLM", "ELM" }, { "HLF", "ELF" },
            { "GRM", "OGF" }, { "GRF", "OGF" },
            { "OKM", "OGF" }, { "OKF", "OGF" },
            { "KAM", "DWM" }, { "KAF", "DWF" }, { "KA",  "DWM" },
            { "FEM", "ELM" }, { "FEF", "ELF" },
            { "GFM", "ELM" }, { "GFF", "ELF" },
            { "STC", "LIM" },
            { "IKF", "IKM" },
            { "ICM", "IKM" }, { "ICF", "IKM" }, { "ICN", "IKM" },
            { "ERO", "ELF" },
            { "TRI", "ELM" },
            { "BRI", "DWM" },
            { "FDF", "FDR" },
            { "SSK", "SRW" },
            { "VRF", "VRM" },
            { "WUR", "DRA" },
            { "IKS", "IKM" },
            { "IKH", "REA" },
            { "FMO", "DRK" },
            { "BTM", "RHI" },
            { "SDE", "DML" },
            { "SPC", "SPE" },
            { "ENA", "ELM" },
            { "YAK", "GNN" },
            { "COM", "DWM" }, { "COF", "DWF" }, { "COK", "DWM" },
            { "DR2", "TRK" },
            { "HAG", "ELF" },
            { "SIR", "ELF" },
            { "STG", "FSG" },
            { "CCD", "TRK" },
            { "ABH", "ELF" },
            { "BWD", "TRK" },
            { "GDR", "DRA" },
            { "PRI", "TRK" },
        };

        static IReadOnlyCollection<string> AvailableAnimations(
            Wld wld, string modelName, Fragment10 f10, IReadOnlyList<Wld> donors, IEnumerable<string> candidates)
        {
            var rootNames = new List<string> { f10.Tracks[0].PieceTrack.Name };
            if (AnimationSources.TryGetValue(modelName, out var altModel) && rootNames[0].Contains(modelName))
                rootNames.Add(rootNames[0].Replace(modelName, altModel));
            var files = new[] { wld }.Concat(donors).ToList();
            return candidates
                .Where(prefix => rootNames.Any(root => files.Any(file => file.HasFragment<Fragment13>(prefix + root))))
                .ToList();
        }

        // How many idle animations and how many meshes a character has, without building it.
        internal static (int Animations, int Meshes) Inspect(CharacterArchive archive, Wld wld, string modelName, Fragment14 actor)
        {
            foreach (var elem in actor.References)
                if (elem.Value is Fragment11 f11 && f11.Reference.Value is Fragment10 f10)
                    return (AvailableAnimations(wld, modelName, f10, archive.Donors, AnimationPlan.Standing.Candidates).Count, f10.Meshes.Length);
            return (0, actor.References.Length);
        }

        static void GenerateAnimatedMeshes(Wld wld, ITextureStore textures, OESCharacter model, OESSkin skin, Fragment10 f10, CharacterArchive archive, AnimationPlan plan)
        {
            var donors = archive.Donors;

            // Meshes we'll process this call. Starts with `f10.Meshes` (skeleton's
            // primary meshes: base body + base head), then scans the WLD for
            // ORPHAN Fragment36s named `{race}HE##_DMSPRITEDEF` with ## > 00 —
            // those are helmet variants the classic client renders as secondaries
            // (LANTERN's `WldFileCharacters.FindAdditionalAnimationsAndMeshes`
            // scans them the same way). They aren't referenced by the skeleton's
            // Fragment10.Meshes list but share the same bones, so the same anim
            // frames apply. Every downstream loop (vertex bake, poly emit, helmet
            // classifier, OESMeshGroups) iterates this combined list.
            var meshesToProcess = new List<(Fragment36 Mesh, string Name)>();
            for (var i = 0; i < f10.Meshes.Length; i++)
            {
                meshesToProcess.Add((f10.Meshes[i].Value?.Reference.Value, f10.Meshes[i].Value?.Reference.Name ?? ""));
            }
            {
                var alreadyIn = new HashSet<string>(meshesToProcess.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
                var assetUpper = model.Name.ToUpperInvariant();
                // Sort orphan helmet Fragment36s by name before append. LANTERN does
                // the same via SkeletonHierarchy.cs:440 (`SecondaryMeshes.OrderBy(x => x.Name)`)
                // — WLD encounter order isn't guaranteed to be ascending, so relying
                // on it swaps helmet variants. Concrete regression: DR2 in eastwastes
                // lists HE02 before HE01, which allocates group 2 = HE02 and group 3
                // = HE01. Loader maps helmTexture=1 → group 2 → wrong dragon head
                // (Vyemm gets Dozekar's head and vice versa).
                var helmetSecondaries = new List<(Fragment36 Mesh, string Name)>();
                foreach (var fragName in wld.GetNames<Fragment36>())
                {
                    if (alreadyIn.Contains(fragName)) continue;
                    var stripped = fragName;
                    if (stripped.EndsWith("_DMSPRITEDEF")) stripped = stripped.Substring(0, stripped.Length - "_DMSPRITEDEF".Length);
                    stripped = stripped.ToUpperInvariant();
                    if (stripped.Length != assetUpper.Length + 4) continue;
                    if (!stripped.StartsWith(assetUpper + "HE")) continue;
                    var suffix = stripped.Substring(assetUpper.Length + 2, 2);
                    if (!int.TryParse(suffix, out var num) || num == 0) continue;
                    helmetSecondaries.Add((wld.GetFragment<Fragment36>(fragName), fragName));
                }
                helmetSecondaries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                meshesToProcess.AddRange(helmetSecondaries);

                // The body in a robe (DAM01), which the client puts in place of the body (0x407e46).
                var robe = $"{assetUpper}01_DMSPRITEDEF";
                if (!alreadyIn.Contains(robe) && wld.HasFragment<Fragment36>(robe))
                    meshesToProcess.Add((wld.GetFragment<Fragment36>(robe), robe));
            }

            // The model whose tracks stand in for the ones this model lacks. This is how the
            // classic client animates races whose own chr tracks are bind-pose only.
            AnimationSources.TryGetValue(model.Name, out var altModel);
            var animations = plan.Choose(AvailableAnimations(wld, model.Name, f10, donors, plan.Candidates));

            // The model's own file first, then the donor's.
            Fragment13 FindF13(string trackName)
            {
                if (wld.GetFragment<Fragment13>(trackName) is Fragment13 own) return own;
                foreach (var donor in donors)
                    if (donor.GetFragment<Fragment13>(trackName) is Fragment13 alt) return alt;
                return null;
            }

            AniTreePrecursor BuildAniTreePrecursor(string prefix, uint index)
            {
                var track = f10.Tracks[index];
                var ptref = track.PieceTrack;
                var piecetrack = ptref.Value;
                if (prefix != "")
                {
                    // Prefer the model's own prefixed track when available;
                    // fall back to the alternate model's equivalent track
                    // (bone name with `model.Name` swapped to `altModel`).
                    if (FindF13(prefix + ptref.Name) is Fragment13 own)
                        piecetrack = own;
                    else if (altModel != null && ptref.Name.Contains(model.Name))
                    {
                        var altPieceName = prefix + ptref.Name.Replace(model.Name, altModel);
                        if (FindF13(altPieceName) is Fragment13 alt)
                            piecetrack = alt;
                    }
                }

                return new AniTreePrecursor { Index = index, Frames = piecetrack.Reference.Value.Frames, FrameTime = piecetrack.MaybeSpeed, Children = track.Children.Select(i => BuildAniTreePrecursor(prefix, (uint)i)).ToArray() };
            }

            AniTreeFrame[] BuildFrameTree(AniTreePrecursor pc, AnimationFrames which)
            {
                int GetMaxFrames(AniTreePrecursor pct) =>
                    pct.Children.Select(GetMaxFrames).Concat(new[] { pct.Frames.Length }).Max();

                // Bones can have fewer keyframes than the max frame count for the
                // anim (e.g. some bones are static across all frames while others
                // animate). Clamp per-bone to `Frames.Length-1` — previously we
                // used the raw `frame` index whenever Length > 1, which threw
                // IndexOutOfRangeException for e.g. templeveeshan's chr where a
                // model has a 4-frame animation but one bone carries only 2
                // keyframes. Crash killed the whole chr conversion mid-run,
                // leaving a partial zip with textures but no main.oes.
                AniTreeFrame BuildFrame(AniTreePrecursor pct, int frame) =>
                    new AniTreeFrame { Index = pct.Index, Transform = pct.Frames[Math.Min(frame, pct.Frames.Length - 1)], Children = pct.Children.Select(x => BuildFrame(x, frame)).ToArray() };

                var count = GetMaxFrames(pc);
                switch (which)
                {
                    case AnimationFrames.First: return new[] { BuildFrame(pc, 0) };
                    case AnimationFrames.Last: return new[] { BuildFrame(pc, count - 1) };
                    default: return count.Times(i => BuildFrame(pc, i)).ToArray();
                }
            }

            // Seconds per frame, from the first bone that moves.
            float FrameTime(AniTreePrecursor pc)
            {
                IEnumerable<AniTreePrecursor> Bones(AniTreePrecursor bone) =>
                    new[] { bone }.Concat(bone.Children.SelectMany(Bones));
                var time = Bones(pc).FirstOrDefault(x => x.Frames.Length > 1 && x.FrameTime > 0)?.FrameTime;
                return (time ?? 100) / 1000f;
            }

            var precursors = animations.ToDictionary(x => x.Name, x => BuildAniTreePrecursor(x.Name, 0));
            var trees = animations.ToDictionary(x => x.Name, x => BuildFrameTree(precursors[x.Name], x.Frames));

            var animationBuffers = new Dictionary<string, List<List<float[]>>>();
            foreach (var (name, frames) in trees)
            {
                var frameBuffers = animationBuffers[name] = meshesToProcess.Count.Times(() => new List<float[]>()).ToList();
                foreach (var frame in frames)
                {
                    var matrices = new Dictionary<uint, Matrix4x4>();

                    void BuildBoneMatrices(AniTreeFrame cur, Matrix4x4 mat)
                    {
                        // Order matches LANTERN Unity's Transform.localScale semantics: the
                        // bone's own scale multiplies before its translation/rotation, so it
                        // scales the child sub-tree in root space. Placing CreateScale after
                        // parent (i.e. between parent and this bone's T/R) means a root bone
                        // scale of e.g. 0.06 for a fish shrinks the whole downstream mesh.
                        if (cur.Transform.Scale != 1f)
                            mat = Matrix4x4.CreateScale(cur.Transform.Scale) * mat;
                        mat = Matrix4x4.CreateTranslation(cur.Transform.Translate) * mat;
                        mat = Matrix4x4.CreateFromQuaternion(cur.Transform.Rotate) * mat;
                        matrices[cur.Index] = mat;
                        cur.Children.ForEach(x => BuildBoneMatrices(x, mat));
                    }
                    BuildBoneMatrices(frame, Matrix4x4.Identity);

                    for (var i = 0; i < meshesToProcess.Count; i++)
                    {
                        // Some WLDs (notably classic Trilogy global_chr.s3d) have Fragment2D→Fragment36
                        // references that don't resolve. Skip those meshes so one bad reference doesn't
                        // sink the whole model; an empty buffer keeps `frameBuffers[i]` index-aligned
                        // with the sibling loop below (which also null-checks).
                        var mesh = meshesToProcess[i].Mesh;
                        if (mesh == null)
                        {
                            frameBuffers[i].Add(Array.Empty<float>());
                            continue;
                        }
                        var curBuffer = new float[mesh.Vertices.Length * 8];
                        // A mesh without bones of its own (EYE) hangs from the bone that lists it.
                        var vertBones = mesh.VertBones;
                        if (vertBones.Length == 0)
                            vertBones = new[] { ((uint)mesh.Vertices.Length, (uint)i) };
                        var v = 0;
                        foreach (var (count, index) in vertBones)
                        {
                            // Orphan helmet meshes might reference a bone that isn't in this
                            // Fragment10's track table (they use their own indexing). Skip
                            // gracefully — the mesh's frames will just be its bind pose,
                            // which is what LANTERN's `SetActiveMeshFromGroup` uses too.
                            if (!matrices.TryGetValue(index, out var mat)) mat = Matrix4x4.Identity;
                            for (var j = 0; j < count; ++j, ++v)
                            {
                                var position = Vector3.Transform(mesh.Vertices[v], mat);
                                var normal = Vector3.Transform(mesh.Normals[v], mat);
                                var o = v * 8;
                                curBuffer[o] = position.X;
                                curBuffer[o + 1] = position.Y;
                                curBuffer[o + 2] = position.Z;
                                curBuffer[o + 3] = normal.X;
                                curBuffer[o + 4] = normal.Y;
                                curBuffer[o + 5] = normal.Z;
                                curBuffer[o + 6] = mesh.TexCoords[v].X;
                                curBuffer[o + 7] = mesh.TexCoords[v].Y;
                            }
                        }
                        frameBuffers[i].Add(curBuffer);
                    }
                }
            }

            (List<uint>, Dictionary<string, OESAnimationBuffer>) RewriteBuffers(List<uint> indices, Dictionary<string, List<float[]>> vertices)
            {
                var oinds = new List<uint>();
                var indmap = new Dictionary<uint, uint>();
                foreach (var index in indices)
                {
                    if (!indmap.ContainsKey(index))
                        indmap[index] = (uint)indmap.Count;
                    oinds.Add(indmap[index]);
                }
                var indexorder = indmap.OrderBy(x => x.Value).Select(x => x.Key).ToList();

                IReadOnlyList<float> Remap(float[] verts)
                {
                    var remapped = new float[indexorder.Count * 8];
                    for (var i = 0; i < indexorder.Count; ++i)
                        Array.Copy(verts, (int)indexorder[i] * 8, remapped, i * 8, 8);
                    return remapped;
                }

                for (var i = 0; i < oinds.Count; i += 3)
                {
                    var temp = oinds[i + 1];
                    oinds[i + 1] = oinds[i + 2];
                    oinds[i + 2] = temp;
                }

                return (oinds, vertices.Select(kv => (kv.Key, new OESAnimationBuffer(kv.Value.Select(Remap).ToList()))).ToDictionary(t => t.Key, t => t.Item2));
            }

            // Classify each source Fragment36 into a helmet group per LANTERN's
            // SkeletonImporter (mesh name == asset name OR ends in "00" → primary,
            // else → secondary in insertion order). Base body + HE00 (base head)
            // become groups 0/1. Helmet variants HE01, HE02, HE03 become groups
            // 2, 3, 4 (rendered one at a time based on npc.HelmTexture).
            //
            // We track group per meshesToProcess index; poly-groups within one
            // Fragment36 all share the same helmet group.
            var f36HelmetGroup = new uint[meshesToProcess.Count];
            {
                var assetName = model.Name.ToUpperInvariant();
                var nextSecondary = 2u; // groups 2, 3, 4… allocated in sorted-name order
                for (var mi = 0; mi < meshesToProcess.Count; mi++)
                {
                    var fragName = meshesToProcess[mi].Name;
                    var stripped = fragName;
                    if (stripped.EndsWith("_DMSPRITEDEF")) stripped = stripped.Substring(0, stripped.Length - "_DMSPRITEDEF".Length);
                    stripped = stripped.ToUpperInvariant();
                    if (stripped == assetName) { f36HelmetGroup[mi] = OESMeshGroups.Body; continue; }
                    if (stripped == assetName + "01") { f36HelmetGroup[mi] = OESMeshGroups.Robe; continue; }
                    // {race}HE00 pattern → base head (group 1)
                    // {race}HE## for ## > 00 → helmet secondary (group nextSecondary), unless the
                    // skeleton lists it: then it is a part of the body. The wings of pixies and
                    // faeries are PIFHE01 and FAFHE01. The client only ever swaps the head.
                    if (stripped.Length == assetName.Length + 4 && stripped.StartsWith(assetName + "HE"))
                    {
                        var suffix = stripped.Substring(assetName.Length + 2, 2);
                        if (int.TryParse(suffix, out var num))
                        {
                            f36HelmetGroup[mi] = num == 0 ? OESMeshGroups.Head
                                : mi < f10.Meshes.Length ? OESMeshGroups.Always
                                : nextSecondary++;
                            continue;
                        }
                    }
                    // Unrecognised suffix: always render, which keeps the model intact.
                    f36HelmetGroup[mi] = OESMeshGroups.Always;
                }
            }

            var meshGroups = new List<uint>();

            var asets = animations.Where(x => x.Name != "").ToDictionary(x => x.Name, x => new OESAnimationSet(x.Name, FrameTime(precursors[x.Name])));
            meshesToProcess.Count.Times(i =>
            {
                var meshf = meshesToProcess[i].Mesh;
                if (meshf == null) return; // Skip unresolved mesh — matches the null-guard in the animationBuffers loop above.
                var omats = meshf.TextureListReference.Value.References.Select(matref =>
                    CharacterMaterial(wld, textures, MaterialName(matref.Name), matref.Value)).ToList();
                var offset = 0U;
                meshf.PolyTexs.ForEach(v =>
                {
                    var polys = meshf.Polygons.Skip((int)offset).Take((int)v.Count).Select(x => new[] { x.A, x.B, x.C }).SelectMany(x => x).ToList();
                    offset += v.Count;
                    skin.Add(omats[(int)v.Index]);
                    var (ibuffer, vbuffers) = RewriteBuffers(
                        polys,
                        animationBuffers.Select(kv => (kv.Key, kv.Value[i])).ToDictionary(t => t.Key, t => t.Item2)
                    );
                    var amesh = new OESAnimatedMesh(true, ibuffer, (uint)vbuffers.Values.First().VertexBuffers[0].Count);
                    model.Add(amesh);
                    meshGroups.Add(f36HelmetGroup[i]);
                    foreach (var prefix in vbuffers.Keys)
                    {
                        if (prefix == "")
                            amesh.Add(vbuffers[""]);
                        else
                            asets[prefix].Add(vbuffers[prefix]);
                    }
                });
            });
            asets.ForEach(kv => model.Add(kv.Value));
            model.Add(new OESMeshGroups(meshGroups));

            // The mesh only names the materials of the base outfit. Armor, robes and faces are
            // more materials with nearly the same name, which nothing refers to: the client looks
            // them up by name when it dresses a spawn (0x406b0d), in every file it has loaded.
            //
            //   DAMCH0001 → DAMCH1901   armor number (npc.Texture)
            //   CLK0401   → CLK0501     robe
            //   HUMHE0001 → HUMHE0011   face (npc.Face)
            {
                string Slot(string material) =>
                    material.Length == 9 ? material.Substring(0, 5)
                    : material.StartsWith("CLK", StringComparison.OrdinalIgnoreCase) ? "CLK"
                    : null;

                var known = new HashSet<string>(
                    skin.Find<OESMaterial>().SelectMany(x => x.Find<OESMaterialName>()).Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                var slots = new HashSet<string>(known.Select(Slot).Where(x => x != null), StringComparer.OrdinalIgnoreCase);
                foreach (var file in new[] { wld }.Concat(archive.Donors).Concat(archive.Armor))
                    foreach (var fragName in file.GetNames<Fragment30>())
                    {
                        var material = MaterialName(fragName);
                        var slot = Slot(material);
                        if (slot == null || !slots.Contains(slot) || known.Contains(material)) continue;
                        var f30 = file.GetFragment<Fragment30>(fragName);
                        if ((f30.Reference.Value?.Reference.Value?.References?.Length ?? 0) == 0) continue;
                        known.Add(material);
                        skin.Add(CharacterMaterial(file, textures, material, f30));
                    }
            }
        }

        static string MaterialName(string fragmentName) =>
            fragmentName.EndsWith("_MDF", StringComparison.Ordinal) ? fragmentName.Substring(0, fragmentName.Length - 4) : fragmentName;

        // Whether the first color of a picture is see-through, from the client's table of drawing
        // methods (0x410d41, bit 0x80). Ordinary skin and armor is 0x14: solid, and there the first
        // color is one like any other.
        static bool HasHoles(uint method)
        {
            switch (method)
            {
                case 0x80000007:
                case 0x80000008:
                case 0x80000013:
                case 0x80000016:
                case 0x80000019:
                    return true;
                default:
                    return false;
            }
        }

        // The drawing methods that let what is behind show through, from the same table: bit
        // 0x1000000. The opacity is in bits 16-19, in sixteenths. With bit 0x100000 the client adds
        // the picture to what is behind it (eqgfx_dx7 0x10048cdf) and counts one sixteenth more
        // (0x1000d0e4): ghosts, fairy wings.
        static OESEffect Blending(uint method)
        {
            switch (method)
            {
                case 0x80000005: // 0x1280557: water and air elementals
                    return new OESEffect("blended") { ["opacity"] = 8 / 16f };
                case 0x8000000B: // 0x13b0557: the ghost ship
                case 0x80000017: // 0x11b0507: spectral iksar and sarnaks
                    return new OESEffect("added") { ["opacity"] = 12 / 16f };
                default:
                    return null;
            }
        }

        static OESMaterial CharacterMaterial(Wld wld, ITextureStore textures, string name, Fragment30 material)
        {
            var filename = material.Reference.Value.Reference.Value.References[0].Value.Filenames[0];
            var blending = Blending(material.Flags);
            var ret = new OESMaterial(HasHoles(material.Flags), blending != null, false) { new OESMaterialName(name), new OESTexture(textures.Add(wld.S3D, filename)) };
            if (blending != null) ret.Add(blending);
            return ret;
        }

        // Non-skeletal actors (BOAT, SHIP, EYE_OF_ZOMM, ...) — the Fragment14
        // ActorDef references a Fragment2D → Fragment36 mesh directly, with no
        // Fragment11 skeleton track set. Emit each Fragment36 poly group as an
        // OESAnimatedMesh with a single "" (bind-pose) frame so the runtime
        // loader treats it the same as a zero-animation character. All vertices
        // are baked in local space (identity transform) since there's no
        // skeleton to animate.
        static void GenerateStaticMesh(Wld wld, ITextureStore textures, OESCharacter model, OESSkin skin, Fragment36 mesh)
        {
            if (mesh == null || mesh.TextureListReference.Value == null) return;

            var omats = mesh.TextureListReference.Value.References.Select(matref =>
                CharacterMaterial(wld, textures, MaterialName(matref.Name), matref.Value)).ToList();

            // Flatten every vertex to the interleaved (pos, normal, uv) format the loader
            // expects. No bone matrix — static meshes bake their world-space verts as-is.
            var vertsFlat = new List<float>(mesh.Vertices.Length * 8);
            for (var i = 0; i < mesh.Vertices.Length; i++)
            {
                var v = mesh.Vertices[i];
                var n = i < mesh.Normals.Length ? mesh.Normals[i] : Vector3.UnitZ;
                var uv = i < mesh.TexCoords.Length ? mesh.TexCoords[i] : Vector2.Zero;
                vertsFlat.Add(v.X); vertsFlat.Add(v.Y); vertsFlat.Add(v.Z);
                vertsFlat.Add(n.X); vertsFlat.Add(n.Y); vertsFlat.Add(n.Z);
                vertsFlat.Add(uv.X); vertsFlat.Add(uv.Y);
            }

            var offset = 0U;
            foreach (var (count, texIndex) in mesh.PolyTexs)
            {
                var polys = mesh.Polygons.Skip((int)offset).Take((int)count)
                    .SelectMany(x => new[] { x.A, x.B, x.C })
                    .ToList();
                offset += count;
                skin.Add(omats[(int)texIndex]);

                // Compact indices to only the verts this poly group uses, remap
                // triangles into the compacted space, and swap winding order to
                // match the animated-mesh path (which flips [i+1]<->[i+2]).
                var indmap = new Dictionary<uint, uint>();
                var oinds = new List<uint>(polys.Count);
                foreach (var index in polys)
                {
                    if (!indmap.ContainsKey(index)) indmap[index] = (uint)indmap.Count;
                    oinds.Add(indmap[index]);
                }
                for (var i = 0; i < oinds.Count; i += 3)
                {
                    var tmp = oinds[i + 1];
                    oinds[i + 1] = oinds[i + 2];
                    oinds[i + 2] = tmp;
                }
                var indexOrder = indmap.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList();
                var compactVerts = new List<float>(indexOrder.Count * 8);
                foreach (var srcIdx in indexOrder)
                    for (var k = 0; k < 8; k++)
                        compactVerts.Add(vertsFlat[(int)srcIdx * 8 + k]);

                var amesh = new OESAnimatedMesh(true, oinds, (uint)(compactVerts.Count / 8));
                model.Add(amesh);
                amesh.Add(new OESAnimationBuffer(new IReadOnlyList<float>[] { compactVerts }));
            }
        }

        OESZone BuildEqgZone(string name, ITextureStore textures)
        {
            var ename = $"{name}.eqg";
            if (!Exists(ename)) return null;

            var eqg = new S3D(Filename(ename));
            var zname = $"{name}.zon";
            if (eqg.Contains(zname))
                return BuildEqgZone(name, ename, eqg, new Zon(eqg, eqg.Open(zname)), textures);
            if (!Exists(zname)) return null;
            using (var fp = File.OpenRead(Filename(zname)))
                return BuildEqgZone(name, ename, eqg, new Zon(eqg, fp), textures);
        }

        OESZone BuildEqgZone(string name, string ename, S3D eqg, Zon zon, ITextureStore textures)
        {
            var texs = zon.Objects.Select(x => x.Materials.Values.Select(y =>
                y.Properties.Values.Where(z => z is string w && w.ToLower().EndsWith(".dds")).Select(z =>
                    (string)z)).SelectMany(y => y)).SelectMany(x => x).OrderBy(x => x).Distinct();
            TextureMap = texs.Select(x => ((ename, x), textures.Add(eqg, x)))
                .ToDictionary(t => t.Item1, t => t.Item2);

            var zone = new OESZone(name);
            var objs = zon.Objects.Select((obj, i) =>
            {
                var root = obj.IsTer ? (OESChunk)zone : new OESObject();
                if (root != zone)
                    zone.Add(root);
                var skin = new OESSkin();
                root.Add(skin);
                obj.Meshes.ForEach(mesh =>
                {
                    if (!obj.Materials.ContainsKey(mesh.Key.MatIndex)) return;
                    var mat = obj.Materials[mesh.Key.MatIndex];
                    if (mat.Properties.ContainsKey("e_TextureNormal0") && (string)mat.Properties["e_TextureNormal0"] != "None")
                    {
                        skin.Add(new OESMaterial(false, false, false) {
                            new OESEffect("diffuse+normal"),
                            new OESTexture(TextureMap[(ename, (string) mat.Properties["e_TextureDiffuse0"])]),
                            new OESTexture(TextureMap[(ename, (string) mat.Properties["e_TextureNormal0"])])
                        });
                    }
                    else
                        skin.Add(new OESMaterial(false, false, false) { new OESTexture(TextureMap[(ename, (string)mat.Properties["e_TextureDiffuse0"])]) });
                    var (vb, ib) = OptimizeBuffers(obj.VertexBuffer, mesh.Value);
                    root.Add(new OESStaticMesh(mesh.Key.Collidable, ib, vb));
                });
                return obj.IsTer ? null : root;
            }).ToList();

            zon.Placeables.ForEach(instance =>
            {
                if (objs.Count <= instance.ObjId || objs[instance.ObjId] == null) return;

                zone.Add(new OESInstance(
                    (OESObject)objs[instance.ObjId],
                    instance.Position,
                    new Vector3(instance.Scale),
                    Quaternion.CreateFromAxisAngle(new Vector3(0, 0, 1), instance.Rotation.X) *
                    Quaternion.CreateFromAxisAngle(new Vector3(0, 1, 0), instance.Rotation.Y) *
                    Quaternion.CreateFromAxisAngle(new Vector3(1, 0, 0), instance.Rotation.Z)));
            });

            zon.Lights.ForEach(light => zone.Add(new OESLight(light.Position, light.Color, light.Radius, 200)));

            return zone;
        }

        (float[] VertexBuffer, uint[] IndexBuffer) OptimizeBuffers(IReadOnlyList<float> vb, IReadOnlyList<uint> ib)
        {
            var pvb = (0, vb.Count, 8).Range().Select(i => (
                new Vector3(vb[i++], vb[i++], vb[i++]),
                new Vector3(vb[i++], vb[i++], vb[i++]),
                new Vector2(vb[i++], vb[i])
            )).ToList();

            var ovb = new List<float>();
            var vertMap = new Dictionary<(Vector3, Vector3, Vector2), uint>();

            uint Add((Vector3, Vector3, Vector2) vert)
            {
                if (vertMap.ContainsKey(vert)) return vertMap[vert];

                var ind = vertMap[vert] = (uint)vertMap.Count;
                ovb.AddRange(vert.Item1.AsArray());
                ovb.AddRange(vert.Item2.AsArray());
                ovb.AddRange(vert.Item3.AsArray());
                return ind;
            }

            var oib = ib.Select(x => Add(pvb[(int)x])).ToArray();
            return (ovb.ToArray(), oib);
        }

        // Transform the 8 corners of a local-space AABB through a world matrix and
        // re-fit an axis-aligned AABB in world space. Necessary because the query API
        // only checks a world-XY point against min/max — a rotated instance without
        // this pass would have the wrong footprint.
        static (Vector3 Min, Vector3 Max) TransformAabb(Vector3 lMin, Vector3 lMax, Matrix4x4 xform)
        {
            Span<Vector3> corners = stackalloc Vector3[8];
            corners[0] = new Vector3(lMin.X, lMin.Y, lMin.Z);
            corners[1] = new Vector3(lMax.X, lMin.Y, lMin.Z);
            corners[2] = new Vector3(lMin.X, lMax.Y, lMin.Z);
            corners[3] = new Vector3(lMax.X, lMax.Y, lMin.Z);
            corners[4] = new Vector3(lMin.X, lMin.Y, lMax.Z);
            corners[5] = new Vector3(lMax.X, lMin.Y, lMax.Z);
            corners[6] = new Vector3(lMin.X, lMax.Y, lMax.Z);
            corners[7] = new Vector3(lMax.X, lMax.Y, lMax.Z);
            var min = Vector3.Transform(corners[0], xform);
            var max = min;
            for (var i = 1; i < 8; i++)
            {
                var w = Vector3.Transform(corners[i], xform);
                min = Vector3.Min(min, w);
                max = Vector3.Max(max, w);
            }
            return (min, max);
        }

        static string KindLabel(byte kind)
        {
            switch (kind)
            {
                case OESRegion.KindWater: return "water";
                case OESRegion.KindLava:  return "lava";
                case OESRegion.KindSlime: return "slime";
                default: return "other";
            }
        }

        // Skeletal-static zone actors (Kunark trees, Warslik pines, cabilis pillars):
        // Fragment14 → Fragment11 → Fragment10 with N bone-attached Fragment36 meshes
        // sharing one skeleton. There's no animation — we bake the bind pose (frame 0
        // of every Fragment13 piece track) into the mesh vertices and hand the caller
        // a set of MeshPieces ready to feed into the existing static-object pipeline.
        // Mirrors GenerateAnimatedMeshes' bone-matrix walk but uses only frame 0 and
        // pre-transforms verts in place instead of emitting animation buffers.
        IEnumerable<MeshPiece> BakeSkeletalObjectPieces(Fragment11 f11)
        {
            var f10 = f11?.Reference.Value;
            if (f10 == null) yield break;

            var boneMats = new Dictionary<uint, Matrix4x4>();
            void Walk(uint idx, Matrix4x4 parent)
            {
                if (idx >= f10.Tracks.Length) return;
                var track = f10.Tracks[idx];
                var frames = track.PieceTrack?.Value?.Reference.Value?.Frames;
                var rot = Quaternion.Identity;
                var trans = Vector3.Zero;
                var scale = 1f;
                if (frames != null && frames.Length > 0)
                {
                    rot = frames[0].Rotation;
                    trans = frames[0].Shift;
                    scale = frames[0].Scale;
                }
                // Match GenerateAnimatedMeshes' order: scale first (in parent's frame), then
                // translate, then rotate, then chain into parent. Row-vector convention
                // (System.Numerics) applies these left-to-right when computing v * M, which
                // reproduces the classic-client "local scale → local translate → local
                // rotate → parent" chain.
                var mat = parent;
                if (scale != 1f) mat = Matrix4x4.CreateScale(scale) * mat;
                mat = Matrix4x4.CreateTranslation(trans) * mat;
                mat = Matrix4x4.CreateFromQuaternion(rot) * mat;
                boneMats[idx] = mat;
                foreach (var ch in track.Children) Walk((uint)ch, mat);
            }
            Walk(0, Matrix4x4.Identity);

            for (var mi = 0; mi < f10.Meshes.Length; mi++)
            {
                var f36 = f10.Meshes[mi]?.Value?.Reference.Value;
                if (f36 == null || f36.TextureListReference.Value == null) continue;

                var piece = new MeshPiece(f36);

                // Bone assignment has two paths in classic Trilogy WLDs:
                //
                //   1. VertBones populated → per-range weighted like character models. Each
                //      (count, boneIdx) binds a contiguous vertex range to one bone. We use
                //      LANTERN's formula `bone_matrix * raw_vertex + center` — the parser
                //      baked `center` into `piece.Vertices` at read time, so we subtract it,
                //      apply the bone matrix, then add it back.
                //
                //   2. VertBones empty → the mesh is attached wholly to Tracks[mi]'s bone.
                //      Fragment10 built its Meshes list from `tracks.Select(x => x.Item4)`
                //      (see Read10), so Meshes[i] is Tracks[i].Mesh and the implied bone is
                //      bone i. Every Kunark tree/rock/pillar hits this path.
                //
                // For path 2 we deliberately DROP mesh.Center. Kunark tree trunks have a
                // large-negative Center.Z (e.g. TREE102 trunk Center Z = -39.3) that with
                // LANTERN's `bone*raw + center` plants the trunk 39 units underground and
                // matches nothing on the ground. Dropping the center gives Z = raw + bone
                // (trunk from 0 upward, branches lifted by their bone's Z translation) —
                // which is what the classic client actually renders. Data trumps the OBJ-
                // exporter formula: LANTERN's export writes centers back for tooling
                // compatibility, but in-game rendering does not.
                if (f36.VertBones.Length > 0)
                {
                    var offset = 0U;
                    foreach (var (count, boneIdx) in f36.VertBones)
                    {
                        if (!boneMats.TryGetValue(boneIdx, out var mat)) mat = Matrix4x4.Identity;
                        for (var j = 0U; j < count; j++)
                        {
                            var vi = (int)(offset + j);
                            var raw = piece.Vertices[vi] - f36.Center;
                            piece.Vertices[vi] = Vector3.Transform(raw, mat) + f36.Center;
                            piece.Normals[vi]  = Vector3.TransformNormal(piece.Normals[vi], mat);
                        }
                        offset += count;
                    }
                }
                else
                {
                    if (!boneMats.TryGetValue((uint)mi, out var mat)) mat = Matrix4x4.Identity;
                    for (var vi = 0; vi < piece.Vertices.Count; vi++)
                    {
                        var raw = piece.Vertices[vi] - f36.Center;
                        piece.Vertices[vi] = Vector3.Transform(raw, mat);
                        piece.Normals[vi]  = Vector3.TransformNormal(piece.Normals[vi], mat);
                    }
                }

                yield return piece;
            }
        }

        void CreateMeshAndSkin(Wld wld, OESChunk target, IEnumerable<MeshPiece> pieces)
        {
            var mesh = new Mesh();
            pieces.ForEach(mesh.Add);

            // Liquid region detection runs before Bake so it sees the original per-material
            // polygon groups (Bake dedupes materials by texture properties, which would fold
            // multiple named liquid regions using the same texture into one AABB).
            //
            // Emit onto zone AND object targets. Some zones place water inside an object
            // mesh (a "water pool" prop instanced across the zone), and skipping objects
            // meant the ocean visible in freporte's harbor was invisible to snap-to-water.
            // Object regions are stamped in the object's LOCAL space; a later pass in the
            // zone loop transforms them into world space for each OESInstance.
            foreach (var (name, kind, min, max) in mesh.DetectLiquidRegions())
            {
                WriteLine($"[Converter] Detected {KindLabel(kind)} region '{name}' " +
                          $"on {(target is OESZone ? "zone" : "object")} " +
                          $"min=({min.X:F1},{min.Y:F1},{min.Z:F1}) " +
                          $"max=({max.X:F1},{max.Y:F1},{max.Z:F1})");
                target.Add(new OESRegion(name, kind, min, max));
            }

            var baked = mesh.Bake();
            var skin = new OESSkin();
            target.Add(skin);
            foreach (var (vb, ib, collidable, texture) in baked)
            {
                if (texture.Flags == 0) continue; // TODO: Bake this in, but non-renderable. Collision mesh type?
                target.Add(new OESStaticMesh(collidable, ib, vb));
                var tf = texture.Flags;
                var masked = (tf & (2 | 8 | 16)) != 0;
                var transparent = (tf & (4 | 8)) != 0;
                if ((tf & 0xFFFF) == 0x14) // TODO: Remove hack. Fixes tiger head in Halas
                    masked = transparent = false;
                var isFire = texture.Filenames[0].ToLower() == "fire1.bmp";
                var mat = new OESMaterial(masked, transparent, isFire);
                if (isFire)
                    mat.Add(new OESEffect("fire"));
                else
                {
                    if (texture.Filenames.Count > 1)
                        mat.Add(new OESEffect("animated") { ["speed"] = texture.AnimSpeed });
                    texture.Filenames.ForEach(fn => mat.Add(new OESTexture(TextureMap[(wld.S3D.Filename, fn)])));
                }

                skin.Add(mat);
            }
        }

        List<string> FindFiles(string pattern) =>
            Directory.GetFiles(BasePath, pattern).Select(Path.GetFileName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        string Filename(string name) => Path.Join(BasePath, name);
        bool Exists(string name) => File.Exists(Filename(name));
    }
}

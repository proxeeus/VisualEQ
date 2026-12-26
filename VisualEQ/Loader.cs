using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using MoreLinq;
using VisualEQ.Common;
using VisualEQ.ConverterCore;
using VisualEQ.Engine;
using VisualEQ.Materials;
using VisualEQ.SpawnSystem;
using static System.Console;
using Mesh = VisualEQ.Engine.Mesh;

namespace VisualEQ
{
    internal class Loader
    {
        // Builds a zone from the client's files and uploads it. GL thread only.
        internal static void LoadZone(ClientAssets assets, string name, EngineCore engine)
        {
            var zone = assets.BuildZone(name);
            WriteLine($"Loading {zone.Name}");

            engine.Add(FromMeshes(FromSkin(zone.Find<OESSkin>().First(), assets), new[] { Matrix4x4.Identity }, zone.Find<OESStaticMesh>()));

            var objInstances = zone.Find<OESObject>().ToDictionary(x => x, x => new List<Matrix4x4>());
            zone.Find<OESInstance>().ForEach(inst =>
            {
                objInstances[inst.Object].Add(Matrix4x4.CreateScale(inst.Scale) * Matrix4x4.CreateFromQuaternion(inst.Rotation) * Matrix4x4.CreateTranslation(inst.Position));
            });
            foreach (var (obj, instances) in objInstances)
            {
                var model = FromMeshes(
                    FromSkin(obj.Find<OESSkin>().First(), assets),
                    instances.ToArray(),
                    obj.Find<OESStaticMesh>()
                );
                model.IsFoliage = IsFoliageName(obj.Name);
                engine.Add(model);
            }

            zone.Find<OESLight>().ForEach(light => engine.AddLight(light.Position, light.Radius, light.Attenuation, light.Color));

            // Liquid regions (water/lava/slime): boxes in DB space, for "Snap Z to water" in
            // the sidebar.
            var regionCount = 0;
            zone.Find<OESRegion>().ForEach(r =>
            {
                engine.AddRegion(r.Name, r.Kind, r.Min, r.Max);
                regionCount++;
            });
            if (regionCount > 0)
                WriteLine($"[Loader] Loaded {regionCount} region(s) for {zone.Name}");
        }

        // A model that things of the zone can share, such as doors. GL thread only. Null when there is
        // nothing to see.
        internal static PropModel LoadProp(ClientAssets assets, OESObject obj)
        {
            var meshes = obj.Find<OESStaticMesh>().ToList();
            var corners = meshes.SelectMany(m => m.IndexBuffer.Select(i =>
                new Vector3(m.VertexBuffer[(int)i * 8], m.VertexBuffer[(int)i * 8 + 1], m.VertexBuffer[(int)i * 8 + 2]))).ToArray();
            if (corners.Length == 0) return null;
            var model = new Model(isFixed: false);
            foreach (var mesh in FromMeshes(FromSkin(obj.Find<OESSkin>().First(), assets), new[] { Matrix4x4.Identity }, meshes).Meshes)
                model.Add(mesh);
            return new PropModel(model, corners);
        }

        // Classic-EQ vegetation ACTORDEFs follow "<theme><type><number>" naming:
        //   TREE102, PINETREE103, SWAMPTREE101, WARDPINE100         (classic/Faydark)
        //   JNTREE103, JNGRASS101, JNPLANT101, JNLOG104             (Kunark jungle)
        //   CMPLANT105B, DRGRASS101                                 (Kunark marsh/drylands)
        //
        // Substring-match the type tokens rather than an ever-growing prefix list —
        // new theme prefixes appear in every expansion and a curated list keeps
        // leaving zones out (trakanon/emeraldjungle were entirely missed by the
        // initial TREE*/PINE*/BUSH* set). Tokens are chosen so the false-positive
        // surface is essentially zero on classic EQ object names: no in-game object
        // contains "TREE"/"PINE"/"PALM"/"BUSH"/"GRASS"/"PLANT" that isn't
        // actually vegetation. LOG is deliberately excluded (JNLOG is minor and
        // "log" could match unrelated names like "DIALOG" in future data).
        //
        // Rocks/pillars/props/tents stay visible: WARROCK, STALAG, KUPEDAST,
        // CAMPFIRE, TENT, TABLE, CHAIR, BARREL, BALLISTAE, none of which contain
        // any of the vegetation tokens.
        static readonly string[] FoliageTokens =
        {
            "TREE", "PINE", "PALM", "BUSH", "GRASS", "PLANT",
        };
        static bool IsFoliageName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var token in FoliageTokens)
                if (name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        static Model FromMeshes(IReadOnlyList<Material> mats, Matrix4x4[] instances, IEnumerable<OESStaticMesh> meshes)
        {
            IEnumerable<float> TransformBuffer(IReadOnlyList<float> buffer, Matrix4x4 mat)
            {
                if (mat == Matrix4x4.Identity)
                {
                    foreach (var elem in buffer)
                        yield return elem;
                    yield break;
                }
                // Hoist the Invert call outside Debug.Assert — Assert is stripped in Release
                // (Conditional("DEBUG")), which would also strip the Invert call and leave imat
                // unassigned by the time it's read below. Fails Release compilation with CS0165.
                var inverted = Matrix4x4.Invert(mat, out var imat);
                Debug.Assert(inverted);
                for (var i = 0; i < buffer.Count; i += 8)
                {
                    var vert = Vector3.Transform(new Vector3(buffer[i + 0], buffer[i + 1], buffer[i + 2]), mat);
                    var normal = Vector3.Transform(new Vector3(buffer[i + 3], buffer[i + 4], buffer[i + 5]), imat);
                    yield return vert.X;
                    yield return vert.Y;
                    yield return vert.Z;
                    yield return normal.X;
                    yield return normal.Y;
                    yield return normal.Z;
                    yield return buffer[i + 6];
                    yield return buffer[i + 7];
                }
            }

            var model = new Model();
            meshes.ForEach((sm, i) => model.Add(new Mesh(
                mats[i],
                instances.AsParallel().Select(instance => TransformBuffer(sm.VertexBuffer, instance)).AsSequential().SelectMany(x => x).ToArray(),
                instances.Select((_, j) => sm.IndexBuffer.Select(v => (uint)(v + j * sm.VertexBuffer.Count / 8))).SelectMany(x => x).ToArray(),
                sm.Collidable)));
            return model;
        }

        // Shared mesh geometry (VAOs + VBOs + index buffer). Every AniModel variant that differs
        // only in material re-uses these — freporte's 24 human-male (texture, helm, face) combos
        // share 13 of them. Cache is session-lifetime; GL resources aren't freed until app exit.
        // MUST be accessed from the GL thread.
        static readonly Dictionary<(ClientAssets Assets, string Archive, string Name, bool Seated, int Mesh), MeshGeometry> _meshGeometryCache
            = new Dictionary<(ClientAssets, string, string, bool, int), MeshGeometry>();

        // Shared textures. Every FromSkin call routes through here so the same picture uploads to
        // GL once per session, not once per zone visit and once per (texture, helm, face) combo.
        // Session-lifetime; MUST be accessed from the GL thread.
        static readonly Dictionary<(ClientAssets Assets, string Name), Texture> _textureCache
            = new Dictionary<(ClientAssets, string), Texture>();

        // All character/zone texture creation goes through here.
        static Texture GetOrUploadTexture(ClientAssets assets, string name)
        {
            if (!_textureCache.TryGetValue((assets, name), out var texture))
                _textureCache[(assets, name)] = texture = new Texture(assets.Textures.Load(name), false);
            return texture;
        }

        // Shutdown drop. Called from Controller.Shutdown before Process.Kill so the OS
        // reclaim path doesn't have to walk these dictionaries. Deliberately does NOT
        // call GL.Delete* on the cached buffers/textures — Parallels/ARM64 GL emulation
        // makes each GL.Delete call expensive, and TerminateProcess reclaims the GL
        // context (and everything behind it) instantly regardless.
        internal static void ClearAllCaches()
        {
            _meshGeometryCache.Clear();
            _textureCache.Clear();
        }

        // Loads a character model with one animation: standing idle, or sitting when `seated` and
        // the model can sit. GL thread only.
        //
        // `look` picks the armor, robe, helmet and face. What the client's files don't have stays as
        // it is on the bare model, like in the client.
        internal static AniModel LoadCharacter(ClientAssets assets, string archive, string name, bool seated = false, NpcLook look = default)
        {
            var model = assets.GetCharacter(archive, name, seated)
                ?? throw new InvalidDataException($"'{name}' in {archive} is damaged");
            var oams = model.Find<OESAnimatedMesh>().ToList();

            // One set with a buffer per mesh, or none: then each mesh holds its own bind pose.
            var animation = model.Find<OESAnimationSet>().FirstOrDefault();
            var buffers = animation?.Find<OESAnimationBuffer>().ToList()
                ?? oams.Select(oam => oam.Find<OESAnimationBuffer>().First()).ToList();
            var animodel = new AniModel(animation?.Name ?? "");

            // Helmet mesh group tags from the converter. Rule per LANTERN's
            // SkeletonImporter + NonPlayableVariantHandler:
            //   Group 0 → always render (base body, unrecognised sub-meshes)
            //   Group 1 → base head + hair
            //   Group N ≥ 2 → helmet variant N - 1
            //
            // If any secondary helmet group matches look.Helm, render that
            // secondary and hide the base head (LANTERN's HandleMainMeshes hides
            // the last main mesh when a helmet is active). Otherwise fall back to
            // rendering the base head — races whose helmet variants aren't in
            // this OES yet (e.g. FPM whose FPMHE01 is an orphan Fragment36
            // outside f10.Meshes) still show a head for helmTexture > 0.
            var mgrp = model.Find<OESMeshGroups>().FirstOrDefault();
            var groups = mgrp?.Groups ?? System.Array.Empty<uint>();
            var wantedHelmetGroup = (uint)(look.Helm + 1); // helm 1 → group 2
            var hasHelmetForRequest = look.Helm > 0 && groups.Any(g => g == wantedHelmetGroup);
            // Only humans, erudites, high elves, dark elves, gnomes and iksar have a body in a robe.
            var robed = look.Robe > 0 && groups.Contains(OESMeshGroups.Robe);
            bool ShouldRender(int meshIdx)
            {
                switch (Group(meshIdx))
                {
                    case OESMeshGroups.Body: return !robed;
                    case OESMeshGroups.Robe: return robed;
                    case OESMeshGroups.Always: return true;
                    case OESMeshGroups.Head: return !hasHelmetForRequest; // unless a helmet replaces it
                    default: return Group(meshIdx) == wantedHelmetGroup;
                }
            }
            uint Group(int meshIdx) => meshIdx < groups.Length ? groups[meshIdx] : OESMeshGroups.Body;
            bool IsHelmet(int meshIdx) => Group(meshIdx) > OESMeshGroups.Head && Group(meshIdx) < OESMeshGroups.Robe;

            var skin = model.Find<OESSkin>().First().Find<OESMaterial>().ToList();
            var byName = new Dictionary<string, OESMaterial>(StringComparer.OrdinalIgnoreCase);
            foreach (var mat in skin)
                if (NameOf(mat) is string materialName && !byName.ContainsKey(materialName)) byName[materialName] = mat;

            Material MaterialFor(int meshIdx) => ToMaterial(Dress(skin[meshIdx], byName, name, look, robed), assets);

            // Bounds of the first frame. The bind pose would give the wrong Z for dragons — their
            // bind has legs way down (MinZ ≈ -7) but P01 tucks the body up (MinZ ≈ -3), so
            // foot-aligning to bind's MinZ leaves the rendered mesh floating above ground.
            // Helmets don't count: they don't affect ground contact.
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            oams.ForEach((oam, i) =>
            {
                if (!ShouldRender(i)) return;
                var geomKey = (assets, archive, name, seated, i);
                if (!_meshGeometryCache.TryGetValue(geomKey, out var geom))
                    _meshGeometryCache[geomKey] = geom = new MeshGeometry(
                        oam.IndexBuffer.ToArray(),
                        new[] { (animodel.Animation, animation?.Speed ?? 1f, buffers[i].VertexBuffers) });
                if (!IsHelmet(i))
                {
                    var buf = buffers[i].VertexBuffers[0];
                    for (int v = 0; v < buf.Count; v += 8)
                    {
                        var x = buf[v];
                        var y = buf[v + 1];
                        var z = buf[v + 2];
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                        if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                    }
                }
                animodel.Add(new AnimatedMesh(MaterialFor(i), geom));
            });
            if (minZ < float.MaxValue)
            {
                animodel.AuthoredMinX = minX; animodel.AuthoredMaxX = maxX;
                animodel.AuthoredMinY = minY; animodel.AuthoredMaxY = maxY;
                animodel.AuthoredMinZ = minZ; animodel.AuthoredMaxZ = maxZ;
            }

            return animodel;
        }

        static string NameOf(OESMaterial material) => material.Find<OESMaterialName>().FirstOrDefault()?.Name;

        // The parts of the body that armor covers (0x40798e). Not HE: a player race's head changes
        // with the helmet and the face only.
        static readonly string[] ArmorParts = { "CH", "UA", "FA", "HN", "LG", "FT" };

        // The material the client puts in the place of `original` when a spawn is dressed, or
        // `original` itself when its files don't have that one. A name has 9 characters:
        //   DAM CH 19 01 = model, part of the body, armor number, piece of that part
        // On the head, the third digit is the face: HUMHE0031 is face 3.
        static OESMaterial Dress(OESMaterial original, IReadOnlyDictionary<string, OESMaterial> byName, string model, NpcLook look, bool robed)
        {
            var name = NameOf(original);
            OESMaterial Named(string wanted) => byName.TryGetValue(wanted, out var found) ? found : null;

            // Robes: CLK0401 is piece 1 of robe 4, and CLKERM06 a piece 6 (0x406c37).
            if (robed && name != null && name.Length >= 7 && name.StartsWith("CLK", StringComparison.OrdinalIgnoreCase))
                return Named($"CLK{look.Robe:00}{name.Substring(name.Length - 2)}") ?? original;

            if (name == null || name.Length != 9 || !name.StartsWith(model, StringComparison.OrdinalIgnoreCase)) return original;
            var part = name.Substring(3, 2).ToUpperInvariant();
            var piece = name.Substring(7, 2);

            // 0x406edc
            if (part == "HE" && look.Face > 0 && name.Substring(5, 2) == "00" && (piece == "01" || piece == "02")
                && Named($"{name.Substring(0, 5)}00{look.Face}{piece[1]}") is OESMaterial face)
                return face;

            if (look.Armor > 0 && (!look.WearsArmor || ArmorParts.Contains(part)))
                return Named($"{name.Substring(0, 5)}{look.Armor:00}{piece}") ?? original;
            return original;
        }

        static List<Material> FromSkin(OESSkin skin, ClientAssets assets) =>
            skin.Find<OESMaterial>().Select(mat => ToMaterial(mat, assets)).ToList();

        static Material ToMaterial(OESMaterial mat, ClientAssets assets)
        {
            var effect = mat.Find<OESEffect>().FirstOrDefault();
            effect = effect ?? new OESEffect("default");

            var textures = mat.Find<OESTexture>().Select(x => GetOrUploadTexture(assets, x.Filename)).ToArray();

            switch (effect.Name)
            {
                case "default":
                case "animated":
                    var aniSpeed = effect.Name == "animated" ? (uint)effect["speed"] / 1000f : 0;
                    if (mat.Transparent)
                        return mat.AlphaMask
                            ? (Material)new ForwardDiffuseMaskedMaterial(textures, aniSpeed)
                            : new ForwardDiffuseMaterial(textures, aniSpeed);
                    else
                        return mat.AlphaMask
                            ? (Material)new DeferredDiffuseMaskedMaterial(textures, aniSpeed)
                            : new DeferredDiffuseMaterial(textures, aniSpeed);
                case "blended":
                case "added":
                    return new BlendedMaterial(textures[0], effect.Name == "added", effect.Get<float>("opacity"));
                case "diffuse+normal":
                    return new DeferredDiffuseNormalMaterial(textures);
                case "fire":
                    return new FireMaterial();
                default:
                    throw new NotImplementedException($"Unknown OESEffect name: {effect.Name}");
            }
        }
    }
}

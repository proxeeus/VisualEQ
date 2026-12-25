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
        // Before this cache, zone swaps orphaned a wave of textures on the GPU: their finalizers
        // run without a current GL context and can't delete them.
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
        // `textureIndex` (npc.Texture): armor tier — chars 5-6 of the material name.
        // `helmTextureIndex` (npc.HelmTexture): helmet variant — selects which HE-region
        //   Fragment36 mesh renders. Uses the OESMeshGroups chunk emitted by the converter.
        // `faceIndex` (npc.Face): face variant — char 7 of the material name (HUMHE0001 →
        //   HUMHE0011 for face 1).
        //
        // Missing variants fall back silently to the base texture so races that don't ship the
        // requested combo just render their default look.
        internal static AniModel LoadCharacter(ClientAssets assets, string archive, string name, bool seated = false, int textureIndex = 0, int helmTextureIndex = 0, int faceIndex = 0)
        {
            var model = assets.GetCharacter(archive, name, seated)
                ?? throw new InvalidDataException($"'{name}' in {archive} is damaged");
            var oams = model.Find<OESAnimatedMesh>().ToList();
            var materials = FromSkin(model.Find<OESSkin>().First(), assets, textureIndex, faceIndex, oams.Count);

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
            // If any secondary helmet group matches helmTextureIndex, render that
            // secondary and hide the base head (LANTERN's HandleMainMeshes hides
            // the last main mesh when a helmet is active). Otherwise fall back to
            // rendering the base head — races whose helmet variants aren't in
            // this OES yet (e.g. FPM whose FPMHE01 is an orphan Fragment36
            // outside f10.Meshes) still show a head for helmTexture > 0.
            var mgrp = model.Find<OESMeshGroups>().FirstOrDefault();
            var groups = mgrp?.Groups ?? System.Array.Empty<uint>();
            var wantedHelmetGroup = (uint)(helmTextureIndex + 1); // helmTexture=1 → group 2
            var hasHelmetForRequest = helmTextureIndex > 0 && groups.Any(g => g == wantedHelmetGroup);
            bool ShouldRender(int meshIdx)
            {
                var g = meshIdx < groups.Length ? groups[meshIdx] : 0u;
                if (g == 0) return true;
                if (g == 1) return !hasHelmetForRequest; // base head unless a helmet replaces it
                return g == wantedHelmetGroup;
            }

            // Bounds of the first frame. The bind pose would give the wrong Z for dragons — their
            // bind has legs way down (MinZ ≈ -7) but P01 tucks the body up (MinZ ≈ -3), so
            // foot-aligning to bind's MinZ leaves the rendered mesh floating above ground.
            // Group 0 (always render) + group 1 (base head) only. Skip helmet
            // variants (group ≥ 2) — they don't affect ground contact.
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
                var g = i < groups.Length ? groups[i] : 0u;
                if (g == 0 || g == 1)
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
                animodel.Add(new AnimatedMesh(materials[i], geom));
            });
            if (minZ < float.MaxValue)
            {
                animodel.AuthoredMinX = minX; animodel.AuthoredMaxX = maxX;
                animodel.AuthoredMinY = minY; animodel.AuthoredMaxY = maxY;
                animodel.AuthoredMinZ = minZ; animodel.AuthoredMaxZ = maxZ;
            }

            return animodel;
        }

        // Parses a chr texture filename per LANTERN's MaterialList.ParseCharacterSkin
        // (LanternExtractor/EQ/Wld/Fragments/MaterialList.cs:122). The classic EQ base
        // material name is exactly 9 characters:
        //   chars 0-2 : race code   ("FPM", "HUM", "DAM")
        //   chars 3-4 : body region ("CH", "LG", "HE", "FT", "UA", "HN", "FA")
        //   chars 5-6 : SKIN VARIANT (00 = default cloth, 01 = leather, 02 = chain, ...)
        //   chars 7-8 : region sub-part (01, 02, 03 — different mesh pieces of same body region)
        //
        // Slot key groups meshes that share a texture slot across variants:
        //   race + region + sub-part → e.g. "FPMCH01" (Freeport chest sub-part 01)
        // Alt skin swap looks for the same slot at a DIFFERENT variant, so
        //   FPMCH0001 (variant 00, slot FPMCH01) can be swapped with FPMCH0101
        //   (variant 01, slot FPMCH01) but NOT with FPMCH0002 (variant 00, slot FPMCH02).
        //
        // The previous bug: parsed the last 4 digits as "variant" and swapped
        // FPMCH0001 with FPMCH0002 — different sub-parts of the same variant, so the
        // swap put the wrong mesh piece's texture on the wrong geometry (garbled UVs).
        static (string SlotKey, int Variant) ParseTextureFilename(string filename)
        {
            var nameNoExt = Path.GetFileNameWithoutExtension(filename);
            var baseName = nameNoExt;
            var dash = baseName.IndexOf('-');
            if (dash > 0) baseName = baseName.Substring(0, dash);
            if (baseName.Length != 9) return (null, 0);
            var race    = baseName.Substring(0, 3);
            var region  = baseName.Substring(3, 2);
            var variant = baseName.Substring(5, 2);
            var subpart = baseName.Substring(7, 2);
            if (!int.TryParse(variant, out var v)) return (null, 0);
            return (race + region + subpart, v);
        }

        // `materialsToBuild` caps how many Material objects (with GL texture uploads)
        // are actually built. Character skins carry many extra OESMaterials the
        // converter emits for variant/face lookup — we don't want to allocate GL
        // textures for those. -1 = build every material (used by zone/object skins).
        static List<Material> FromSkin(OESSkin skin, ClientAssets assets, int textureIndex = 0, int faceIndex = 0, int materialsToBuild = -1)
        {
            // Build 9-char basename → texture name lookup. All alt materials the
            // converter extracted (skin variants + face variants) show up here. Look-up
            // is by exact combined-transform basename computed per original.
            Dictionary<string, string> byBaseName = null;
            if (textureIndex > 0 || faceIndex > 0)
            {
                byBaseName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in skin.Find<OESMaterial>())
                {
                    foreach (var t in m.Find<OESTexture>())
                    {
                        var fn = Path.GetFileNameWithoutExtension(t.Filename);
                        var dash = fn.IndexOf('-');
                        if (dash > 0) fn = fn.Substring(0, dash);
                        if (fn.Length != 9) continue;
                        if (!byBaseName.ContainsKey(fn)) byBaseName[fn] = t.Filename;
                    }
                }
            }

            // For an original texture "HUMHE0001" applies both transforms per LANTERN:
            //   armor tier (npc.Texture): replace chars 5-6 with textureIndex.ToString("00")
            //   face      (npc.Face):    replace char 7 with faceIndex.ToString()[0]
            // Falls back progressively to just skin, just face, or the original if the
            // combined variant isn't there.
            string PickVariantFilename(string original)
            {
                if (byBaseName == null) return original;
                var origBase = Path.GetFileNameWithoutExtension(original);
                var dash = origBase.IndexOf('-');
                if (dash > 0) origBase = origBase.Substring(0, dash);
                if (origBase.Length != 9) return original;
                var race         = origBase.Substring(0, 3);
                var region       = origBase.Substring(3, 2);
                var origVariant  = origBase.Substring(5, 2);
                var origSubPart  = origBase.Substring(7, 2); // e.g. "01"
                var origSubTens  = origSubPart[0];
                var origSubOnes  = origSubPart[1];

                var newVariant = textureIndex > 0 ? textureIndex.ToString("00") : origVariant;
                var newSubTens = faceIndex > 0 ? faceIndex.ToString()[0] : origSubTens;

                string TryName(string variant, char subTens)
                {
                    var candidate = race + region + variant + subTens + origSubOnes;
                    return byBaseName.TryGetValue(candidate, out var full) ? full : null;
                }

                // Combined skin+face first, then just skin, then just face, then original.
                return TryName(newVariant,  newSubTens)
                    ?? TryName(newVariant,  origSubTens)
                    ?? TryName(origVariant, newSubTens)
                    ?? original;
            }

            var allMats = skin.Find<OESMaterial>().ToList();
            var effectiveCount = materialsToBuild < 0 ? allMats.Count : System.Math.Min(materialsToBuild, allMats.Count);
            return allMats.Take(effectiveCount).Select(mat =>
            {
                var effect = mat.Find<OESEffect>().FirstOrDefault();
                effect = effect ?? new OESEffect("default");

                var textures = mat.Find<OESTexture>().Select(x =>
                {
                    var loadFilename = PickVariantFilename(x.Filename);
                    return GetOrUploadTexture(assets, loadFilename);
                }).ToArray();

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
                    case "diffuse+normal":
                        return new DeferredDiffuseNormalMaterial(textures);
                    case "fire":
                        return new FireMaterial();
                    default:
                        throw new NotImplementedException($"Unknown OESEffect name: {effect.Name}");
                }
            }).ToList();
        }
    }
}

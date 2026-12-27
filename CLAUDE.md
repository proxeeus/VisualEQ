# CLAUDE.md — VisualEQ

Living reference for future Claude sessions in this repo. Update when architecture, invariants, or build/run commands change.

## 1. What this project is

VisualEQ is a **3D editor for EQEmu server data**. It renders a zone straight from the EverQuest client's files in real time and overlays the server's `spawn2` data as manipulable NPC models. It is a full spawn editor today (NPCs, loot, path grids, zone lines). **The end goal: replace peqphpeditor and be the one content editor for the Trilogy stack.** Read [UI-PRINCIPLES.md](UI-PRINCIPLES.md) before touching anything on screen. Successor in spirit to Daeken's original VisualEQ viewer.

## 2. Solution layout

Root `VisualEQ.sln` — 12 projects, all `net10.0`, `Any CPU`.

| Project | Role |
|---|---|
| `VisualEQ/` | App entry point (`App.cs`), `Controller`, `Loader`, `Settings/`, `SpawnSystem/`, `Views/` |
| `Engine/` | OpenGL rendering (`EngineCore` : `GameWindow`), forward + deferred pathways, camera, models, animation, mouse-picking (`ModelSelector`) |
| `Database/` (assembly `VisualEQ.Database`) | Dapper + MySqlConnector layer: `Configuration/`, `Models/`, `Repositories/`, `Constants/SqlQueries.cs`, `ViewModels/`, `Exceptions/` |
| `Common/` | `OESFile` chunked binary format (root/mat/fx/tex/zone/char/obj/inst/lit/skin/mesh/aset/amsh/abuf) + Extensions |
| `NsimGui/` | Declarative wrapper over ImGui.NET 0.4.6 (`Window`, `Text`, `HBox`, `Size`, ...); backing renderer in `Engine/GuiRenderer.cs` |
| `CollisionManager/` | Octree + triangle collision used for camera physics and drag-to-surface sticking |
| `ConverterCore/` | Reads the client: `ClientAssets` (zones, characters, which archive has which model), `Converter` (WLD → `OESZone` / `OESCharacter` in memory), `ClientTextures`. Nothing is written to disk |
| `ConverterApp/` | CLI: writes the same data to `<name>_oes.zip`, for `ModelLister` / `OesDumper` and for comparing converter changes. The app doesn't use these zips |
| `LegacyFileReader/` | Raw EQ format readers (S3D, WLD, Zon, TerMod). `Wld` indexes a file's fragments and parses each one when it is first asked for; `S3D` keeps only the directory in memory |
| `ImageLib/` | PNG/BMP/DDS decoders for the client's textures |
| `ModelLister/` | CLI: dump character models + animations from a `_chr_oes.zip` |
| `OesDumper/` | CLI: dump OES chunk tree for debugging |
| `Zlib.Portable/` | Vendored zlib |

Global settings:
- `Directory.Build.props` pins `LangVersion=7.3` and the StyleCop ruleset (`VisualEQ.ruleset`, `stylecop.json`).
- `VisualEQ/VisualEQ.csproj` has a `CopyNativeLibs` target that copies `runtimes/win-x64/native/cimgui.dll` next to `VisualEQ.dll` after build. **Do not remove this** — see §4.

## 3. Runtime data flow

```
App.Main(zoneName, [modelName|--list-models])
  └─ SettingsManager.Load()                          → %APPDATA%\VisualEQ\settings.json → AppSettings
  └─ new Controller(settings)                        → creates EngineCore, MySqlConnectionFactory (if DB configured)
  └─ Controller.LoadZone(zoneName)                   → Loader.LoadZone(Assets, zoneName)
                                                       ClientAssets.BuildZone → OESZone in memory; adds static geometry + object instances + lights to Engine
  └─ Controller.LoadDefaultCharacterForZone(zoneName) → the ORC placeholder → LastModelLoaded
  └─ Controller.LoadZoneSpawnsSync(zoneName)         → SpawnRepository.GetZoneSpawnsFullAsync → SpawnManager.LoadFromRecords
                                                       → per-record: RaceModelMapper → cache/load AniModel → AniModelInstance → engine.Add
  └─ Views (StatusView, ModelEditorView, DatabaseConnectionView, TeleportView) added to controller
  └─ Controller.Start() → EngineCore.Start()         → builds collision octree from IsFixed+IsCollidable meshes, then GameWindow.Run()
```

Runtime loop (per frame):
- `OnUpdateFrame` reads keyboard/mouse for camera movement — **suppressed when `Gui.KeyboardWanted` is true** so typing in text fields doesn't drive the camera.
- `OnRenderFrame` runs deferred pass (if enabled, key `L`) then forward pass. Back-face culling is **enabled** for the deferred/opaque draw and disabled for the forward (transparent) draw — see §7. F9 toggles culling globally for regression testing.
- Mouse input: right-drag rotates camera (hides cursor); left-click without GUI hits `ModelSelector.TrySelect` → drag with plane-projection + surface sticking via `CollisionHelper`; mouse-wheel while dragging adjusts drag-plane depth.

## 4. Build & run

**Physical environment: Apple M2 Mac → Parallels → Windows 11 ARM64.** Two dotnet installs are expected on the Windows side:
- `C:\Program Files\dotnet\dotnet.exe` — ARM64 SDK + runtime. Used for **building** and for the converter/lister CLIs.
- `C:\Program Files\dotnet\x64\dotnet.exe` — x64 **runtime only** (no SDK). Used for **running** `VisualEQ.dll` because `cimgui.dll` is x64-native and won't load into an ARM64 process.

Do **not** try to switch to `dotnet run` for the main app; it will pick the ARM64 runtime and crash on `cimgui.dll`. Always launch the built DLL through the x64 runtime with `dotnet exec`. The scripts in `dev/` already do this — extend them if the launch pattern changes.

Build everything: `dotnet build` at the repo root.

Run: `.\dev\visualeq.bat` (opens the in-app main menu — zone browser, settings). Legacy CLI: `.\dev\load_zone.bat` or `.\dev\load_zone.bat "C:\Program Files (x86)\EverQuest" gfaydark` skips the menu and loads a zone directly. Both invoke `"%DOTNET_X64%" exec "bin\Debug\net10.0\VisualEQ.dll" [<zone>]` inside `VisualEQ/`. Each dev script starts with `cd /d "%~dp0.."` so their internal relative paths keep resolving.

The main menu lists every zone of the EQ install and edits settings (EQ install path, DB). Once a zone is loaded, **F10** clears the scene and returns to the menu so you can swap zones without restarting.

List the models a zone can show, and which archive each comes from: `VisualEQ.exe <zone> --list-models`. (`.\dev\list_models.bat` reads zips written by `ConverterApp`.)

**Client files:** `Controller.Assets` (a `ClientAssets`) reads everything from `AppSettings.EqInstallPath`; saving another path in the menu replaces it (`Controller.OpenClient`). Zones take 0.3-1.5 s to build, a character a few ms. `ClientAssets` has no GL calls and is thread-safe; it starts indexing the model names of all `*_chr*.s3d` in the background at startup (~1 s). There is no decoded copy to keep in step any more: a converter change shows at the next start.

`eq_config.txt` stored the EQ install path for the pre-menu bat workflow. The in-app menu writes to `AppSettings.EqInstallPath` (`%APPDATA%\VisualEQ\settings.json`) instead — `eq_config.txt` still exists for `dev\load_zone.bat` compatibility.

**macOS (native):** eqemu-docker's `./eqctl visualeq` publishes this repo for `osx-arm64` / `osx-x64`, puts it in an `.app` and opens it. OpenGL 4.1 runs on the Mac's GPU.
- OpenTK 1.x's macOS window code crashes on .NET Core, so [Engine/MacGameWindow.cs](Engine/MacGameWindow.cs) replaces `GameWindow` and `KeyboardKeyEventArgs` with GLFW versions and fills OpenTK's GL function table by reflection. It is compiled only when `VISUALEQ_MAC` is defined (`VisualEQMac` in `Directory.Build.props`; automatic on a Mac, `-p:VisualEQMac=true` when cross-publishing). Only the members `EngineCore` uses exist there: add new ones when you need them.
- Don't use OpenTK types that start its platform layer (`DisplayDevice`, `GraphicsContext`, `GraphicsMode`, `Mouse`, `Keyboard`) outside `#if !VISUALEQ_MAC`. Enums and the GL class are fine.
- `Width`/`Height` and mouse positions are in points. Use `FramebufferWidth`/`FramebufferHeight` for `GL.Viewport`, `GL.Scissor` and framebuffers (2x on Retina, the same on Windows).
- `cimgui` 1.53 for Apple silicon is built from source by eqemu-docker's `docker/visualeq/mac-app.sh`.

**Linux / Docker:** the [eqemu-docker](https://github.com/proxeeus/eqemu-docker) setup compiles this repo for Linux and streams the window to a browser (Xvnc + noVNC, Mesa software OpenGL). Differences from Windows, all outside this repo except the last one:
- `cimgui` 1.53 is built from source there, because ImGui.NET 0.4.6 has no linux-arm64 library. A change of ImGui.NET version needs the same change in eqemu-docker's `docker/visualeq/Dockerfile`.
- The `user32.dll` / `shell32.dll` calls fail and are caught. Keep any new Win32 call inside a try/catch.
- `EngineCore` reads `VISUALEQ_REMOTE_DISPLAY=1` (mouse-look from window events, short clicks and key taps held for one frame) and `VISUALEQ_MAX_FPS`. Neither is set on Windows.

**Building a release zip:** `./publish-release.ps1 -Version <version>` at repo root produces `release/VisualEQ-<version>-win-x64.zip` — a self-contained portable Windows build (no .NET install needed on the user side). CI runs the same script on `v*` tag push via [.github/workflows/release.yml](.github/workflows/release.yml) and uploads the zip to a GitHub Release. `cimgui.dll` is force-copied next to the exe on Publish via the `CopyNativeLibsOnPublish` MSBuild target ([VisualEQ.csproj](VisualEQ/VisualEQ.csproj)) — do not remove.

Database credentials: **not** committed. `database.config.template.json` is a template — the app actually reads/writes `%APPDATA%\VisualEQ\settings.json` via `SettingsManager`. Users configure DB through the `DatabaseConnectionView` window.

## 5. Rendering engine (Engine/)

- OpenGL **4.1 forward-compatible core** (see `EngineCore` ctor). On Parallels this reports "4.1 Metal - 89.4" / "Parallels using Apple M2 Pro (Compat)".
- Dual pathway: `DeferredPathway.cs` for the G-buffer + light pass, forward pass runs unconditionally after (for transparent + always). Toggle deferred with `L`.
- `Model` — static geometry, may or may not be collidable/fixed. `AniModel` — animated character mesh; `AniModelInstance` wraps one instance with position/rotation/**scale**/animation name.
- `AnimatedMesh` = `Material` + reference to a shared `MeshGeometry`. `MeshGeometry` (index buffer + one vertex buffer and one VAO per animation; frames are picked with `DrawElementsBaseVertex`) is cached in `Loader._meshGeometryCache` keyed by `(client, archive, model code, seated, mesh index)` and shared across every AniModel variant that differs only in material (texture / helm / face). Before this split, each `(code, texture, helm, face)` combo allocated its own 13 VAOs; freporte-with-humans stopped scaling around 24 combos.
- **Animation resolution** (`AnimationPlan` in `ConverterCore/CharacterArchive.cs`, from the decompiled client's `0x48ed8d` / `0x4b45cb`): each `AniModel` holds one animation.
  - Standing: `P01`, looped. Models without it hold the first frame of the first of P02 / P03 / L01 / L02 / L03 / O01 / STA / POS, or the bind pose (`""`).
  - `spawn2.animation = 1` (sitting): `P07`, looped; without one, the last frame of `P02`. Skeletons (`SKE`) are the client's exception: the first frame of `P02`, a heap of bones.
  - Frame time comes from the track (`Fragment13.MaybeSpeed`, ms; default 100). `AniModelInstance.AnimationOffset` keeps spawns out of step.
- **LANTERN animation sources**: races whose own tracks are bind-pose-only inherit anim frames from a "donor" model per `Converter.AnimationSources` (mirrors `LanternExtractor/ClientData/animationsources.txt`). HAM inherits ELM, GNM inherits DWM, TRM inherits OGF, etc. Resolved in `Converter` — the rest of the app doesn't need the map.
- Materials in `Engine/Materials/` map to `OESEffect.Name`: `default`, `animated`, `diffuse+normal`, `fire`. Alpha-masked and transparent variants live in `ForwardDiffuseMasked` / `DeferredDiffuseMasked`.
- `Globals` static: `Camera` (`FpsCamera`), `Collider`, `PhysicsEnabled`, `FrameTime`, `ProjectionMat`, plus `vec2`/`vec3` helpers.

## 6. Spawn system (VisualEQ/SpawnSystem/)

Design: `SpawnPoint` **wraps** `AniModelInstance` — the engine renders raw `AniModelInstance`s, `SpawnManager` owns the DB↔scene mapping. `Controller._modelCache` is keyed by `"{code}#{NpcLook}#{seated}"`; each unique combo gets its own AniModel but they share `MeshGeometry` VAOs (§5).

- `SpawnManager.LoadFromRecords(records, engine, modelCache, availableModels, fallback)`:
  - Picks the highest-`Chance` `SpawnEntryWithNpc` per record as the "primary" NPC.
  - **Model resolution**: `RaceModelMapper.ResolveCandidates(race, gender)` → picks the first candidate present in `availableModels`. Races 1-213 follow the client's own table (`eqgame.exe` `0x4b156c`); see the comment in `RaceModelMapper` for the deliberate exceptions. If nothing resolves, falls back to `LastModelLoaded` (`fallback`) with `IsPlaceholder = true`.
  - **Positions** instances at `Vector3(record.Spawn.Y, record.Spawn.X, record.Spawn.Z)` — **note the X/Y swap**. See §8.
  - **Scale**: `NpcLook.Scale(race, size)` = `size × 0.2` for every race, like the client's SetHeight (`0x4bc9ba`). Playable models are all about 6 units tall, dwarves and gnomes included. Boats, dragons (49), wurms (158) and ghost dragons (196) have a fixed size in the client and ignore the column. Size 0 = the server's default height for the race.
  - **Texture / helm / face** go through `NpcLook` (which numbers the client uses) into `Loader.LoadCharacter` (see §11).
- `ClientAssets.ModelsFor(zoneName)` → model code → archive name:
  - The zone's `<zone>_chr` (and `<zone>2_chr`, which the client also loads) wins for anything it declares (freporte's `PRE` mesh doesn't get overridden by overthere's higher-anim `PRE` from the Bloated Belly skeleton family).
  - Then the `global*_chr` files, if the model is animated there; then any other zone, the one with the most animations and meshes first. The client would show nothing for those last ones; the editor borrows the model.
- `Controller.LoadZoneSpawnsSync`:
  - No-ops without a DB. Guards against double-loading.
  - After building spawn points it adds each `sp.Model` to `CharacterModels` so `ModelSelector` can pick it.
- Selection: `ModelSelector.OnSelectionChanged` → `SpawnManager.Select(instance)` → resolves back to a `SpawnPoint` and fires `SpawnSelected`.

## 7. Known gotchas & invariants

- **Back-face culling is ENABLED** for the deferred/opaque draw and disabled for the forward/transparent draw. Both mesh sources (converter + character path) emit CCW-front triangles. F9 toggles culling globally as a regression escape hatch. Character-mesh path (`GenerateAnimatedMeshes` / `GenerateStaticMesh`) explicitly swaps winding to CCW; zone-mesh path preserves Fragment36's original CCW. Do not change either winding-swap without also flipping this back off.
- **cimgui.dll must sit next to `VisualEQ.dll`.** The `CopyNativeLibs` MSBuild target handles this. If it stops copying, verify `runtimes/win-x64/native/cimgui.dll` exists under the build output.
- **ImGui.NET is pinned at 0.4.6.** Its `InputText` signature is byte-buffer-based (see `DatabaseConnectionView`), there is no `TextColored` overload we use, and the `Password` input flag breaks input on this version — do not add it.
- **OpenTK 1.x** — this is not modern OpenTK 4.x. Types like `GameWindow`, `Key`, `MouseButton` come from the legacy namespaces, and the update/render loop is virtual overrides, not `IApplicationLifecycle`.
- **OpenGL calls must run on the OpenTK thread** (`OnUpdateFrame`/`OnRenderFrame` and their callees). Do not touch GL from a `Task` continuation. This includes `Mesh` and `AnimatedMesh` construction — their ctors call `new Vao()` / `new Buffer<>(...)` which hit `GL.GenBuffer`/`GL.BufferData` immediately (see [Engine/Buffer.cs](Engine/Buffer.cs)). So any code path that reaches `Loader.LoadZone` or `Loader.LoadCharacter` must run on the GL thread. `Controller.LoadZoneFromMenu` and `LoadZoneSpawnsSync` are the correct entry points — they block the GL thread rather than awaiting, so the DB continuation never touches GL from ThreadPool (on macOS that is an instant crash). **Finalizers count too**: they run on their own thread, so `~Buffer` / `~Vao` / `~Texture` only hand their id to [Engine/GLTrash.cs](Engine/GLTrash.cs), and `OnRenderFrame` deletes it. A new class that owns a GL object does the same.
- **ImGui text input requires KeyMap + KeyPress wiring.** `EngineCore` maps the 19 `GuiKey` slots to OpenTK `Key` ints and forwards `KeyPress` characters. When `Gui.KeyboardWanted` is true, `EngineCore.OnKeyDown` and `OnUpdateFrame` skip camera/game input.
- **StyleCop is loaded via `Directory.Build.props`.** Warnings appear but do not fail the build.
- **Names.** Fragment names are compared exactly, `S3D` file names without regard to case. OES chunk types match by 4-char code (trimmed). Character model name comparisons use `OrdinalIgnoreCase` in the availability map — keep it that way.
- **`spawn2` schema variance.** This codebase targets a schema that has **no `enabled` column**; `SpawnViewModel.IsEnabled` is hardcoded `true`. `npc_types` has cosmetic columns (`hair*`/`beard*`/`eye*`) that vary across EQEmu forks — `GetNpcTypesBatch` intentionally selects only the columns needed for model/level/gender lookup.
- **Batch queries avoid N+1.** `GetZoneSpawnsFullAsync` runs 5 queries total regardless of spawn count: spawns, zoneid, spawnentries, npc_types, grid_entries.
- **LANTERN is the reference for client-side quirks.** When a race, mesh, or texture doesn't behave right at runtime and EQEmu server just forwards data unchanged, read LANTERN's `LanternExtractor/EQ/Wld/` — especially `Helpers/CharacterFixer.cs`, `Fragments/MaterialList.cs:ParseCharacterSkin` (chr material names are exactly 9 chars: race(3) + region(2) + variant(2) + subpart(2)), and `WldFileCharacters.FindAdditionalAnimationsAndMeshes`. Local copy at `~/Downloads/LANTERN/`.
- **Chr material names are 9 chars exactly.** Chars 5-6 = skin variant (npc.Texture); char 7 = face-tens digit (npc.Face); chars 3-4 + 7-8 = body-part slot. Do not parse "last 4 digits = variant" — that conflates sub-parts (LG01 vs LG02) with skin variants (LG01 vs LG0101).
- **Armor and face materials are unreferenced by the mesh's Fragment31.** `FPMCH0101`, `HUMHE0011` etc. are loose Fragment30s. The client finds them **by material name** in any loaded file (`0x406b0d`); the picture inside can have another name. Velious armor (17-23) is in `global17_amr.s3d` … `global23_amr.s3d`, for all races. `Converter.GenerateAnimatedMeshes` gathers them into the skin with an `OESMaterialName`, and `Loader.Dress` swaps them.
- **Helmet variant Fragment36s are unreferenced by `Fragment10.Meshes`.** LANTERN's `WldFileCharacters.FindAdditionalAnimationsAndMeshes` sweeps orphan Fragment36s named `{race}HE##_DMSPRITEDEF` (for ## > 00) and adds them as skeleton secondaries. `Converter.GenerateAnimatedMeshes` does the same and tags each helmet variant with a helmet group in the `OESMeshGroups` chunk (§12). A `{race}HE##` that the skeleton does list is no helmet but a part of the body (`PIFHE01`, `FAFHE01`: the wings) and is always drawn.
- **Texture names** made by `ClientTextures` are `{stem}-{archive}-{ext}`: unique per archive. The picture is decoded when it is uploaded, so unused armor and face variants cost nothing.
- **`ClientAssets` keeps the `global*` archives and their characters for the session** and drops the others in `ReleaseCharacters` when a zone is left. GL objects stay (`_meshGeometryCache`, `_textureCache`).
- **GL texture uploads are session-cached in `Loader._textureCache`** keyed by `(client, texture name)`. Every FromSkin call goes through `GetOrUploadTexture`; two Materials referencing the same texture share the same Texture, and zone-swap → re-visit doesn't re-upload. Never call `new Texture(...)` outside this path for character/zone skins — bypassing the cache uploads the same picture again per zone visit and per (texture, helm, face) combo. `FireMaterial` is the one exception (single hardcoded flame.png, guarded by its own `static Texture Texture`).

## 8. Coordinate systems

- EQ DB stores `spawn2.x = east/west`, `spawn2.y = north/south`, `spawn2.z = up`. The scene's `AniModelInstance.Position` expects the axes swapped: instances are created at `Vector3(Spawn.Y, Spawn.X, Spawn.Z)` (see `SpawnManager.LoadFromRecords`). When writing back (`UpdateSpawnLocationAsync`) the mapping must be reversed — anything reading `sp.Model.Position` and passing it straight to `UpdateSpawnLocationAsync` will produce swapped coords on save. Add the swap at the save boundary when implementing Phase 5.
- Camera is Z-up: `Camera.Position.Z = 1000` on `Home` key. `Camera.OnGround` gates jumping. `FpsCamera.CameraHeight` is added to eye position for ray-casting.

## 9. Database layer (Database/)

- `Dapper 2.0.35` + `MySqlConnector 2.3.7`. **No `MySql.Data`** — an older writeup may mention it; the current stack is MySqlConnector.
- `IDbConnectionFactory` → `MySqlConnectionFactory` (built from `DatabaseSettings`). `TestConnectionAsync()` returns `(bool, string)`. Repositories accept `IDbConnectionFactory` via `RepositoryBase`.
- `ISpawnRepository`: `GetZoneSpawnsAsync` (simple), `GetZoneSpawnsFullAsync` (full compound records), `GetSpawnByIdAsync`, `UpdateSpawnLocationAsync`.
- `SqlQueries` — every column that Dapper needs is aliased with `AS PascalCase` (e.g. `spawngroupID AS SpawnGroupId`) to make mapping deterministic across drivers.
- **Grid Health** (`VisualEQ/GridHealth/`, drawn by `Views/GridHealthSection.cs`) lists what is wrong and proposes a clean route per grid. `GridRoute` recovers the route behind a recorded grid, `QuestScripts` reads the zone's scripts from `Settings.QuestsPath`, `GridHealthAnalyzer` combines them, `GridCleaner` makes the new waypoints and `WallCheck` tests them on the collision mesh. No GL or DB in there; it runs on a background thread over a snapshot. A grid counts as thinnable only if the cleaner can really drop waypoints, so the analyzer needs the same wall test. A walk too short to repeat its route is still rebuilt (`FewLaps`) when that leaves at most 75% of what thinning would; it always needs a look. `RouteFixer` takes an NPC off stretches without a way, by leaving out short dips and gaps in a recorded walk (`GridReport.Fix`, null when there is no good fix); it takes only clean grids no script touches (`GridReport.QuestUse`, wider than `Locked`), and drops a stop only if the NPC also stops there on a part that has a way. **Keep the panel simple**: what needs fixing, one plain sentence, one **Fix this** button; everything technical goes behind "Details". **Boat routes are never changed**: `BoatRaces` lists the races, `GridReport.Boat` is set from the spawns and from every grid a boat's script mentions, and both `GridCleaner` and `RouteFixer` refuse such a grid.
- **Grid lines are the way NPCs walk, not straight links** (`VisualEQ/ServerMaps/`, drawn by `Controller.AddNpcPath`). `NavMesh` reads the server's `maps/nav/<zone>.nav` and must search exactly like zone's `pathfinder_nav_mesh.cpp`, including its limit of 4092 nodes (`Pathing:MaxNavmeshNodes`), which DotRecast doesn't have. `WaterMap` is for swimmers, who go straight. `NpcPaths` finds the `maps` folder next to `Settings.QuestsPath`, loads in the background, spends at most 6 ms a frame and caches. The search itself is `WayFinder`, one per thread. Red (`NpcPath.LostAt`) is where the server finds no way and the NPC goes straight. Grid Health checks every stretch of the zone with it (`GridReport.Lost`) on its background thread and caches the answers; a stretch picked in the details is handed to `Controller.ShowStretch` every frame and drawn on top of walls. `PathGridRenderer` makes strips in a geometry shader, because `GL.LineWidth` above 1 does nothing on a Mac. Grids with a random type, or without a `grid` row, get faint straight lines.
- **Cleaning a grid** is one `GridRewriteAction` → `EditBuffer.GridRewrites`: the whole waypoint list, before and after. Rewrites are committed and re-applied **before** the per-waypoint edits (which refer to the new waypoints) and discarded after them.
- **Cleaning a whole zone** (`ZoneCleaner`) stages only grids where `GridCleaning.NeedsLook` is false, plus every `GridReport.Fix`, as one `GridRewriteBatchAction`. In the buffer they are ordinary `GridRewrites`. It is not offered without quest scripts or a collision mesh, because nobody looks at those routes first.
- **`grid` and `grid_entries` are MyISAM: a rollback does nothing.** `GridRewriteCommitter` therefore checks that the rows are still the ones that were loaded, writes them to `<settings folder>/undo/*.sql`, and restores from the same statements when a commit fails.
- Raise `EditBuffer.CurrentSchemaVersion` with every buffer change; the loader refuses newer versions than that.
- **Scripts count waypoints by position, from 0** (`e.wp`, `$wp`), not by `grid_entries.number`. Adding or removing a waypoint before that position moves the quest event. Quests also use grids that no `spawn2` row mentions (`eq.start(grid)`, `spawn2(npc, grid, ...)`).
- `grid.type` values are the server's (`GridHealthAnalyzer.TypeNames`): 2 is random, **3 is patrol**.
- Grid keying is `(zoneid, id)`. `GetZoneId` fetches `zone.zoneidnumber` by `short_name` — always filter `grid_entries` by both.
- Always check the database schema in the database configured in eqemu_config.json at c:\eqemu

## 10. Roadmap status (from `VisualEQ-SpawnEditor-Plan.md`)

Track this instead of re-inventing the plan:

- **Phase 1 (DB + settings)** — done. `AppSettings`, `SettingsManager`, `DatabaseConnectionView`, `MySqlConnectionFactory`, batched repository methods all landed.
- **Phase 2 (spawn load)** — done. `SpawnRecord`, `RaceModelMapper`, availability check via `ClientAssets.ModelsFor`, `SpawnPoint`, `SpawnManager.LoadFromRecords`, wiring in `App`/`Controller` all present.
- **Phases 3-7 (visualization, spawn info, undo + save, path grids, spawn list)** — done. §13 describes the screen they ended up in.
- **Phase 8+** — deferred.

If the plan and the code disagree, **the code is authoritative** — update the plan and this file rather than reworking already-shipped code to match a stale doc.

## 11. NPC visual pipeline (npc_types → rendered mesh)

Foundation for the eventual NPC editor. Every `npc_types` field that affects the rendered mesh flows through this pipeline; changing a field at runtime will need to re-invoke it (a full `Loader.LoadCharacter` with a new cache key is the current mechanism).

### Fields consumed

| npc_types column | Effect | Where it lands |
|---|---|---|
| `race` + `gender` | Model code (HUM / FPM / BAT / ...) | `RaceModelMapper.ResolveCandidates` → picks first candidate present in `availableModels` |
| `size` | Uniform mesh scale | `NpcLook.Scale`; §6 |
| `texture` | Player races (1-12, 128, 130): armor on CH/UA/FA/HN/LG/FT, robes at 10-16, Velious at 17-23. Others: one skin for the whole body | `NpcLook` → `Loader.Dress` picks `FPMCH0001` → `FPMCH0101` for texture=1; a robe shows the `{race}01` body mesh with `CLK` materials |
| `helmtexture` | Helmet mesh (`{race}HE##` Fragment36) | `NpcLook.Helm` → `ShouldRender` filter on `OESMeshGroups` chunk |
| `face` | Face (char 7 of the material name), 0-9 | `NpcLook.Face` → `Loader.Dress` picks `HUMHE0001` → `HUMHE0011` for face=1 |
| `class` | Sidebar label; armor 23 is for monks only | `SpawnInfoLookups.ClassName`, `NpcLook` |
| `hairstyle`, `haircolor`, `beardstyle`, `beardcolor`, `eyecolor1`, `eyecolor2` | Not consumed (Trilogy client has no hair variants; see §7) | — |

### Converter side (`ConverterCore/Converter.cs`)

`GenerateAnimatedMeshes` produces the `OESCharacter` that carries everything the runtime needs, with the animations its `AnimationPlan` chooses:

1. **Base meshes** — `f10.Meshes` (skeleton's primary meshes: base body + `{race}HE00` base head) go through the animation-frame loop first.
2. **Orphan helmet meshes** — WLD scan for Fragment36s named `{race}HE##_DMSPRITEDEF` (## > 00) that aren't in `f10.Meshes`. LANTERN's `FindAdditionalAnimationsAndMeshes` does the same. Baked into the same combined `meshesToProcess` list as the primaries.
3. **Armor, robe and face materials** — post-pass over the Fragment30s of the model's own file, the donor files and `ClientAssets.Armor`. The robe body `{race}01_DMSPRITEDEF` is added as a mesh too.
4. **Helmet groups** — `OESMeshGroups` chunk stores a `uint[]` parallel to the mesh list:
   - 0 = body (hidden under a robe)
   - 1 = base head + hair (render when no helmet replaces it)
   - 2, 3, 4, ... = numbered helmet variants (render when `helmTexture == group - 1`)
   - 1000 = robe body, 1001 = always render (unrecognised sub-meshes)
5. **Character material flags** — `HasHoles`: only the drawing methods that the client's table (`0x410d41`) marks as see-through set `AlphaMask`. Ordinary skin is `0x80000014`: solid, and its first palette color is a real one. Ghosts, wings, water and air elementals are blended with what is behind them: `Blending` reads that from the same table and adds an `OESEffect` (`added` or `blended`, with an `opacity`), which `Loader` turns into a `BlendedMaterial`. Those also have `Transparent` set, no other character material does.
6. **Animation baking** — one vertex buffer per frame, of one animation (`AnimationPlan.Standing` / `SeatedFor`). `ConverterApp` uses `AnimationPlan.Everything`.
7. **Donor files** — `Converter.DonorNames`: tracks missing from a model's own file are looked up in `global_chr` and `global3_chr`, for every character. Zone chr files declare skeletons for FPM/QCF/QCM/FEM/GFF/etc. whose animation tracks live in `global_chr.wld` under the ELM/ELF donor prefix; without them those races T-pose. `global3_chr` has no models, only tracks added to the shared skeletons later (`P07`, `P08`, `O02`, `O03`, `S05`-`S28`).

### Loader side (`VisualEQ/Loader.cs`)

`LoadCharacter(assets, archive, name, seated, look)`:

1. `ClientAssets.GetCharacter(archive, name, seated)` — built once, shared by every texture / helm / face variant.
2. `Dress(material, byName, name, look, robed)` — picks the material each mesh gets, by name. What the client's files don't have stays bare. Only the picked materials are uploaded to GL.
3. `ShouldRender(meshIdx)` — reads `OESMeshGroups.Groups[meshIdx]`, applies the helmet and robe filter. Base head only hides when a matching secondary is present.
4. `MeshGeometry` cache `(assets, archive, name, seated, meshIdx)` — VBOs / VAOs / index buffer shared across every variant. See §5.
5. `_textureCache` `(assets, texture name) → Texture` — session-lifetime. Every texture in any skin (chr or zone) uploads to GL exactly once, then is shared across every Material that references it. Critical for zone-swap stability: without it, each F10 → new-zone uploads every character texture again. Cleared only in `Loader.ClearAllCaches` at Shutdown. Materials now take `Texture[]` (not `Image[]`) in their constructors so callers can't accidentally bypass the cache.

### Cache key layout

`Controller._modelCache: Dictionary<string, AniModel>`:
- Key = `"{code}#{look}#{seated}"`, `look` being `NpcLook.ToString()`.
- Zone unload clears the cache but the `Loader._meshGeometryCache` (session-lifetime) keeps the VAOs alive so re-loading the same zone doesn't rebuild them.

## 12. Style & conventions

- 4-space indentation, `using` outside namespace, newline at EOF (StyleCop-enforced).
- Public views inherit `BaseView` and are added via `Controller.AddView` — `Setup` runs once with the `Gui`, `Update` runs per frame.
- The default UI pattern is `NsimGui.Widgets` declarative (`new Window("...") { new Text(...) }`) — reach for a raw `BaseWidget + ImGui.*` calls only when you need mutable byte-buffer input, async feedback, or conditional layout (as `DatabaseConnectionView` does).
- Avoid new dependencies without a strong reason — the whole stack (OpenTK 1.x, ImGui.NET 0.4.6, Dapper, MySqlConnector, StyleCop, LangVersion 7.3) is stable and any bump is a rabbit hole.
- Prefer editing existing files; keep new files inside the appropriate subsystem folder (`SpawnSystem/`, `Views/`, `Database/*`, `Engine/`).
- Always assume a "pull request-first" approach.

## 12. Misc

- Always keep the F1 help (`Views/HelpView.cs`) up to date when relevant fixes/features are added.

## 13. The main screen (`Views/Sidebar*.cs`)

One widget, `SidebarWidget`, in three files: `SidebarLayout.cs` (the frame: top bar, tabs on the left, the picked thing on the right, save bar), `SidebarPanels.cs` (what is in the tabs and on the right side) and `SidebarView.cs` (dialogs, pickers, field widgets, editors). Colors and spacing: `Look.cs`. `GridHealthSection.cs` draws the Routes tab (`RenderList`) and the top of the route panel (`RenderPicked`, `RenderDetails`).

- **Why it looks like this, and the rules for new features: [UI-PRINCIPLES.md](UI-PRINCIPLES.md).** In short: plain words, everyday things first, the rest in rows that start closed, one blue button per panel, and a new feature goes in the panel of the thing it is about.
- **One thing is picked at a time** (`_shown`): picking an NPC, a zone line or a route drops the others, so the Delete key can't hit something that isn't on screen. A point of a route is the exception, because an NPC's route is only drawn while the NPC is picked; `Controller.NpcShown` blocks Delete then.
- **A field records its edit when it is left, but only while it is drawn.** `FinishEdits()` records what is still open when something else is picked, or before Save, Undo and Redo. A new kind of field tracker must be flushed there.
- The default font has only ASCII and Latin-1: no arrows, long dashes or ellipsis characters in shown text. An NPC name can start with `##`, which ImGui takes for an id: use `Pretty(name)` in labels.
- **After a save, what was saved is the new starting point**: `Controller.OnCommitSucceeded` calls `MarkSaved()` on the saved NPCs and zone lines. It clears `IsDirty` and moves the `Original*` values, and for an NPC also `Record.Spawn`, because the next edit writes the values it does not change from there.
- **A removed thing comes back exactly as it was**, with its unsaved change: an NPC through `SpawnDeleteAction.BringBack` (the change waits in `SpawnDelete.UnsavedEdit`, only for this session), a zone line through `ZonePointManager.BringBack`. Undo, Take back and Take back all use the same two. Don't build a new object from the changed row: its `Original*` values would be the unsaved ones.
- Nearly everything is staged. Not staged: cloning an NPC, loot table or lootdrop, and creating an empty loot table, lootdrop or faction set. Their dialogs must say so.
- **"Keep the player's position" of a zone line is one set of boxes for two spellings**: the `keepX/Y/Z` columns, or 999999 as `target_x/y/z`. The server (`TrilogyClient::CheckTrilogyZoneLines`) reads both for a box; for a wall it reads only the keep column of the axis along it, and 999999 would really send the player there. `ZonePoint.KeepsX/Y/Z` follow the server; we write the column.
- **Walls that don't work** (`ZonePointSystem/WallSide.cs`): the server only asks whether a player is beyond a wall, not which way they walk, and the side comes from the sign of the wall's own coordinate. A wall has no far end either. So it is wrong when the zone's NPCs live on its side by walking distance (`WrongWay`), or further along in its band (`TooFar`). `WallSide` checks in the background (`Controller.CheckWallSides`) and says nothing when the maps don't tell. On 2026-12-25 it flagged two walls, both between cabeast and cabwest.
- **The boxes that replace a wall are small on purpose** (half-size 15). After arriving, no line fires until the player has moved twice the size of the nearest one (`Client::ArmTrilogyZoneInGuard`), so big boxes make turning back look broken. The server also wants line of sight from the player to a box's middle, so each way through (each walkway, and water) needs its own.
- **A restored zone line keeps its own shape, landing and keep boxes** only because `EditBufferManager` sets `ScalarOriginalsSeeded` for files of schema 3 and up. New unsaved lines are put back too, and `ReserveTempId` keeps their ids apart from later ones.
- **From one end of a zone line to the other** (`Controller.GoToOtherEnd`): in the same zone the camera moves and the line stays picked. For another zone `NextZone` makes the start screen load it at once, after the usual question about unsaved changes, and `ShowNextEnd` picks the other end there. Every way out of a load has to call `ForgetNextZone`, or the zone opens again. A landing that isn't saved is shown but not picked, because the other zone has the old one.
- **The height of a box** (`RenderBoxHeight`) is `MaxZDiff`: as far up as down from its middle, and 0 means no limit. The server also skips a player whose feet are more than 10 below the middle, so the panel says "from 10 below", even without a limit. A box without a limit is drawn 20 up and down (`InfiniteZHalfExtent`); its height handles sit there too, and ticking "Limit the height" starts at 20, so nothing jumps. What a click on a box does is listed at `ZonePointEditor.TrySelect`: dragging the picked box moves it, and only a drag that starts right on a size handle changes its size.
- **Duplicate is for boxes, not walls** (`ZonePoint.CanDuplicate`, `Controller.DuplicateSelectedBox`): the server knows one size per box for width and depth, so a wide doorway takes several side by side. The copy goes edge to edge on the side the user sees as right or left, not behind a wall and not on another box, and is picked, so pressing it again makes a row.

## 14. Doors (`doors` table)

Everything in the `doors` table: doors, gates, lifts, levers, teleporters, traps, message boards, spell effects.

- **What an `opentype` does comes from the 2001 client's code**, not from the server or a wiki. It is all in `DoorSystem/DoorKind.cs`, with the addresses it was read from: which way and how far it moves, how long it takes, what `door_param` means, and which types players don't see.
- **Models** come from the client's object files through `ConverterCore/ObjectModels.cs`, for this zone's own files and the shared ones. A name can also be a model the zone itself contains. `Engine/Prop.cs` draws one; `Loader.LoadProp` loads them on demand.
- **Server limits** (`DoorHealth.cs` warns about them): `doorid` goes to the client as one byte, a name of 3 characters or fewer is never sent, a name over 15 is cut off. `size` is never sent to a Trilogy client. `triggertype` 255 means only another door can open it.
- **A teleporter type without a destination is not a mistake**: some 500 rows are things a quest script reacts to. The panel calls them "Thing to click".
- **`#reload static` applies changes without a restart**, for Trilogy clients too.
- **`doors` is MyISAM**, so `EditSystem/DoorCommitter.cs` works like the grid one: check that the rows are still the ones that were loaded, write an undo file, then write, as the last step of a save. `Door.Columns` is the one list of columns for comparing, saving and undo; its types must match the table (`client_version_mask` and `dest_instance` are unsigned).
- **One edit is the whole row, before and after** (`DoorChangeAction`, `EditBuffer.Doors`): `Original` null is a new door, `Current` null a deleted one. New doors have a negative id until they are saved.
- **A drag keeps the height** (`Engine/PropEditor.cs`), unlike an NPC's, because the ground says nothing about where a door hangs.

## 15. Areas NPCs wander in ("roamboxes", columns of `spawngroup`)

`dist`, `min_x`, `max_x`, `min_y`, `max_y`, `mindelay` and `delay`. On screen it is one of the three choices under Movement in the NPC panel (`Views/SidebarAreas.cs`); there is no tab for it, because an area is about an NPC.

- **What the server does** (`NPC::AI_DoMovement` in `mob_ai.cpp`): `dist` above 0 turns the area on, and then the route (`pathgrid`) is ignored. The next stop is up to `dist` away on each axis, so with `dist` at least as long as the longest side it goes anywhere at once. It goes to the ground there, turns down water unless it was spawned in it, and without a way it walks straight through walls. The box limits where it stops, not the way it takes.
- **The waits only vary when `mindelay` is above 0 and `delay` above that.** In every other case the server waits a fixed 14 seconds. On 2026-12-27 all 720 areas in the database were such a case.
- **An area belongs to the group**, so every spawn of the group has it, in other zones too (`WanderArea.Elsewhere`). It is kept by group id in `Controller.Areas.cs` and `EditBuffer.Areas`. A new spawn has no group yet, so its area is part of it (`SpawnInsert.Area`) until it is saved.
- **`Engine/AreaRenderer.cs` paints the zone's own triangles once more**, over themselves, and a shader colors only what is inside the box. That is why an area sticks to the ground and dragging costs nothing. A small texture says which squares are green or red, and a second one how high the ground is that is meant, so the floor above stays bare. Over water only the edge is drawn.
- **Green and red** come from the server's own maps (`WanderSystem/WanderMap.cs`), in the background, up to about two seconds for a big area. An NPC on a ledge with no way down is judged from the rest of its area, because after one walk through the air it is there. A square whose middle is out of reach, such as the roof of a hut, is looked at in parts of about 8 units, and only the parts out of reach are red; then so are the squares next to it. A little red at a cliff or a rock is normal; the panel only warns above 5 %.
- **`TooFar`**: in a big area the server gives up on some long ways. In Kithicor that is about one in four.
- **`spawngroup` is MyISAM**, so `EditSystem/AreaCommitter.cs` checks the rows, writes an undo file and then writes. `#repop` is enough to see a change in game.
- Scene X is the database's Y. `SceneBox` and `Put` in `Controller.Areas.cs` are the only places that swap them.

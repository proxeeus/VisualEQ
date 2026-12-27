using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using VisualEQ.Database.Configuration;
using VisualEQ.Database.Models;
using VisualEQ.Database.Repositories;
using VisualEQ.EditSystem;
using VisualEQ.ConverterCore;
using VisualEQ.Engine;
using VisualEQ.Settings;
using VisualEQ.SpawnSystem;
using VisualEQ.Views;
using VisualEQ.ZonePointSystem;
using static VisualEQ.Engine.Globals;

namespace VisualEQ
{
    public partial class Controller : Engine.IController
    {
        public readonly EngineCore Engine = new EngineCore();

        readonly List<BaseView> Views = new List<BaseView>();
        readonly List<AniModelInstance> CharacterModels = new List<AniModelInstance>();

        // Shared model cache so the same AniModel is never loaded twice across spawns.
        readonly Dictionary<string, AniModel> _modelCache = new Dictionary<string, AniModel>();

        // Cached availableModels for the current zone. Populated by every code path that
        // calls SpawnManager.LoadFromRecords / LoadBatch so post-load spawn creates
        // (duplicate, session-recovery replay) don't have to look the models up again.
        // Empty until the first spawn load succeeds.
        Dictionary<string, string> _availableModels = new Dictionary<string, string>();
        internal Dictionary<string, string> AvailableModels => _availableModels;

        // Per-zone snapshot cache — populated on ClearCurrentZone so that F10 → pick the
        // same zone again skips DB round-trips and restores the camera pose. Rows are only
        // cached when PendingBuffer is empty (a dirty buffer means the in-memory rows have
        // been mutated relative to DB, so re-feeding them would leak edits across the
        // re-load). Camera pose is always cached — it's independent of edit state. Key is
        // zone shortname (case-insensitive). Session-lifetime; cleared on Shutdown.
        //
        // ConcurrentDictionary (not plain Dictionary) so Slice 3's background prefetch can
        // safely publish snapshots for connected zones while the main thread reads. Also
        // requires build-then-swap semantics in CaptureZoneSnapshot so readers never see
        // a half-populated snap (mutating a snap in place after it's in the dict would
        // race with concurrent readers).
        readonly ConcurrentDictionary<string, ZoneSnapshot> _zoneSnapshots =
            new ConcurrentDictionary<string, ZoneSnapshot>(StringComparer.OrdinalIgnoreCase);

        // Session-wide cache of every zone shortname in the DB — global to the DB, not per
        // zone. Populated on the first LoadZonePointsSync that has DbFactory != null and
        // reused by every subsequent zone load so we don't re-query zone.short_name every
        // time.
        List<string> _cachedZoneShortNames;

        // Zone-geometry LRU: tracks which snapshots currently hold zone Models/lights/
        // regions/collider (Slice 2). Ordered oldest-first; on cache-full, the head gets
        // its geometry nulled out (pose + row data survive). Cap chosen to fit ~6 zones
        // resident on modest RAM — Kunark zones can top 100 MB apiece.
        readonly List<string> _geometryLru = new List<string>();
        const int MaxGeometryZones = 6;

        sealed class ZoneSnapshot
        {
            // Always populated — unless PrefetchedPoseIsPlaceholder is true, in which case
            // these are default(0) and the main thread should skip the restore.
            public Vector3 CameraPosition;
            public float CameraPitch;
            public float CameraYaw;

            // True when the snap was published by the background prefetch — the row data
            // is real but the pose fields are placeholders. TryRestoreCameraForZone honors
            // this flag so a prefetched zone doesn't teleport the camera to origin.
            public bool PrefetchedPoseIsPlaceholder;

            // Populated only when the buffer was empty at ClearCurrentZone time. Null
            // otherwise (forces a DB re-fetch on re-visit).
            public List<Database.Models.SpawnRecord> SpawnRecords;
            public Dictionary<string, string> AvailableModels;
            public List<Database.Models.ZoneGridRecord> ZoneGrids;
            public int? CurrentZoneId;
            public List<Database.Models.TrilogyZonePoint> ZonePointsOutgoing;
            public List<Database.Models.TrilogyZonePoint> ZonePointsIncoming;
            public Dictionary<string, List<Database.Models.TrilogyZonePoint>> PeerZoneRows;

            // Zone geometry cache (Slice 2). Populated on first capture and re-used across
            // F10 → re-visit. Nulled out on LRU eviction. Same Mesh instances the Loader
            // built the first time — their Vao/Buffer GL handles stay valid on the device
            // across ClearScene since we never call GL.Delete* on them.
            public List<Engine.Model> StaticGeometry;
            public List<Engine.PointLight> Lights;
            public List<Engine.LiquidRegion> Regions;
            public CollisionManager.CollisionHelper Collider;
            public (Vector3 Min, Vector3 Max)? ZoneBounds;

            public bool HasRowData  => SpawnRecords != null;
            public bool HasGeometry => StaticGeometry != null;

            // Zone-point rows can be invalidated independently of the spawn/grid caches
            // after a commit (see OnCommitSucceeded), so LoadZonePointsSync needs its
            // own gate — HasRowData staying true does not imply the zone-point lists
            // are still populated.
            public bool HasZonePointRowData => ZonePointsOutgoing != null && ZonePointsIncoming != null;
        }

        public AniModel LastModelLoaded;

        private ModelSelector modelSelector;
        object IController.ModelSelector => modelSelector;
        public ModelSelector ModelSelector => modelSelector;

        // IController plumbing for the drag-to-create pipeline. Implementations here
        // dispatch to the OnCreation* methods declared elsewhere in this class.
        bool IController.IsCreationActive => ActiveCreation != CreationMode.None;
        void IController.OnCreationMouseDown(Vector3 groundHit) => OnCreationMouseDown(groundHit);
        void IController.OnCreationMouseMove(Vector3 groundHit) => OnCreationMouseMove(groundHit);
        void IController.OnCreationMouseUp() => OnCreationMouseUp();
        void IController.CancelCreation() => CancelCreation();

        public AppSettings Settings { get; }

        // The EverQuest client that zones and characters are read from.
        public ClientAssets Assets { get; private set; }

        // Switches to the client in Settings.EqInstallPath. Only while no zone is loaded.
        public void OpenClient()
        {
            Assets = SpawnManager.Assets = new ClientAssets(Settings.EqInstallPath);
            _zoneSnapshots.Clear();
            _geometryLru.Clear();
            Console.WriteLine($"[Controller] {Assets.Zones.Count} zones in '{Settings.EqInstallPath}'");
        }

        // Non-null once the user has saved a valid DB connection.
        public MySqlConnectionFactory DbFactory { get; private set; }

        // Session-lifetime cache for reference-data typeahead pickers (loottables, factions,
        // merchants, spell sets). Created alongside DbFactory when settings.Database is
        // configured; each table lazy-loads on first UI request. Null when no DB.
        public SpawnSystem.ReferenceDataCache ReferenceData { get; private set; }

        public SpawnManager SpawnManager { get; } = new SpawnManager();

        public ZonePointManager ZonePointManager { get; } = new ZonePointManager();

        // Sandwich detection results keyed by owned row id. Recomputed each frame from
        // ZonePointManager.PeerZoneRows so edits (drag, inspector field changes) reflect
        // instantly without an explicit invalidation step. Detection is cheap — dozens of
        // rows × dozens of peer rows per zone — so per-frame is fine.
        public Dictionary<int, ZonePointSystem.SandwichDetector.Result> SandwichResults { get; }
            = new Dictionary<int, ZonePointSystem.SandwichDetector.Result>();

        // Cached list of every zone shortname in the DB — populated on zone load,
        // powers the target-zone dropdown in the inspector. Empty when no DB is
        // configured; the inspector falls back to a free-text field in that case.
        public List<string> ZoneShortNames { get; } = new List<string>();

        // Every grid in the current zone — attached AND orphan (no spawn2 references it).
        // Loaded alongside spawns; SpawnCount is filled after spawn records land so the
        // sidebar can tag each row A/O. The Grid List sidebar section reads this; when
        // a grid is picked from that list, SelectedGridId drives UpdatePathGrids to
        // render THAT grid's polyline instead of the selected spawn's.
        public List<Database.Models.ZoneGridRecord> ZoneGrids { get; } = new List<Database.Models.ZoneGridRecord>();

        public int? SelectedGridId { get; private set; }
        public event Action<int?> GridSelectedChanged;

        // Sidebar entry point for grid picks. Passing null clears the selection.
        public void SelectGrid(int? gridId)
        {
            if (SelectedGridId == gridId) return;
            SelectedGridId = gridId;
            GridSelectedChanged?.Invoke(gridId);
        }

        // Numeric zoneidnumber of the current zone (from the zone table). Populated by
        // LoadZoneGridsSync; needed by GridInsertAction so it can stamp new grid rows
        // with the correct FK without a fresh DB round-trip.
        public int? CurrentZoneId { get; private set; }

        // Negative temp-id counter for pending grid inserts — mirrors
        // ZonePointManager.NextTempId. Real grid ids are always positive, so a negative
        // sentinel unambiguously flags a pre-commit grid throughout scene + buffer.
        int _nextTempGridId = -1;
        public int NextTempGridId() => _nextTempGridId--;

        // Grid Mode — sub-mode of Edit Mode. When active, EngineCore intercepts LMB
        // double-clicks on collision geometry and routes them to OnGridModeDoubleClick
        // for waypoint placement. Auto-exits when EditModeEnabled goes false so a stale
        // Grid Mode never outlives its parent.
        bool _gridModeActive;
        public bool GridModeActive => _gridModeActive;
        public event Action<bool> GridModeChanged;

        public void EnterGridMode()
        {
            if (_gridModeActive) return;
            if (!EditModeEnabled)
            {
                Console.WriteLine("[Controller] EnterGridMode ignored — edit mode is off.");
                return;
            }
            StopDrawingArea();
            _gridModeActive = true;
            GridModeChanged?.Invoke(true);
        }

        public void ExitGridMode()
        {
            if (!_gridModeActive) return;
            _gridModeActive = false;
            GridModeChanged?.Invoke(false);
        }

        public void ToggleGridMode()
        {
            if (_gridModeActive) ExitGridMode();
            else EnterGridMode();
        }

        // ─── Drag-to-create state ────────────────────────────────────────────────────
        // When active, the mouse pipeline is intercepted before zone-point / waypoint /
        // spawn selectors so left-click-drag on the ground plane draws a preview
        // rectangle (box) or line (plane). Mouse-up commits the new zone_point via a
        // ZonePointInsertAction and returns to CreationMode.None.
        public enum CreationMode { None, DrawBox, DrawPlane }
        public CreationMode ActiveCreation { get; private set; } = CreationMode.None;

        // Ground-plane drag anchor + current point. Both null when not actively dragging.
        Vector3? _creationDragStart;
        Vector3? _creationDragCurrent;

        public Vector3? CreationDragStart   => _creationDragStart;
        public Vector3? CreationDragCurrent => _creationDragCurrent;

        public event Action<CreationMode> CreationModeChanged;

        public void EnterCreationMode(CreationMode m)
        {
            if (m == ActiveCreation) return;
            StopDrawingArea();
            ActiveCreation = m;
            _creationDragStart = _creationDragCurrent = null;
            CreationModeChanged?.Invoke(m);
        }

        public void CancelCreation()
        {
            if (ActiveCreation == CreationMode.None && _creationDragStart == null) return;
            ActiveCreation = CreationMode.None;
            _creationDragStart = null;
            _creationDragCurrent = null;
            CreationModeChanged?.Invoke(CreationMode.None);
        }

        // Called by EngineCore.MouseDown when creation mode is active. scenePos is the
        // mouse ray's intersection with the ground plane (Z = camera-anchor Z, or the
        // collider's floor if a hit is found).
        public void OnCreationMouseDown(Vector3 scenePos)
        {
            if (ActiveCreation == CreationMode.None) return;
            _creationDragStart = _creationDragCurrent = scenePos;
        }

        public void OnCreationMouseMove(Vector3 scenePos)
        {
            if (ActiveCreation == CreationMode.None) return;
            if (_creationDragStart.HasValue) _creationDragCurrent = scenePos;
        }

        public void OnCreationMouseUp()
        {
            if (ActiveCreation == CreationMode.None) return;
            if (_creationDragStart.HasValue && _creationDragCurrent.HasValue)
            {
                var start = _creationDragStart.Value;
                var end   = _creationDragCurrent.Value;
                if (Vector3.DistanceSquared(new Vector3(start.X, start.Y, 0), new Vector3(end.X, end.Y, 0)) > 1f)
                {
                    if (ActiveCreation == CreationMode.DrawBox)   CreateBoxFromDrag(start, end);
                    else if (ActiveCreation == CreationMode.DrawPlane) CreatePlaneFromDrag(start, end);
                }
            }
            _creationDragStart = null;
            _creationDragCurrent = null;
            ActiveCreation = CreationMode.None;
            CreationModeChanged?.Invoke(CreationMode.None);
        }

        // Ground-rectangle → box. Zrange = half of max(width, height) — the schema is a
        // single scalar so the resulting box is square-fit (spec §6). Center = rectangle
        // midpoint.
        void CreateBoxFromDrag(Vector3 sceneStart, Vector3 sceneEnd)
        {
            var centerScene = new Vector3(
                (sceneStart.X + sceneEnd.X) * 0.5f,
                (sceneStart.Y + sceneEnd.Y) * 0.5f,
                (sceneStart.Z + sceneEnd.Z) * 0.5f);
            var halfW = System.MathF.Abs(sceneEnd.X - sceneStart.X) * 0.5f;
            var halfH = System.MathF.Abs(sceneEnd.Y - sceneStart.Y) * 0.5f;
            var zrange = (int)System.MathF.Max(1f, System.MathF.Max(halfW, halfH));

            var row = NewRowTemplate();
            row.X            = centerScene.Y;   // DB X = scene Y
            row.Y            = centerScene.X;   // DB Y = scene X
            row.Z            = centerScene.Z;
            row.Zrange       = zrange;
            row.UseNewZoning = 0;

            RecordAction(new EditSystem.ZonePointInsertAction(row));
            SelectFreshInsert(row.Id);
        }

        // Ground-line → plane crossing. Midpoint's X or Y becomes the trigger coord
        // (depending on which axis has the larger delta — we choose the plane
        // perpendicular to the SHORTER axis so the line hugs the intended edge). Line
        // endpoints become MinVert/MaxVert on the perpendicular axis.
        void CreatePlaneFromDrag(Vector3 sceneStart, Vector3 sceneEnd)
        {
            var mid = new Vector3(
                (sceneStart.X + sceneEnd.X) * 0.5f,
                (sceneStart.Y + sceneEnd.Y) * 0.5f,
                (sceneStart.Z + sceneEnd.Z) * 0.5f);
            var dx = System.MathF.Abs(sceneEnd.X - sceneStart.X);
            var dy = System.MathF.Abs(sceneEnd.Y - sceneStart.Y);

            var row = NewRowTemplate();
            row.Z = mid.Z;
            if (dx >= dy)
            {
                // Line runs along scene X (= DB Y). Perpendicular axis is scene Y (= DB X).
                // → DB mode 2 (Y-plane); plane at DB Y = mid's DB Y (= mid.X in scene).
                row.UseNewZoning = 2;
                row.X = 0f;             // ungated on DB X (bounds control extent)
                row.Y = mid.X;          // DB Y = scene X
                row.MinVert = System.MathF.Min(sceneStart.Y, sceneEnd.Y); // scene Y = DB X
                row.MaxVert = System.MathF.Max(sceneStart.Y, sceneEnd.Y);
            }
            else
            {
                // Line runs along scene Y (= DB X). Perpendicular axis is scene X (= DB Y).
                // → DB mode 1 (X-plane); plane at DB X = mid's DB X (= mid.Y in scene).
                row.UseNewZoning = 1;
                row.X = mid.Y;          // DB X = scene Y
                row.Y = 0f;             // ungated on DB Y (bounds control extent)
                row.MinVert = System.MathF.Min(sceneStart.X, sceneEnd.X); // scene X = DB Y
                row.MaxVert = System.MathF.Max(sceneStart.X, sceneEnd.X);
            }

            RecordAction(new EditSystem.ZonePointInsertAction(row));
            SelectFreshInsert(row.Id);
        }

        Database.Models.TrilogyZonePoint NewRowTemplate() => new Database.Models.TrilogyZonePoint
        {
            Id           = ZonePointManager.NextTempId(),
            Zone         = CurrentZoneName,
            Heading      = 0f,
            TargetZone   = ZoneShortNames.FirstOrDefault(z =>
                                !string.Equals(z, CurrentZoneName, StringComparison.OrdinalIgnoreCase))
                            ?? CurrentZoneName,
            Zrange       = 15,
            MaxZDiff     = 0,
            UseNewZoning = 0,
        };

        void SelectFreshInsert(int id)
        {
            var created = ZonePointManager.ZonePoints.FirstOrDefault(z => z.Row.Id == id);
            if (created != null) ZonePointManager.Select(created);
        }

        // Zone name set when LoadZone is called; triggers spawn load on later DB connect.
        public string CurrentZoneName { get; private set; }

        // Fires whenever the loaded zone changes (including cleared → null). Used by views
        // that need to react to zone swaps (e.g. MainMenuView shows/hides itself).
        public event Action<string> ZoneChanged;

        // Fires when the user hit F10 while there are unsaved pending edits. The sidebar
        // subscribes and shows an unsaved-changes warning modal instead of clearing.
        public event Action UnsavedChangesOnClearRequested;

        // Called by EngineCore.OnKeyDown F10. If there are pending edits, defers to a UI
        // prompt via the event above; otherwise clears immediately.
        public void RequestClearCurrentZone()
        {
            if (PendingBuffer != null && !PendingBuffer.IsEmpty && UnsavedChangesOnClearRequested != null)
            {
                UnsavedChangesOnClearRequested.Invoke();
                return;
            }
            ClearCurrentZone();
        }

        // Edit mode gate: drag mutations are only allowed when true. Persists via settings.
        // Views + ModelSelector observe this via EditModeChanged.
        public bool EditModeEnabled
        {
            get => Settings.EditModeEnabled;
            set
            {
                if (Settings.EditModeEnabled == value) return;
                Settings.EditModeEnabled = value;
                SettingsManager.Save(Settings);
                if (!value) ExitGridMode();  // Grid Mode is a sub-mode; can't outlive Edit Mode.
                EditModeChanged?.Invoke(value);
            }
        }
        public event Action<bool> EditModeChanged;

        // Called by EngineCore.OnKeyDown when the user hits E. No-op when no zone is loaded
        // (edit mode is meaningless without a scene).
        public void ToggleEditMode()
        {
            if (CurrentZoneName == null) return;
            EditModeEnabled = !EditModeEnabled;
        }

        // Registered by App at startup; F1 flips this window's visibility. No-op if
        // App skipped registering (headless test runs or a variant with no help view).
        public HelpView HelpView;
        public void ToggleHelp() => HelpView?.Toggle();

        // ─── Pending edit buffer ───────────────────────────────────────────────────────

        // The in-memory buffer for the currently-loaded zone. Non-null while a zone is loaded.
        // Fresh (empty) by default; may be populated from disk during zone load if a previous
        // session left pending edits.
        public EditBuffer PendingBuffer { get; private set; }

        // Session-only undo/redo history — see UndoStack for rationale. Cleared on zone unload.
        public UndoStack UndoStack { get; } = new UndoStack();

        // Fires whenever the buffer's contents change (add, remove, or item update). Sidebar
        // subscribes to refresh its Pending Changes list; ModelSelector uses it to fire
        // updates for the orange dirty markers.
        public event Action BufferChanged;

        // Debounced auto-save. Every mutation calls MarkBufferDirty(); a background timer
        // in UpdateFrame writes to disk after a short lull so drags don't hammer the FS.
        bool _bufferDirty;
        float _bufferDirtyAt;
        const float BufferSaveDebounceSec = 0.5f;

        public void MarkBufferDirty()
        {
            _bufferDirty = true;
            _bufferDirtyAt = FrameTime;
            BufferChanged?.Invoke();
        }

        void FlushBufferIfNeeded()
        {
            if (!_bufferDirty || PendingBuffer == null) return;
            if (FrameTime - _bufferDirtyAt < BufferSaveDebounceSec) return;

            if (PendingBuffer.IsEmpty)
                EditBufferManager.DeleteForZone(PendingBuffer.Zone);
            else
                EditBufferManager.SaveForZone(PendingBuffer);
            _bufferDirty = false;
        }

        // Applies every SpawnEdit + GridEntryEdit in a buffer to the currently-loaded scene.
        // Called on user's "Restore" during session recovery.
        public void ApplyPendingBuffer(EditBuffer buffer)
        {
            if (buffer == null || buffer.IsEmpty) return;

            // Replaced grids first: everything else about grids refers to the new waypoints.
            foreach (var r in buffer.GridRewrites.Values)
                GridRewriteAction.SetInScene(this, r.GridId, r.ZoneId, r.Current, r.CurrentType);

            foreach (var kv in buffer.Spawns)
            {
                var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == kv.Key);
                if (sp == null) continue;
                var e = kv.Value;
                // Positions in the buffer are DB-space; the scene swaps X/Y.
                var scenePos = new Vector3(e.CurrentY, e.CurrentX, e.CurrentZ);
                sp.MarkMoved(scenePos, e.CurrentHeading);

                // v15: reapply pending pathgrid assignment (session-recovery). Guarded so
                // v14 buffers — CurrentPathGrid defaults to 0 — don't wipe an unrelated
                // spawn's path on load.
                if (e.CurrentPathGrid != e.OriginalPathGrid)
                {
                    sp.Record.Spawn.PathGrid = e.CurrentPathGrid;
                    RefreshSpawnWaypointsFromZoneGrids(sp, e.CurrentPathGrid);
                }
            }

            // Pending spawn deletes — hide each matching just-loaded SpawnPoint so the
            // scene reflects the buffer. Applies AFTER spawn moves so a pending move
            // + pending delete on the same id still gets the hide (the move was dropped
            // when the delete happened, so buffer.Spawns won't have an entry, but this
            // ordering also handles a hypothetical race).
            foreach (var kv in buffer.SpawnDeletes)
            {
                var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == kv.Key);
                if (sp == null) continue;
                HideSpawnFromScene(sp);
            }

            // Pending spawn inserts — rebuild each temp SpawnPoint from the SpawnInsert
            // fields + npc_types lookup so a session-recovered buffer materialises the
            // same in-scene node the user had before the F10 / restart. Advances
            // _nextTempSpawnId so a fresh Duplicate() doesn't collide with recovered temps.
            foreach (var kv in buffer.SpawnInserts)
            {
                var ins = kv.Value;
                if (SpawnManager.SpawnPoints.Any(p => p.Record.Spawn.Id == ins.TempSpawnId)) continue;

                // Reconstruct the SpawnRecord — need NPC rows to know race / size / textures.
                // Batch-load via SpawnRepository so N inserts = 1 query. If DbFactory is null
                // (offline recovery), skip: the insert stays in the buffer, will re-Apply next
                // time the zone loads with a DB connection.
                if (DbFactory == null) continue;

                var repo = new Database.Repositories.SpawnRepository(DbFactory);
                var npcIds = ins.Entries.Select(e => e.NpcId).ToList();
                if (npcIds.Count == 0) continue;

                // Fetching one insert at a time is fine — session recovery typically has
                // a handful of pending inserts, not thousands. Reuses the batch query
                // signature which happily accepts a small IN-list.
                var npcs = repo.GetNpcTypesBatchAsync(npcIds).GetAwaiter().GetResult().ToList();
                var npcById = npcs.ToDictionary(n => n.Id);

                var entries = ins.Entries
                    .Where(e => npcById.ContainsKey(e.NpcId))
                    .Select(e => new Database.Models.SpawnEntryWithNpc
                    {
                        Entry = new Database.Models.SpawnEntry { NpcId = e.NpcId, Chance = e.Chance },
                        Npc   = npcById[e.NpcId],
                    })
                    .ToList();

                var record = new Database.Models.SpawnRecord
                {
                    Spawn = new Database.Models.Spawn2
                    {
                        Id             = ins.TempSpawnId,
                        SpawnGroupId   = 0,
                        Zone           = ins.Zone,
                        Version        = ins.Version,
                        X              = ins.X,
                        Y              = ins.Y,
                        Z              = ins.Z,
                        Heading        = ins.Heading,
                        RespawnTime    = ins.RespawnTime,
                        Variance       = ins.Variance,
                        PathGrid       = ins.PathGrid,
                        Animation      = ins.Animation,
                        SpawnGroupName = ins.SpawnGroupName,
                    },
                    Entries   = entries,
                    Waypoints = new List<Database.Models.GridEntry>(),
                    Grid      = null,
                };

                SpawnPendingInsertFromSnapshot(record);
            }

            // Grid entry field edits — mutate every SpawnRecord.Waypoints copy that
            // references this waypoint so rendering picks up the pending state. Also
            // mutate the ZoneGrids parallel copy so orphan grids (unreferenced by any
            // spawn2 row) reflect pending edits when picked via the Grid List sidebar.
            foreach (var kv in buffer.GridEntries)
            {
                var e = kv.Value;
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    foreach (var wp in sp.Record.Waypoints)
                    {
                        if (wp.GridId != e.GridId || wp.Number != e.Number) continue;
                        wp.X          = e.CurrentX;
                        wp.Y          = e.CurrentY;
                        wp.Z          = e.CurrentZ;
                        wp.Heading    = e.CurrentHeading;
                        wp.Pause      = e.CurrentPause;
                        wp.Centerpoint = e.CurrentCenterpoint;
                    }
                }
                foreach (var zg in ZoneGrids)
                {
                    foreach (var wp in zg.Waypoints)
                    {
                        if (wp.GridId != e.GridId || wp.Number != e.Number) continue;
                        wp.X          = e.CurrentX;
                        wp.Y          = e.CurrentY;
                        wp.Z          = e.CurrentZ;
                        wp.Heading    = e.CurrentHeading;
                        wp.Pause      = e.CurrentPause;
                        wp.Centerpoint = e.CurrentCenterpoint;
                    }
                }
            }

            // Grid metadata (type/type2).
            foreach (var kv in buffer.Grids)
            {
                var e = kv.Value;
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    var g = sp.Record.Grid;
                    if (g == null || g.Id != e.Id || g.ZoneId != e.ZoneId) continue;
                    g.Type  = e.CurrentType;
                    g.Type2 = e.CurrentType2;
                }
                foreach (var zg in ZoneGrids)
                {
                    if (zg.Grid == null || zg.Grid.Id != e.Id || zg.Grid.ZoneId != e.ZoneId) continue;
                    zg.Grid.Type  = e.CurrentType;
                    zg.Grid.Type2 = e.CurrentType2;
                }
            }

            // Pending whole-grid inserts — recreate each temp ZoneGridRecord in the scene
            // (must happen BEFORE GridEntryInserts so the seed waypoint has a matching
            // ZoneGrid to attach to). Also advance _nextTempGridId past the recovered
            // temps so a fresh CreateNewGridAtCamera() call won't collide.
            foreach (var kv in buffer.GridInserts)
            {
                var ins = kv.Value;
                if (ZoneGrids.Any(g => g.Grid != null && g.Grid.Id == ins.TempId)) continue;
                ZoneGrids.Add(new Database.Models.ZoneGridRecord
                {
                    Grid       = new Database.Models.Grid { Id = ins.TempId, ZoneId = ins.ZoneId, Type = ins.Type, Type2 = ins.Type2 },
                    Waypoints  = new List<Database.Models.GridEntry>(),  // seed waypoint arrives via GridEntryInserts below
                    SpawnCount = 0,
                });
                if (ins.TempId <= _nextTempGridId)
                    _nextTempGridId = ins.TempId - 1;
            }

            // Pending inserts — add each temp waypoint to every referring spawn's list and
            // to the matching ZoneGrid (orphan grids only reach here via the latter).
            foreach (var kv in buffer.GridEntryInserts)
            {
                var ins = kv.Value;
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    if (sp.Record.Spawn.PathGrid != ins.GridId) continue;
                    if (sp.Record.Waypoints.Any(w => w.GridId == ins.GridId && w.Number == ins.Number))
                        continue;
                    sp.Record.Waypoints.Add(new Database.Models.GridEntry
                    {
                        GridId      = ins.GridId,
                        Number      = ins.Number,
                        X           = ins.X,
                        Y           = ins.Y,
                        Z           = ins.Z,
                        Heading     = ins.Heading,
                        Pause       = ins.Pause,
                        Centerpoint = ins.Centerpoint,
                    });
                }
                foreach (var zg in ZoneGrids)
                {
                    if (zg.Grid == null || zg.Grid.Id != ins.GridId) continue;
                    if (zg.Waypoints.Any(w => w.GridId == ins.GridId && w.Number == ins.Number))
                        continue;
                    zg.Waypoints.Add(new Database.Models.GridEntry
                    {
                        GridId      = ins.GridId,
                        Number      = ins.Number,
                        X           = ins.X,
                        Y           = ins.Y,
                        Z           = ins.Z,
                        Heading     = ins.Heading,
                        Pause       = ins.Pause,
                        Centerpoint = ins.Centerpoint,
                    });
                }
            }

            // Pending deletes — remove the row from every referring spawn's list AND from
            // ZoneGrids so orphan-grid deletes render correctly.
            foreach (var kv in buffer.GridEntryDeletes)
            {
                var del = kv.Value;
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    sp.Record.Waypoints.RemoveAll(w =>
                        w.GridId == del.GridId && w.Number == del.Number);
                }
                foreach (var zg in ZoneGrids)
                {
                    zg.Waypoints.RemoveAll(w =>
                        w.GridId == del.GridId && w.Number == del.Number);
                }
            }

            foreach (var id in buffer.ZonePointDeletes) ZonePointManager.Remove(id);
            foreach (var insert in buffer.ZonePointInserts.Values)
            {
                ZonePointManager.ReserveTempId(insert.TempId);
                if (ZonePointManager.ZonePoints.All(p => p.Row.Id != insert.TempId))
                    ZonePointManager.Add(new ZonePoint(EditSystem.ZonePointInsertAction.RowOf(insert)));
            }

            foreach (var kv in buffer.ZonePoints)
            {
                // Incoming rows (owned by other zones) can also carry pending heading edits,
                // so check both lists via AllPoints().
                var zp = ZonePointManager.AllPoints().FirstOrDefault(p => p.Row.Id == kv.Key);
                if (zp == null) continue;
                var e = kv.Value;

                // v2 → v3 migration: earlier buffers stored only position + size, so the
                // scalar Original* fields deserialise as zero/null. Seed them from the live
                // row now so any future field-edit's revert-to-baseline check has real values
                // to compare against. Also copy the live row into Current* for fields the
                // v2 buffer didn't know about — otherwise the commit would blank them out.
                if (!e.ScalarOriginalsSeeded)
                {
                    e.OriginalHeading       = zp.OriginalHeading;
                    e.OriginalTargetZone    = zp.OriginalTargetZone;
                    e.OriginalTargetX       = zp.OriginalTargetX;
                    e.OriginalTargetY       = zp.OriginalTargetY;
                    e.OriginalTargetZ       = zp.OriginalTargetZ;
                    e.OriginalUseNewZoning  = zp.OriginalUseNewZoning;
                    e.OriginalMinVert       = zp.OriginalMinVert;
                    e.OriginalMaxVert       = zp.OriginalMaxVert;
                    e.OriginalCenterPoint   = zp.OriginalCenterPoint;
                    e.OriginalKeepX         = zp.OriginalKeepX;
                    e.OriginalKeepY         = zp.OriginalKeepY;
                    e.OriginalKeepZ         = zp.OriginalKeepZ;

                    e.CurrentHeading        = zp.OriginalHeading;
                    e.CurrentTargetZone     = zp.OriginalTargetZone;
                    e.CurrentTargetX        = zp.OriginalTargetX;
                    e.CurrentTargetY        = zp.OriginalTargetY;
                    e.CurrentTargetZ        = zp.OriginalTargetZ;
                    e.CurrentUseNewZoning   = zp.OriginalUseNewZoning;
                    e.CurrentMinVert        = zp.OriginalMinVert;
                    e.CurrentMaxVert        = zp.OriginalMaxVert;
                    e.CurrentCenterPoint    = zp.OriginalCenterPoint;
                    e.CurrentKeepX          = zp.OriginalKeepX;
                    e.CurrentKeepY          = zp.OriginalKeepY;
                    e.CurrentKeepZ          = zp.OriginalKeepZ;

                    e.ScalarOriginalsSeeded = true;
                }

                var scenePos = new Vector3(e.CurrentY, e.CurrentX, e.CurrentZ);
                zp.MarkMoved(scenePos);
                zp.MarkResized(e.CurrentZrange, e.CurrentMaxZDiff);
                // Apply scalar Current* into the live row so the inspector opens with the
                // recovered values, not the DB baseline.
                zp.SetHeading(e.CurrentHeading);
                zp.SetTargetZone(e.CurrentTargetZone);
                zp.SetTargetX(e.CurrentTargetX);
                zp.SetTargetY(e.CurrentTargetY);
                zp.SetTargetZ(e.CurrentTargetZ);
                zp.SetUseNewZoning(e.CurrentUseNewZoning);
                zp.SetMinVert(e.CurrentMinVert);
                zp.SetMaxVert(e.CurrentMaxVert);
                zp.SetCenterPoint(e.CurrentCenterPoint);
                zp.SetKeepX(e.CurrentKeepX);
                zp.SetKeepY(e.CurrentKeepY);
                zp.SetKeepZ(e.CurrentKeepZ);
            }

            RestoreDoors(buffer);
            RestoreAreas(buffer);

            PendingBuffer = buffer;
            BufferChanged?.Invoke();
            // No MarkBufferDirty — buffer is already on disk from the previous session.
        }

        // Wipes the current buffer + on-disk file. Restores all dirty spawns to their
        // original position/heading via SpawnPoint.Revert(). Waypoints don't have a
        // per-object Revert() — they're shared across spawns — so we restore each
        // GridEntry field-by-field from the buffer's Original* snapshot before the
        // buffer is cleared.
        public void DiscardPendingBuffer()
        {
            if (PendingBuffer == null) return;

            // Removed NPCs first: they come back with their unsaved change, which has to be
            // taken back below. The ids are copied because bringing one back changes the list.
            foreach (var id in PendingBuffer.SpawnDeletes.Keys.ToList())
                EditSystem.SpawnDeleteAction.BringBack(this, id);

            // Restore pathgrid (SpawnPoint.Revert only handles position + heading — pathgrid
            // is tracked on Record.Spawn and mutated in-place by SpawnPathGridAction). Must
            // run BEFORE the generic Revert loop because the two are orthogonal — pathgrid
            // has no IsDirty flag on SpawnPoint.
            foreach (var edit in PendingBuffer.Spawns.Values)
            {
                if (edit.CurrentPathGrid == edit.OriginalPathGrid) continue;
                var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == edit.SpawnId);
                if (sp == null) continue;
                sp.Record.Spawn.PathGrid = edit.OriginalPathGrid;
                RefreshSpawnWaypointsFromZoneGrids(sp, edit.OriginalPathGrid);
            }

            foreach (var sp in SpawnManager.SpawnPoints)
                if (sp.IsDirty) sp.Revert();
            foreach (var id in PendingBuffer.ZonePointInserts.Keys) ZonePointManager.Remove(id);
            foreach (var id in PendingBuffer.ZonePointDeletes) ZonePointManager.BringBack(id);
            foreach (var zp in ZonePointManager.AllPoints())
                if (zp.IsDirty) zp.Revert();

            // Pending spawn inserts — detach the temp SpawnPoint from every scene
            // register. Snapshot the ids first because DetachPendingInsertSpawn mutates
            // SpawnManager.SpawnPoints.
            var pendingInsertIds = PendingBuffer.SpawnInserts.Keys.ToList();
            foreach (var id in pendingInsertIds)
            {
                var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == id);
                if (sp != null) DetachPendingInsertSpawn(sp);
            }

            // Waypoint revert — GridWaypointMoveAction/GridEntryFieldEditAction mutate
            // sp.Record.Waypoints (and ZoneGrids.Waypoints) in place, so without these
            // loops the polyline stays at the moved position after Discard.
            foreach (var edit in PendingBuffer.GridEntries.Values)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    foreach (var wp in sp.Record.Waypoints)
                    {
                        if (wp.GridId != edit.GridId || wp.Number != edit.Number) continue;
                        wp.X          = edit.OriginalX;
                        wp.Y          = edit.OriginalY;
                        wp.Z          = edit.OriginalZ;
                        wp.Heading    = edit.OriginalHeading;
                        wp.Pause      = edit.OriginalPause;
                        wp.Centerpoint = edit.OriginalCenterpoint;
                    }
                }
                foreach (var zg in ZoneGrids)
                {
                    foreach (var wp in zg.Waypoints)
                    {
                        if (wp.GridId != edit.GridId || wp.Number != edit.Number) continue;
                        wp.X          = edit.OriginalX;
                        wp.Y          = edit.OriginalY;
                        wp.Z          = edit.OriginalZ;
                        wp.Heading    = edit.OriginalHeading;
                        wp.Pause      = edit.OriginalPause;
                        wp.Centerpoint = edit.OriginalCenterpoint;
                    }
                }
            }

            // Grid metadata revert — same in-place mutation as waypoints.
            foreach (var edit in PendingBuffer.Grids.Values)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    var g = sp.Record.Grid;
                    if (g == null || g.Id != edit.Id || g.ZoneId != edit.ZoneId) continue;
                    g.Type  = edit.OriginalType;
                    g.Type2 = edit.OriginalType2;
                }
                foreach (var zg in ZoneGrids)
                {
                    if (zg.Grid == null || zg.Grid.Id != edit.Id || zg.Grid.ZoneId != edit.ZoneId) continue;
                    zg.Grid.Type  = edit.OriginalType;
                    zg.Grid.Type2 = edit.OriginalType2;
                }
            }

            // Pending inserts — pop the temp waypoints out of every spawn's list AND every
            // ZoneGrid so the polyline collapses back to the DB-known state.
            foreach (var ins in PendingBuffer.GridEntryInserts.Values)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    sp.Record.Waypoints.RemoveAll(w =>
                        w.GridId == ins.GridId && w.Number == ins.Number);
                }
                foreach (var zg in ZoneGrids)
                {
                    zg.Waypoints.RemoveAll(w =>
                        w.GridId == ins.GridId && w.Number == ins.Number);
                }
            }

            // Pending whole-grid inserts — drop each temp ZoneGridRecord from the scene.
            // (GridEntryInserts loop above already stripped any seed waypoints referring
            // to these temp ids.)
            foreach (var ins in PendingBuffer.GridInserts.Values)
            {
                ZoneGrids.RemoveAll(g => g.Grid != null && g.Grid.Id == ins.TempId);
                if (SelectedGridId == ins.TempId)
                {
                    SelectedGridId = null;
                    GridSelectedChanged?.Invoke(null);
                }
            }

            // Pending deletes — re-insert the snapshot rows so they render again until
            // the user re-issues the delete.
            foreach (var del in PendingBuffer.GridEntryDeletes.Values)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    if (sp.Record.Spawn.PathGrid != del.GridId) continue;
                    if (sp.Record.Waypoints.Any(w => w.GridId == del.GridId && w.Number == del.Number))
                        continue;
                    sp.Record.Waypoints.Add(new Database.Models.GridEntry
                    {
                        GridId      = del.GridId,
                        Number      = del.Number,
                        X           = del.X,
                        Y           = del.Y,
                        Z           = del.Z,
                        Heading     = del.Heading,
                        Pause       = del.Pause,
                        Centerpoint = del.Centerpoint,
                    });
                }
                foreach (var zg in ZoneGrids)
                {
                    if (zg.Grid == null || zg.Grid.Id != del.GridId) continue;
                    if (zg.Waypoints.Any(w => w.GridId == del.GridId && w.Number == del.Number))
                        continue;
                    zg.Waypoints.Add(new Database.Models.GridEntry
                    {
                        GridId      = del.GridId,
                        Number      = del.Number,
                        X           = del.X,
                        Y           = del.Y,
                        Z           = del.Z,
                        Heading     = del.Heading,
                        Pause       = del.Pause,
                        Centerpoint = del.Centerpoint,
                    });
                }
            }

            TakeBackDoors();
            TakeBackAreas();

            // Replaced grids last, because the loops above work on the new waypoints.
            foreach (var r in PendingBuffer.GridRewrites.Values)
                GridRewriteAction.SetInScene(this, r.GridId, r.ZoneId, r.Original, r.OriginalType);

            // Restore on-scene AniModelInstance for any NPC that had visual edits — the
            // per-field revert loops above only touch the buffer + spawn records; the
            // AniModel (texture/helm/face-baked material variants and race/gender chr
            // codes) needs an explicit rebuild against the DB-baseline NpcType stored on
            // sp.Record.Entries. Otherwise Discard leaves the scene showing the edited
            // face/helm/texture/race/gender even though the buffer is empty.
            var npcIdsWithEdits = PendingBuffer.Npcs.Keys.ToList();
            foreach (var npcId in npcIdsWithEdits)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                {
                    // Match on the focused entry (what's actually visible in scene), not
                    // the highest-Chance entry — the user may have cycled focus onto a
                    // lower-Chance sibling and edited it.
                    var focused = sp.FocusedNpc;
                    if (focused == null || focused.Id != npcId) continue;

                    SpawnManager.RebuildInstanceForNpc(sp, NpcTypeToMinimalFull(focused),
                        Engine, CharacterModels, _modelCache, _availableModels, LastModelLoaded, CurrentZoneName);
                }
            }

            EditBufferManager.DeleteForZone(PendingBuffer.Zone);
            PendingBuffer = new EditBuffer { Zone = CurrentZoneName, CreatedAt = DateTime.UtcNow };
            _bufferDirty = false;
            BufferChanged?.Invoke();
        }

        // OpenTK.NETCore ships a stub OpenTK.Icon.ExtractAssociatedIcon (IL is just `ldnull; ret`)
        // and OpenTK.Icon has no public ctor, so we build one from a raw HICON via
        // reflection. ExtractIconW pulls the first icon group out of the exe (which
        // <ApplicationIcon> already embedded), giving us a 32x32 HICON. WM_SETICON via
        // WinGLNative.set_Icon takes it from there and Windows scales for the 16x16 taskbar slot.
        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr ExtractIconW(IntPtr hInst, string pszExeFileName, uint nIconIndex);

        void TrySetWindowIcon()
        {
            try
            {
                var exePath = System.IO.Path.Combine(AppContext.BaseDirectory, "VisualEQ.exe");
                if (!System.IO.File.Exists(exePath)) return;

                var hicon = ExtractIconW(IntPtr.Zero, exePath, 0);
                if (hicon == IntPtr.Zero || hicon == new IntPtr(1)) return;

                var iconType = typeof(OpenTK.Icon);
                var icon = (OpenTK.Icon)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(iconType);
                iconType.GetField("handle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(icon, hicon);
                iconType.GetField("<Width>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(icon, 32);
                iconType.GetField("<Height>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(icon, 32);

                Engine.Icon = icon;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Failed to set window icon: {ex.Message}");
            }
        }

        public Controller(AppSettings settings)
        {
            Settings = settings;

            OpenClient();

            if (!string.IsNullOrEmpty(settings.Database?.Server) &&
                !string.IsNullOrEmpty(settings.Database?.Database))
            {
                DbFactory = new MySqlConnectionFactory(settings.Database);
                ReferenceData = new SpawnSystem.ReferenceDataCache(DbFactory);
            }

            // The taskbar/window otherwise show dotnet.exe's default icon because we launch
            // via `dotnet exec VisualEQ.dll` — the OS sees dotnet.exe as the process host
            // and never consults the apphost exe's embedded icon. Pull it out of VisualEQ.exe
            // (which sits next to the dll thanks to <OutputType>Exe</OutputType>) and hand it
            // to GameWindow so WM_SETICON overrides the taskbar entry. Failure is non-fatal —
            // a missing icon shouldn't stop the app from launching.
            TrySetWindowIcon();

            Engine.UpdateFrame += (s, e) =>
            {
                Views.ForEach(view => view.Update(Engine.Gui));
                UpdateSpawnMarkers();
                UpdatePathGrids();
                UpdateAreas();
                UpdateZonePoints();
                UpdateDoors();
                FlushBufferIfNeeded();
            };
            modelSelector = new ModelSelector(Engine, CharacterModels);
            modelSelector.EditModeEnabled = Settings.EditModeEnabled;
            Engine.Controller = this;

            // Forward model selection to SpawnManager.
            modelSelector.OnSelectionChanged += SpawnManager.Select;
            ZonePointManager.ZonePointSelected += _ => _landingShown = null;

            // Keep ModelSelector in sync with the mode toggle.
            EditModeChanged += enabled => modelSelector.EditModeEnabled = enabled;

            // Turn a completed drag into a SpawnMoveAction and apply it. In 5.4 this will
            // also push onto the undo stack.
            modelSelector.OnDragCompleted += HandleDragCompleted;

            SetUpDoors();
            SetUpAreas();

            // Waypoint editor mirrors the same wiring.
            Engine.WaypointEditor.EditModeEnabled = Settings.EditModeEnabled;
            EditModeChanged += enabled => Engine.WaypointEditor.EditModeEnabled = enabled;
            Engine.WaypointEditor.OnDragCompleted += HandleWaypointDragCompleted;

            // Zone-point editor mirrors the same wiring pattern.
            Engine.ZonePointEditor.EditModeEnabled = Settings.EditModeEnabled;
            EditModeChanged += enabled => Engine.ZonePointEditor.EditModeEnabled = enabled;
            Engine.ZonePointEditor.OnZonePointClicked += HandleZonePointClicked;
            Engine.ZonePointEditor.OnDragCompleted += HandleZonePointDragCompleted;
            // Lookup delegate: hands the editor a live view of the row + apply callbacks.
            // The editor never touches the domain model directly — keeps EngineCore
            // agnostic of ZonePointSystem types.
            Engine.ZonePointEditor.SetLookup(id =>
            {
                var zp = ZonePointManager.AllPoints().FirstOrDefault(z => z.Row.Id == id);
                if (zp == null) return null;

                // Incoming rows: the spatial anchor in this zone is the landing pad
                // (SceneTarget), and center-drag mutates target_x/y/z — the source coord
                // lives in another zone and is meaningless to drag from here.
                if (zp.IsIncoming)
                {
                    return new Engine.ZonePointEditor.ZonePointDragTarget
                    {
                        Id                = zp.Row.Id,
                        SceneCenter       = zp.SceneTarget,
                        Zrange            = zp.Row.Zrange,
                        MaxZDiff          = zp.Row.MaxZDiff,
                        MinVert           = zp.Row.MinVert,
                        MaxVert           = zp.Row.MaxVert,
                        UseNewZoning      = zp.Row.UseNewZoning,
                        ApplyMove         = scenePos => { zp.SetTargetX(scenePos.Y); zp.SetTargetY(scenePos.X); zp.SetTargetZ(scenePos.Z); },
                        ApplyResize       = null,
                        ApplyPlaneBounds  = null,
                    };
                }

                return new Engine.ZonePointEditor.ZonePointDragTarget
                {
                    Id                = zp.Row.Id,
                    SceneCenter       = zp.SceneCenter,
                    Zrange            = zp.Row.Zrange,
                    MaxZDiff          = zp.Row.MaxZDiff,
                    MinVert           = zp.Row.MinVert,
                    MaxVert           = zp.Row.MaxVert,
                    UseNewZoning      = zp.Row.UseNewZoning,
                    ApplyMove         = scenePos      => zp.MarkMoved(scenePos),
                    ApplyResize       = (zr, mz)      => zp.MarkResized(zr, mz),
                    ApplyPlaneBounds  = (min, max)    => { zp.SetMinVert(min); zp.SetMaxVert(max); },
                };
            });
        }

        void HandleZonePointClicked(int zonePointId)
        {
            ZonePointManager.Select(zonePointId);
        }

        void HandleZonePointDragCompleted(ZonePointEditor.DragResult r)
        {
            var zp = ZonePointManager.AllPoints().FirstOrDefault(z => z.Row.Id == r.ZonePointId);
            if (zp == null) return;

            // Incoming rows: only the center handle is exposed, and it moves the landing
            // coord (target_x/y/z) — not the source coord (which lives in the other zone).
            if (zp.IsIncoming)
            {
                if (r.Kind != ZonePointEditor.HandleKind.Center) return;
                if (Vector3.DistanceSquared(r.FromCenter, r.ToCenter) < 0.0001f) return;
                RecordAction(new EditSystem.ZonePointTargetMoveAction(zp, r.FromCenter, r.ToCenter));
                return;
            }

            switch (r.Kind)
            {
                case ZonePointEditor.HandleKind.Center:
                    if (Vector3.DistanceSquared(r.FromCenter, r.ToCenter) < 0.0001f) return;
                    RecordAction(new EditSystem.ZonePointMoveAction(zp, r.FromCenter, r.ToCenter));
                    break;

                case ZonePointEditor.HandleKind.CornerXmYm:
                case ZonePointEditor.HandleKind.CornerXpYm:
                case ZonePointEditor.HandleKind.CornerXpYp:
                case ZonePointEditor.HandleKind.CornerXmYp:
                case ZonePointEditor.HandleKind.FaceZm:
                case ZonePointEditor.HandleKind.FaceZp:
                    if (r.FromZrange == r.ToZrange && r.FromMaxZDiff == r.ToMaxZDiff) return;
                    RecordAction(new EditSystem.ZonePointResizeAction(zp, r.FromZrange, r.ToZrange, r.FromMaxZDiff, r.ToMaxZDiff));
                    break;

                case ZonePointEditor.HandleKind.PlaneEndMinVert:
                    if (System.Math.Abs(r.FromMinVert - r.ToMinVert) < 0.001f) return;
                    RecordAction(new EditSystem.ZonePointFieldEditAction(
                        zp, EditSystem.ZonePointFieldEditAction.Field.MinVert, r.FromMinVert, r.ToMinVert));
                    break;

                case ZonePointEditor.HandleKind.PlaneEndMaxVert:
                    if (System.Math.Abs(r.FromMaxVert - r.ToMaxVert) < 0.001f) return;
                    RecordAction(new EditSystem.ZonePointFieldEditAction(
                        zp, EditSystem.ZonePointFieldEditAction.Field.MaxVert, r.FromMaxVert, r.ToMaxVert));
                    break;
            }
        }

        void HandleWaypointDragCompleted(int gridId, int number, Vector3 fromScenePos, Vector3 toScenePos)
        {
            if (Vector3.DistanceSquared(fromScenePos, toScenePos) < 0.0001f) return;
            var action = new EditSystem.GridWaypointMoveAction(gridId, number, fromScenePos, toScenePos);
            RecordAction(action);
        }

        void HandleDragCompleted(AniModelInstance instance, Vector3 fromScenePos, Vector3 toScenePos)
        {
            // No-op if the position didn't actually change (surface-stick may snap a drag
            // back onto its starting Z — treat as no-edit).
            if (Vector3.DistanceSquared(fromScenePos, toScenePos) < 0.0001f) return;

            var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Model == instance);
            if (sp == null) return;

            var action = new EditSystem.SpawnMoveAction(sp, fromScenePos, toScenePos);
            RecordAction(action);
        }

        // Apply a NpcEdit's CurrentValues to the load-time NpcType stored on
        // SpawnRecord.Entries[].Npc. Only handles fields NpcType actually carries —
        // race/gender/class/size/texture/helmtexture/face — since those are what
        // SpawnManager.LoadFromRecords consults for model resolution on the next
        // zone reload. Other edited fields (STR/HP/etc.) aren't on NpcType and are
        // re-fetched from DB whenever GetZoneSpawnsFullAsync runs (which happens
        // after our snapshot invalidation forces a refresh).
        static void ApplyCommittedEditToNpcType(Database.Models.NpcType npc, EditSystem.NpcEdit edit)
        {
            foreach (var kv in edit.CurrentValues)
            {
                switch (kv.Key)
                {
                    case "race":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var r)) npc.Race = r;
                        break;
                    case "gender":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var g)) npc.Gender = g;
                        break;
                    case "class":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var c)) npc.Class = c;
                        break;
                    case "size":
                        if (float.TryParse(kv.Value, System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out var sz)) npc.Size = sz;
                        break;
                    case "texture":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var t)) npc.Texture = t;
                        break;
                    case "helmtexture":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var h)) npc.HelmTexture = h;
                        break;
                    case "face":
                        if (int.TryParse(kv.Value, System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out var f)) npc.Face = f;
                        break;
                }
            }
        }

        // Central intake for edit actions. Runs Apply and records for undo. Also called
        // by future action sources (rotation UI, waypoint drag).
        public void RecordAction(IEditAction action)
        {
            action.Apply(this);
            UndoStack.Record(action);
        }

        // Live visual refresh for every scene instance backed by npc_types.id == npcId.
        // Called by the NPC editor's sidebar widget after a visual-affecting field edit
        // (race / gender / size / texture / helmtexture / face) fires. Delegates the
        // per-spawn re-resolution to SpawnManager.RebuildInstanceForNpc; the sidebar's
        // _displayedNpc is the source of the effective post-edit values.
        //
        // Multiple spawns can reference the same npc_types row — this refreshes all of
        // them so a race change on a shared NPC updates every visible copy in one call.
        //
        // Returns true if at least one spawn actually got a new instance (used by the
        // camera-framing hook to decide whether to re-frame after the swap).
        public bool RefreshNpcVisualForNpc(int npcId, VisualEQ.Database.Models.NpcTypeFull effective)
        {
            if (effective == null || _availableModels == null) return false;
            bool anyChanged = false;
            foreach (var sp in SpawnManager.SpawnPoints)
            {
                // Match on the focused entry so an edit to a lower-Chance sibling
                // (currently focused by the sidebar cycler) still repaints its scene
                // model. Spawns focused on a different NPC that happen to share the
                // spawngroup are unaffected — they'll pick up the edit if the user
                // later focuses onto this npcId.
                var focused = sp.FocusedNpc;
                if (focused == null || focused.Id != npcId) continue;

                if (SpawnManager.RebuildInstanceForNpc(sp, effective, Engine, CharacterModels, _modelCache, _availableModels, LastModelLoaded, CurrentZoneName))
                    anyChanged = true;
            }
            return anyChanged;
        }

        // Sidebar cycler → focus change → model swap. Given a spawn whose
        // FocusedEntryIndex just changed, rebuild the AniModel against the DB-baseline
        // NpcType stored on sp.Record.Entries[focus]. Pending buffer overlays for the
        // newly-focused NPC are NOT applied here (parity with the existing loop in
        // ApplyPendingBuffer's revert path); the editor widget will refresh the visual
        // when the user makes the next edit. Must be called on the GL thread — sidebar
        // widget callbacks already run there.
        public bool RefreshSpawnFocus(SpawnSystem.SpawnPoint sp)
        {
            if (sp == null || _availableModels == null) return false;
            var focused = sp.FocusedNpc;
            if (focused == null) return false;
            return SpawnManager.RebuildInstanceForNpc(sp, NpcTypeToMinimalFull(focused),
                Engine, CharacterModels, _modelCache, _availableModels, LastModelLoaded, CurrentZoneName);
        }

        // Wrap a light DB-baseline NpcType (carried on SpawnRecord.Entries) into the
        // minimal NpcTypeFull that SpawnManager.RebuildInstanceForNpc consumes. Only
        // the fields that affect the rendered mesh matter (race / gender / class / size /
        // texture / helm / face); everything else defaults to zero and is unread.
        static Database.Models.NpcTypeFull NpcTypeToMinimalFull(Database.Models.NpcType n) =>
            new Database.Models.NpcTypeFull
            {
                Id          = n.Id,
                Race        = n.Race,
                Gender      = n.Gender,
                Class       = n.Class,
                Size        = n.Size,
                Texture     = n.Texture,
                HelmTexture = n.HelmTexture,
                Face        = n.Face,
            };

        // Public wrappers for hotkey / sidebar button use. Return true if something changed.
        public bool TryUndo()
        {
            var a = UndoStack.Undo(this);
            if (a != null) Console.WriteLine($"[Undo] {a.Description}");
            return a != null;
        }

        public bool TryRedo()
        {
            var a = UndoStack.Redo(this);
            if (a != null) Console.WriteLine($"[Redo] {a.Description}");
            return a != null;
        }

        public event Action SelectionCleared;

        // The panel sets this: whether the selected NPC is what it shows. While it shows a point of the
        // NPC's route, the Delete key must not take the NPC.
        public Func<bool> NpcShown;

        // Set to open the main menu with its settings unfolded.
        public bool OpenSettingsInMenu;

        // Wired to Escape. Clears model selection (which cascades to SpawnManager via the
        // OnSelectionChanged event chain) and everything else that can be picked.
        public void ClearSelection()
        {
            ModelSelector?.ClearSelection();
            Engine?.WaypointEditor?.ClearSelection();
            Engine?.ZonePointEditor?.ClearSelection();
            ZonePointManager?.ClearSelection();
            DoorManager.ClearSelection();
            SelectGrid(null);
            SelectionCleared?.Invoke();
        }

        // Wired to F. Puts the camera face-to-face with the selected spawn using the same
        // wall-aware logic as the sidebar list's click-to-fly. Called by the F hotkey.
        public void FrameSelection()
        {
            if (DoorManager.Selected != null) { FrameDoor(DoorManager.Selected); return; }
            var sp = SpawnManager.Selected;
            if (sp == null) return;

            // From far enough to see all of it: a dragon is many times wider than a human.
            var mesh = sp.Model.Model;
            var widest = mesh == null ? 0f : Math.Max(mesh.AuthoredHeight,
                Math.Max(mesh.AuthoredMaxX - mesh.AuthoredMinX, mesh.AuthoredMaxY - mesh.AuthoredMinY));
            var preferredDistance = Math.Max(20f, widest * sp.Model.Scale * 1.2f);
            const float MinDistance = 5f;
            const float HeadHeight = 6f;
            const float CastHeight = 3f;
            const float WallPadding = 2f;

            var basePos = sp.Model.Position;
            var forward = Vector3.Normalize(Vector3.Transform(new Vector3(0, 1, 0), sp.Model.Rotation));

            var distance = preferredDistance;
            if (Collider != null)
            {
                var castOrigin = basePos + new Vector3(0, 0, CastHeight);
                var hit = Collider.FindIntersection(castOrigin, forward);
                if (hit.HasValue)
                {
                    var hitDist = (hit.Value.Item2 - castOrigin).Length();
                    if (hitDist < preferredDistance)
                        distance = Math.Max(hitDist - WallPadding, MinDistance);
                }
            }

            Camera.Position = basePos + forward * distance;
            Camera.LookAt(basePos + new Vector3(0, 0, HeadHeight));
        }

        // Zone-point analogue of FrameSelection — flies the camera to look at the currently
        // selected zone point's center handle from a comfortable distance. No wall-cast
        // shortening: zone-point centers can sit inside geometry (fall-through triggers) and
        // clamping to the near wall would leave the camera in the floor.
        public void FrameZonePointSelection()
        {
            var zp = ZonePointManager.Selected;
            if (zp == null) return;

            var forward = Vector3.Normalize(Vector3.Transform(new Vector3(0, 1, 0), Camera.LookRotation));
            // Incoming rows' spatial anchor is the landing pad at SceneTarget (not the
            // source coord, which is in another zone anyway).
            var anchor  = zp.IsIncoming ? zp.SceneTarget : zp.SceneCenter;
            anchor = SomewhereInZone(anchor);
            Camera.Position = anchor - forward * 60f + new Vector3(0, 0, 20f);
            Camera.LookAt(anchor);
        }

        // 999999 means "anywhere", not a place: the middle of the zone on that axis.
        Vector3 SomewhereInZone(Vector3 place)
        {
            var bounds = Engine.ZoneBounds;
            var middle = bounds.HasValue ? (bounds.Value.Min + bounds.Value.Max) * 0.5f : Vector3.Zero;
            float Place(float at, float mid) => ZonePointSystem.ZonePointWildcards.IsWildcard(at) ? mid : at;
            return new Vector3(Place(place.X, middle.X), Place(place.Y, middle.Y), Place(place.Z, middle.Z));
        }

        // ─── From one end of a zone line to the other ────────────────────────────────

        // The end to show once its zone is open.
        sealed class LineEnd
        {
            public string From, Zone;
            public int LineId;
            public bool IsLanding;
            public Vector3 At, Facing;
            public bool Roughly;      // LandsAlongWall
            public bool NotSaved;
        }
        LineEnd _nextEnd;

        // The zone that the start screen has to open next, instead of showing its list.
        public string NextZone => _nextEnd?.Zone;
        public void ForgetNextZone() => _nextEnd = null;

        // The line of this zone whose landing the camera was sent to.
        ZonePoint _landingShown;
        public bool LandingShown(ZonePoint zp) => ReferenceEquals(_landingShown, zp);

        // One line for the bottom bar.
        public event Action<string> Note;

        // Players land anywhere along a long line, so the height in the row can be off at the place shown.
        static bool LandsAlongWall(ZonePoint zp) => zp.Row.UseNewZoning != 0 && (zp.KeepsX || zp.KeepsY);

        // From a line to where its players land and back, also when that is in another zone.
        public void GoToOtherEnd(ZonePoint zp)
        {
            if (!zp.IsIncoming && zp.SameZone)
            {
                if (LandingShown(zp))
                {
                    _landingShown = null;
                    FrameZonePointSelection();
                    return;
                }
                _landingShown = zp;
                LookAtLanding(zp.SceneLanding, zp.SceneFacing, LandsAlongWall(zp));
                return;
            }
            _nextEnd = zp.IsIncoming
                ? new LineEnd { Zone = zp.Row.Zone, LineId = zp.Row.Id }
                : new LineEnd
                {
                    From = zp.Row.Zone, Zone = zp.Row.TargetZone, LineId = zp.Row.Id, IsLanding = true, At = zp.SceneLanding, Facing = zp.SceneFacing,
                    Roughly = LandsAlongWall(zp), NotSaved = zp.LandingNotSaved,
                };
            RequestClearCurrentZone();
        }

        // The zone that GoToOtherEnd asked for is open.
        public void ShowNextEnd()
        {
            var end = _nextEnd;
            _nextEnd = null;
            if (end == null || !string.Equals(end.Zone, CurrentZoneName, StringComparison.OrdinalIgnoreCase)) return;

            var line = (end.IsLanding ? ZonePointManager.IncomingPoints : ZonePointManager.ZonePoints).FirstOrDefault(z => z.Row.Id == end.LineId);
            if (!end.IsLanding)
            {
                if (line == null) return;
                ZonePointManager.Select(line);
                FrameZonePointSelection();
                return;
            }
            // This zone has the saved landing, which would be the wrong one to pick.
            if (end.NotSaved) Note?.Invoke($"Players will land here once you save {end.From}");
            else if (line != null) ZonePointManager.Select(line);
            LookAtLanding(end.At, end.Facing, end.Roughly);
        }

        // From behind the player, the way they face.
        void LookAtLanding(Vector3 at, Vector3 facing, bool roughly)
        {
            at = SomewhereInZone(at);
            if (roughly && Collider != null && Engine.ZoneBounds.HasValue)
            {
                // The floor at about the landing's height, or else the ground as seen from the sky: starting
                // there would find the roof of a gate first.
                var floor = Collider.FindIntersection(at + new Vector3(0, 0, 10f), new Vector3(0, 0, -1));
                if (!floor.HasValue || at.Z - floor.Value.Item2.Z > 50f)
                    floor = Collider.FindIntersection(new Vector3(at.X, at.Y, Engine.ZoneBounds.Value.Max.Z + 10f), new Vector3(0, 0, -1));
                if (floor.HasValue) at.Z = floor.Value.Item2.Z;
            }
            LookAlong(at, new[] { at + facing * 10f });
        }

        // Grid analogue of FrameSelection — flies the camera to the first waypoint of the
        // grid picked in the Grid List. Without this, picking a grid with no spawn on it
        // (an orphan) left the camera where it was, so its path was usually drawn out of
        // view. Stands behind waypoint 1, opposite the direction of waypoint 2, so the
        // camera looks down the path; a wall behind the waypoint pulls the camera in, the
        // same as FrameSelection, because the path lines are depth-tested.
        public void FrameGridSelection()
        {
            if (!SelectedGridId.HasValue) return;
            var zg = ZoneGrids.FirstOrDefault(g => g.Grid != null && g.Grid.Id == SelectedGridId.Value);
            if (zg == null || zg.Waypoints.Count == 0) return;

            var waypoints = zg.Waypoints.OrderBy(w => w.Number).Select(g => new Vector3(g.Y, g.X, g.Z)).ToList();
            LookAlong(waypoints[0], waypoints.Skip(1));
        }

        // Selects one end of a stretch that Grid Health lists, and looks from there to the other end.
        public void GoToStretch(int gridId, int number, int otherNumber)
        {
            SelectGrid(gridId);
            var waypoints = ZoneGrids.FirstOrDefault(g => g.Grid.Id == gridId)?.Waypoints;
            var here = waypoints?.FirstOrDefault(w => w.Number == number);
            var there = waypoints?.FirstOrDefault(w => w.Number == otherNumber);
            if (here == null || there == null) return;

            var at = new Vector3(here.Y, here.X, here.Z);
            Engine.WaypointEditor.Select(new Engine.WaypointEditor.Handle { GridId = gridId, Number = number, ScenePos = at });
            LookAlong(at, new[] { new Vector3(there.Y, there.X, there.Z) });
        }

        // Looks along the part of a stretch that has no way, from where the NPC leaves the walkable ground.
        public void GoToNoWay(int gridId, int from, int to)
        {
            GoToStretch(gridId, from, to);
            var waypoints = ZoneGrids.FirstOrDefault(g => g.Grid.Id == gridId)?.Waypoints;
            var a = waypoints?.FirstOrDefault(w => w.Number == from);
            var b = waypoints?.FirstOrDefault(w => w.Number == to);
            var path = a == null || b == null ? null : _npcPaths?.Find(new Vector3(a.X, a.Y, a.Z), new Vector3(b.X, b.Y, b.Z));
            if (path == null || path.LostAt < 0) return;
            var scene = path.Points.Skip(path.LostAt).Select(p => new Vector3(p.Y, p.X, p.Z)).ToList();
            LookAlong(scene[0], scene.Skip(1));
        }

        // Scene coordinates.
        void LookAlong(Vector3 basePos, IEnumerable<Vector3> next)
        {
            const float PreferredDistance = 40f;
            const float MinDistance = 5f;
            const float EyeHeight = 15f;
            const float CastHeight = 3f;
            const float WallPadding = 2f;

            // Back away from the first waypoint that is not on top of this one. A grid
            // with a single waypoint (or all at one spot) keeps the current view direction.
            var back = Vector3.Zero;
            foreach (var p in next)
            {
                var d = basePos - p;
                d.Z = 0;
                if (d.LengthSquared() > 1f) { back = Vector3.Normalize(d); break; }
            }
            if (back == Vector3.Zero)
            {
                back = -Vector3.Transform(new Vector3(0, 1, 0), Camera.LookRotation);
                back.Z = 0;
                back = back.LengthSquared() > 0.0001f ? Vector3.Normalize(back) : new Vector3(0, -1, 0);
            }

            var distance = PreferredDistance;
            if (Collider != null)
            {
                var castOrigin = basePos + new Vector3(0, 0, CastHeight);
                var hit = Collider.FindIntersection(castOrigin, back);
                if (hit.HasValue)
                {
                    var hitDist = (hit.Value.Item2 - castOrigin).Length();
                    if (hitDist < PreferredDistance)
                        distance = Math.Max(hitDist - WallPadding, MinDistance);
                }
            }

            Camera.Position = basePos + back * distance + new Vector3(0, 0, EyeHeight * distance / PreferredDistance);
            Camera.LookAt(basePos);
        }

        // Fires a Task that writes the buffer to the DB in a single transaction. The
        // sidebar's commit dialog owns the Task and polls it; this method just returns it
        // so the widget can display progress. Returns null if there's nothing to commit
        // or the DB isn't configured.
        public Task<EditSystem.EditCommitter.Result> CommitPendingChangesAsync()
        {
            if (PendingBuffer == null || PendingBuffer.IsEmpty) return null;
            if (DbFactory == null)
            {
                return Task.FromResult(new EditSystem.EditCommitter.Result
                {
                    Success = false,
                    Error   = "No database connection is configured. Open Settings to configure it."
                });
            }

            var bufferSnapshot = PendingBuffer;
            var zoneName = CurrentZoneName;
            return Task.Run(() => EditSystem.EditCommitter.CommitAsync(bufferSnapshot, zoneName, DbFactory));
        }

        // Called by the sidebar after a successful commit. Clears the buffer + undo stack
        // and drops the on-disk file. Kept separate from CommitPendingChangesAsync so the
        // sidebar can show the result dialog before wiping state.
        public void OnCommitSucceeded()
        {
            OnCommitSucceeded(null);
        }

        // Overload that also stitches DB-assigned AUTO_INCREMENT ids back onto pending-
        // insert ZonePoints (whose Row.Id was previously a negative temp id). Rows the
        // user was editing keep their (now-real) identity, so undo history for post-
        // commit field-edits remains coherent. Also drops any deleted rows from the
        // in-memory manager list.
        public void OnCommitSucceeded(EditSystem.EditCommitter.Result result)
        {
            if (PendingBuffer != null && !string.IsNullOrEmpty(PendingBuffer.Zone))
                EditSystem.EditBufferManager.DeleteForZone(PendingBuffer.Zone);

            // Before new rows get their real ids below, because the buffer has the temp ones.
            if (PendingBuffer != null)
            {
                foreach (var sp in SpawnManager.SpawnPoints)
                    if (PendingBuffer.Spawns.ContainsKey(sp.Record.Spawn.Id) ||
                        PendingBuffer.SpawnInserts.ContainsKey(sp.Record.Spawn.Id))
                        sp.MarkSaved();
                foreach (var zp in ZonePointManager.AllPoints())
                    if (PendingBuffer.ZonePoints.ContainsKey(zp.Row.Id) ||
                        PendingBuffer.ZonePointInserts.ContainsKey(zp.Row.Id))
                        zp.MarkSaved();
            }

            KeepSavedDoors(result?.DoorIds);

            if (result != null)
            {
                if (result.InsertedIdMap != null)
                {
                    foreach (var kv in result.InsertedIdMap)
                    {
                        var zp = ZonePointManager.ZonePoints.FirstOrDefault(z => z.Row.Id == kv.Key);
                        if (zp != null) zp.Row.Id = kv.Value;
                    }
                }
                // Deletes were already applied in-memory when the DeleteAction ran; no
                // scene mutation needed here.

                // Spawn inserts: remap the negative temp spawn2 ids on in-memory
                // SpawnPoints (and their SpawnRecord.Spawn.Id) to the AUTO_INCREMENT ids
                // returned by the commit. Also stamps the resolved spawngroup id back on
                // Spawn.SpawnGroupId so any post-commit UPDATE (a subsequent move) targets
                // the correct row. Undo entries for post-commit edits stay coherent
                // because they look up by the (now-real) id.
                if (result.SpawnInsertedIdMap != null)
                {
                    foreach (var kv in result.SpawnInsertedIdMap)
                    {
                        var sp = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == kv.Key);
                        if (sp == null) continue;
                        sp.Record.Spawn.Id = kv.Value.SpawnId;
                        sp.Record.Spawn.SpawnGroupId = kv.Value.SpawnGroupId;
                        KeepAreaOfNew(kv.Key, kv.Value.SpawnGroupId);
                        // Update child spawnentry rows' SpawnGroupId too — kept in sync
                        // so the sidebar's "Spawngroup entries" list reflects the
                        // real group id post-commit.
                        foreach (var e in sp.Record.Entries)
                            e.Entry.SpawnGroupId = kv.Value.SpawnGroupId;
                    }
                }

                // Grid inserts get real ids assigned during commit. Simpler than remapping
                // every ZoneGridRecord/waypoint that referenced a temp id: reload the whole
                // Grid List from DB. Cheap (small table), keeps the Grid List and any
                // subsequent selection coherent. Clear any dangling temp-id selection.
                if (result.GridInsertsWritten > 0)
                {
                    if (SelectedGridId.HasValue && SelectedGridId.Value < 0)
                    {
                        SelectedGridId = null;
                        GridSelectedChanged?.Invoke(null);
                    }
                    LoadZoneGridsSync(CurrentZoneName);
                }

                // A trilogy_zone_points write in the current zone changes rows that other
                // zones' snapshots have cached under ZonePointsIncoming (their landing pads
                // for planes we own) and PeerZoneRows (sandwich-detector peer sets). Those
                // are separate object instances from the current zone's live rows, so an
                // edit here does not mutate them — a re-visit would show stale target coords
                // (e.g. a wildcard 999999 the user just fixed). Drop the zone-point row
                // lists on every cached snapshot so the next LoadZonePointsSync re-queries.
                // Spawn/grid caches and geometry stay put; the zone-point queries are tiny.
                if (result.ZonePointRowsWritten > 0 ||
                    result.ZonePointInsertsWritten > 0 ||
                    result.ZonePointDeletesWritten > 0)
                {
                    int invalidated = 0;
                    foreach (var kv in _zoneSnapshots)
                    {
                        var s = kv.Value;
                        if (s.ZonePointsOutgoing == null &&
                            s.ZonePointsIncoming == null &&
                            s.PeerZoneRows == null)
                            continue;
                        s.ZonePointsOutgoing = null;
                        s.ZonePointsIncoming = null;
                        s.PeerZoneRows       = null;
                        invalidated++;
                    }
                    if (invalidated > 0)
                        Console.WriteLine($"[Controller] Zone-point row cache invalidated on {invalidated} snapshot(s) after commit.");
                }

                // NPC field commits mutate npc_types rows that live inside every
                // snapshot's SpawnRecords (each SpawnRecord.Entries[].Npc holds the
                // NpcType fetched at load time). An npc_types row can be referenced by
                // spawns in multiple zones, so we can't scope this to just the current
                // zone — drop SpawnRecords on every cached snapshot so the next zone
                // load re-queries and gets the committed values instead of showing the
                // pre-commit face/helm/texture/race/gender.
                if (result.NpcRowsWritten > 0)
                {
                    // 1. Apply the just-committed field values back to every live
                    //    sp.Record.Entries[].Npc for THIS zone. Widgets only mutate the
                    //    sidebar's _displayedNpc clone, never the load-time NpcType on
                    //    SpawnRecord. Without this pass, F10's CaptureZoneSnapshot would
                    //    re-capture stale (pre-commit) records — because it reads from
                    //    SpawnManager.SpawnPoints — and the next zone re-visit would
                    //    restore the snapshot with the pre-commit values. Only the
                    //    fields NpcType actually carries are updated (race/gender/size/
                    //    texture/helmtexture/face — the visual-affecting set that drives
                    //    model resolution on reload).
                    if (PendingBuffer != null)
                    {
                        foreach (var kv in PendingBuffer.Npcs)
                        {
                            var npcId = kv.Key;
                            var edit  = kv.Value;
                            foreach (var sp in SpawnManager.SpawnPoints)
                            {
                                foreach (var entry in sp.Record.Entries)
                                {
                                    if (entry.Npc == null || entry.Npc.Id != npcId) continue;
                                    ApplyCommittedEditToNpcType(entry.Npc, edit);
                                }
                            }
                        }
                    }

                    // 2. Also null SpawnRecords on cached snapshots for OTHER zones —
                    //    the live-NpcType pass above only reaches spawns in this zone,
                    //    and an npc_types row can be referenced by spawns anywhere.
                    //    Nulling forces the next visit to GetZoneSpawnsFullAsync to
                    //    pull the committed row from DB.
                    int invalidated = 0;
                    foreach (var kv in _zoneSnapshots)
                    {
                        var s = kv.Value;
                        if (s.SpawnRecords == null) continue;
                        s.SpawnRecords = null;
                        invalidated++;
                    }
                    if (invalidated > 0)
                        Console.WriteLine($"[Controller] SpawnRecords cache invalidated on {invalidated} snapshot(s) after NPC commit.");
                }
            }

            // Hidden SpawnPoints held pending-delete rows for revert. After a successful
            // commit those rows are gone from the DB, so drop the in-memory parked copies
            // to release the AniModelInstance references (the underlying AniModel stays
            // shared in _modelCache regardless).
            SpawnManager.HiddenSpawnPoints.Clear();

            PendingBuffer = new EditBuffer
            {
                Zone       = CurrentZoneName,
                CreatedAt  = DateTime.UtcNow,
            };
            _bufferDirty = false;
            UndoStack.Clear();
            BufferChanged?.Invoke();
        }

        public void AddView(BaseView view)
        {
            Views.Add(view);
            view.Setup(Engine.Gui);
        }

        public void RemoveView(BaseView view)
        {
            Views.Remove(view);
            view.Teardown(Engine.Gui);
        }

        public void LoadZone(string name)
        {
            CurrentZoneName = name;

            // Slice 2 cache hit: reuse the previously-built Model instances + collision
            // octree instead of reading the client files and rebuilding either. The Mesh objects'
            // Vao/Buffer GL handles are still valid on the device (ClearScene only clears
            // the C# reference lists, no GL.Delete* runs).
            if (_zoneSnapshots.TryGetValue(name, out var snap) && snap.HasGeometry)
            {
                Engine.RestoreScene(snap.StaticGeometry, snap.Lights, snap.Regions,
                                    snap.Collider, snap.ZoneBounds);
                MarkGeometryRecent(name);
                Console.WriteLine($"[Controller] Zone geometry cache hit for '{name}' — skipped the client files + collision rebuild.");
            }
            else
            {
                Loader.LoadZone(Assets, name, Engine);
                Engine.RebuildCollision();
            }

            // Start with a fresh buffer — the state-machine phase CheckRecovery may replace
            // it with one loaded from disk after prompting the user.
            PendingBuffer = new EditBuffer { Zone = name, CreatedAt = DateTime.UtcNow };
            _bufferDirty = false;
            ZoneChanged?.Invoke(name);

            // Promote to the top of the recent-zones list. Covers every zone-load
            // entry point (menu state machine, CLI arg, LoadZoneFromMenu) since
            // they all funnel through here. Prefetch does NOT call LoadZone —
            // it goes straight to the repositories — so background warms don't
            // pollute the recent list.
            RecordRecentZone(name);
        }

        // Tears down the current zone's scene state so a new zone can be loaded on top.
        // Safe to call when nothing is loaded. Ensures any pending buffer edits are flushed
        // to disk before we drop the reference — protects against losing work on F10.
        public void ClearCurrentZone()
        {
            // Snapshot the current zone's state BEFORE tearing down so a later re-visit
            // can skip the DB round-trips and restore the camera pose. Rows are only
            // captured when the buffer is empty — otherwise the in-memory rows have been
            // mutated relative to DB and re-feeding them would leak edits across reload.
            if (!string.IsNullOrEmpty(CurrentZoneName))
                CaptureZoneSnapshot(CurrentZoneName);

            if (_bufferDirty && PendingBuffer != null && !PendingBuffer.IsEmpty)
                EditBufferManager.SaveForZone(PendingBuffer);
            _bufferDirty = false;
            PendingBuffer = null;
            UndoStack.Clear();

            // Drop selections BEFORE the SpawnPoints list is emptied. Otherwise SpawnManager.
            // Selected keeps a dangling reference and UpdatePathGrids happily renders the
            // dead record's waypoints against the black post-clear scene until a new zone
            // loads. Same story for WaypointEditor's selected handle.
            modelSelector?.ClearSelection();
            Engine.WaypointEditor?.ClearSelection();
            Engine.WaypointEditor?.SetCandidates(System.Array.Empty<Engine.WaypointEditor.Handle>());
            Engine.ZonePointEditor?.SetCandidates(System.Array.Empty<Engine.ZonePointEditor.Handle>());
            // Belt-and-suspenders: some code paths (Escape from the sidebar list) don't
            // route through ModelSelector, so hard-null SpawnManager.Selected too.
            SpawnManager.Select(null);

            // Empty every dynamic line/tri VBO the renderer owns so the last frame's
            // primitives don't render on top of the cleared scene. UpdatePathGrids /
            // UpdateSpawnMarkers / UpdateZonePoints would zero these next frame anyway,
            // but a stale render can flash between clear and next frame boot.
            var emptyLines = System.Array.Empty<(Vector3, Vector3, Vector4)>();
            var emptyTris  = System.Array.Empty<(Vector3, Vector3, Vector3, Vector4)>();
            Engine.SetSpawnMarkerLines(emptyLines);
            Engine.SetPathGridLines(emptyLines);
            Engine.SetZonePointPrimitives(emptyLines, emptyTris);

            ClearDoors();
            ClearAreas();
            Engine.ClearScene();
            CharacterModels.Clear();
            _modelCache.Clear();
            Assets.ReleaseCharacters();
            _availableModels = new Dictionary<string, string>();
            LastModelLoaded = null;
            SpawnManager.SpawnPoints.Clear();
            SpawnManager.HiddenSpawnPoints.Clear();
            ZonePointManager.Clear();
            ZoneShortNames.Clear();
            ZoneGrids.Clear();
            CurrentZoneId = null;
            _nextTempGridId = -1;
            if (SelectedGridId != null)
            {
                SelectedGridId = null;
                GridSelectedChanged?.Invoke(null);
            }
            CurrentZoneName = null;
            ZoneChanged?.Invoke(null);
        }

        // Captures the current zone's state into _zoneSnapshots so a re-visit can skip DB
        // + file parse work + restore the camera pose. Camera pose is always captured; rows
        // only when PendingBuffer is empty (guards against caching mutated-relative-to-DB
        // rows). Geometry is captured once per zone and re-used across subsequent visits
        // (zone Models never mutate at runtime).
        //
        // Build-then-swap: constructs a fully-populated new ZoneSnapshot before publishing
        // to the concurrent dict, so background prefetch readers never observe a half-
        // populated snap. Geometry from any existing snap is carried over by reference —
        // cheap (single List<Model> reference copy) and preserves the LRU-tracked
        // GL-resident objects.
        void CaptureZoneSnapshot(string zoneName)
        {
            _zoneSnapshots.TryGetValue(zoneName, out var existing);
            var snap = new ZoneSnapshot
            {
                CameraPosition = Camera.Position,
                CameraPitch    = Camera.Pitch,
                CameraYaw      = Camera.Yaw,
            };

            var bufferEmpty = PendingBuffer == null || PendingBuffer.IsEmpty;
            if (bufferEmpty)
            {
                // SpawnPoints + HiddenSpawnPoints together = every SpawnRecord ever fetched
                // for this zone. Both are needed so a re-visit rebuilds any pending-delete
                // rows too (their delete lives in the buffer, but the buffer is empty here
                // so there are no hidden points to begin with — kept for symmetry).
                var records = SpawnManager.SpawnPoints.Select(sp => sp.Record).ToList();
                records.AddRange(SpawnManager.HiddenSpawnPoints.Values.Select(sp => sp.Record));
                snap.SpawnRecords    = records;
                snap.AvailableModels = new Dictionary<string, string>(_availableModels);
                snap.ZoneGrids       = ZoneGrids.ToList();
                snap.CurrentZoneId   = CurrentZoneId;
                snap.ZonePointsOutgoing = ZonePointManager.ZonePoints.Select(z => z.Row).ToList();
                snap.ZonePointsIncoming = ZonePointManager.IncomingPoints.Select(z => z.Row).ToList();
                snap.PeerZoneRows       = new Dictionary<string, List<Database.Models.TrilogyZonePoint>>(
                    ZonePointManager.PeerZoneRows, StringComparer.OrdinalIgnoreCase);
            }
            else if (existing != null && existing.HasRowData)
            {
                // Buffer's dirty so we don't want to cache freshly-mutated rows — but keep
                // the pre-existing row cache (from a prior clean capture or a prefetch) so
                // re-visits still skip DB. The Slice 1 story ("dirty buffer forces DB
                // re-fetch") is preserved because a first-capture-while-dirty leaves
                // SpawnRecords null; we only carry rows forward if we already had them.
                snap.SpawnRecords       = existing.SpawnRecords;
                snap.AvailableModels    = existing.AvailableModels;
                snap.ZoneGrids          = existing.ZoneGrids;
                snap.CurrentZoneId      = existing.CurrentZoneId;
                snap.ZonePointsOutgoing = existing.ZonePointsOutgoing;
                snap.ZonePointsIncoming = existing.ZonePointsIncoming;
                snap.PeerZoneRows       = existing.PeerZoneRows;
            }

            // Geometry: carry over the existing (LRU-tracked) reference if we've got one;
            // otherwise capture fresh from the engine. Empty Models list means nothing was
            // loaded (edge case, e.g. an aborted geometry load) — leave geometry null then.
            if (existing != null && existing.HasGeometry)
            {
                snap.StaticGeometry = existing.StaticGeometry;
                snap.Lights         = existing.Lights;
                snap.Regions        = existing.Regions;
                snap.Collider       = existing.Collider;
                snap.ZoneBounds     = existing.ZoneBounds;
                MarkGeometryRecent(zoneName);
            }
            else if (Engine.StaticModels.Count > 0)
            {
                snap.StaticGeometry = Engine.StaticModels.ToList();
                snap.Lights         = Engine.PointLights.ToList();
                snap.Regions        = Engine.Regions.ToList();
                snap.Collider       = Collider;
                snap.ZoneBounds     = Engine.ZoneBounds;
                MarkGeometryRecent(zoneName);
                EvictLruGeometryIfNeeded();
            }

            _zoneSnapshots[zoneName] = snap;
        }

        void MarkGeometryRecent(string zoneName)
        {
            _geometryLru.Remove(zoneName);
            _geometryLru.Add(zoneName);
        }

        // When the geometry LRU exceeds cap, drop the geometry fields on the oldest entries
        // (pose + row data survive so the next visit still skips DB and restores viewpoint —
        // just reads the client files + rebuilds the octree). Deliberately does NOT call
        // GL.Delete* on the evicted Meshes; the Vao/Buffer wrappers become unreachable, and once
        // they are garbage collected the render loop deletes their GL objects (Engine/GLTrash.cs).
        void EvictLruGeometryIfNeeded()
        {
            while (_geometryLru.Count > MaxGeometryZones)
            {
                var victim = _geometryLru[0];
                _geometryLru.RemoveAt(0);
                if (_zoneSnapshots.TryGetValue(victim, out var s))
                {
                    s.StaticGeometry = null;
                    s.Lights         = null;
                    s.Regions        = null;
                    s.Collider       = null;
                    s.ZoneBounds     = null;
                    Console.WriteLine($"[Controller] Geometry cache full — evicted '{victim}' (pose + row data retained).");
                }
            }
        }

        // Restores the camera pose from a prior snapshot for zoneName. Returns true iff
        // a real pose was available (i.e. the user actually visited this zone previously).
        // Snapshots from Slice 3's background prefetch don't have a real pose — those
        // return false so MainMenuView falls back to the (0,0,1000) default.
        public bool TryRestoreCameraForZone(string zoneName)
        {
            if (string.IsNullOrEmpty(zoneName)) return false;
            if (!_zoneSnapshots.TryGetValue(zoneName, out var snap)) return false;
            if (snap.PrefetchedPoseIsPlaceholder) return false;
            Camera.SetPose(snap.CameraPosition, snap.CameraPitch, snap.CameraYaw);
            return true;
        }

        // Slice 3 — connected-zone DB prefetch. Runs after LoadZonePointsSync populates the
        // current zone's outgoing targets. For up to MaxPrefetchTargets distinct target
        // zones, fires off a background task that does the DB fetches (spawn rows, zone
        // points, grids, peers) + the zone's model list, then publishes the
        // result via TryAdd so an existing snapshot (with camera pose / geometry / pending-
        // edit rows) is never clobbered.
        //
        // GL work stays main-thread — Loader.LoadZone, Loader.LoadCharacter, Mesh ctors
        // all upload to GL immediately (§7 CLAUDE.md), so we deliberately don't try to
        // prewarm geometry or AniModels off-thread. The win here is DB latency skip on the
        // first hop into a connected zone; the geometry build + collision rebuild still run at
        // load time.
        const int MaxPrefetchTargets = 4;

        void PrefetchConnectedZones()
        {
            if (DbFactory == null) return;
            if (ZonePointManager.ZonePoints.Count == 0) return;

            var currentZone = CurrentZoneName;
            var targets = ZonePointManager.ZonePoints
                .Select(z => z.Row.TargetZone)
                .Where(t => !string.IsNullOrEmpty(t)
                            && !string.Equals(t, currentZone, StringComparison.OrdinalIgnoreCase)
                            && !_zoneSnapshots.ContainsKey(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxPrefetchTargets)
                .ToList();

            if (targets.Count == 0) return;

            var assets = Assets;
            var dbFactory = DbFactory;

            Console.WriteLine($"[Controller] Prefetching {targets.Count} connected zone(s): {string.Join(", ", targets)}");

            Task.Run(async () =>
            {
                foreach (var zone in targets)
                {
                    // Late-race guard: user may have hit the zone before we got to it.
                    if (_zoneSnapshots.ContainsKey(zone)) continue;
                    try
                    {
                        await PrefetchOne(zone, assets, dbFactory).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Controller.Prefetch] '{zone}' failed: {ex.Message}");
                    }
                }
            });
        }

        async Task PrefetchOne(string zone, ClientAssets assets, MySqlConnectionFactory dbFactory)
        {
            var spawnRepo = new SpawnRepository(dbFactory);
            var zpRepo    = new ZonePointRepository(dbFactory);

            var spawnList    = (await spawnRepo.GetZoneSpawnsFullAsync(zone).ConfigureAwait(false)).ToList();
            var gridList     = (await spawnRepo.GetZoneGridsAsync(zone).ConfigureAwait(false)).ToList();
            var outgoingList = (await zpRepo.GetZonePointsAsync(zone).ConfigureAwait(false)).ToList();
            var incomingList = (await zpRepo.GetIncomingZonePointsAsync(zone).ConfigureAwait(false)).ToList();

            var destinations = outgoingList
                .Select(z => z.TargetZone)
                .Where(t => !string.IsNullOrEmpty(t)
                            && !string.Equals(t, zone, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var peerRows = destinations.Count == 0
                ? new List<Database.Models.TrilogyZonePoint>()
                : (await zpRepo.GetZonePointsForZonesAsync(destinations).ConfigureAwait(false)).ToList();
            var peerMap = new Dictionary<string, List<Database.Models.TrilogyZonePoint>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in peerRows)
            {
                if (string.IsNullOrEmpty(r.Zone)) continue;
                if (!peerMap.TryGetValue(r.Zone, out var list))
                {
                    list = new List<Database.Models.TrilogyZonePoint>();
                    peerMap[r.Zone] = list;
                }
                list.Add(r);
            }

            var available = assets.ModelsFor(zone);

            var snap = new ZoneSnapshot
            {
                // No real camera pose yet — mark it so TryRestoreCameraForZone falls back
                // to the (0,0,1000) default instead of teleporting to origin.
                PrefetchedPoseIsPlaceholder = true,
                SpawnRecords             = spawnList,
                AvailableModels          = available,
                ZoneGrids                = gridList,
                CurrentZoneId            = gridList.Count > 0 ? (int?)gridList[0].Grid.ZoneId : null,
                ZonePointsOutgoing       = outgoingList,
                ZonePointsIncoming       = incomingList,
                PeerZoneRows             = peerMap,
            };

            // TryAdd — never overwrite an existing (richer) snapshot. If the user hit this
            // zone in the interim, their captured pose + geometry stay intact.
            if (_zoneSnapshots.TryAdd(zone, snap))
                Console.WriteLine($"[Controller.Prefetch] '{zone}' warmed ({spawnList.Count} spawns, {outgoingList.Count} zone-points).");
        }

        // App-exit hook. Called from EngineCore.OnUnload while the GL context is still
        // current. Two responsibilities:
        //  1. Flush any pending edit buffer immediately (bypass the 500 ms debounce) so
        //     an Alt-F4 within a debounce window doesn't drop the last few edits.
        //  2. Drain the session-lifetime GL caches synchronously — otherwise thousands
        //     of Buffer/Vao/Texture finalizers pile up on the finalizer thread at
        //     process teardown with no current GL context, which is where the multi-
        //     second exit stall (worst on Parallels/ARM64) was coming from.
        public void Shutdown()
        {
            try
            {
                if (_bufferDirty && PendingBuffer != null && !PendingBuffer.IsEmpty)
                    EditBufferManager.SaveForZone(PendingBuffer);
                _bufferDirty = false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller.Shutdown] buffer flush failed: {ex.Message}");
            }

            _modelCache.Clear();
            _zoneSnapshots.Clear();
            _geometryLru.Clear();
            _cachedZoneShortNames = null;

            try
            {
                Loader.ClearAllCaches();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller.Shutdown] loader cache clear failed: {ex.Message}");
            }
        }

        // Loads a zone by name after the engine has already started. Clears any previously
        // loaded zone, loads geometry + default characters + spawns, and repositions the camera.
        // Fully synchronous — Mesh/AnimatedMesh constructors upload buffers to GL immediately,
        // so every step here MUST run on the GL thread. Callers block briefly while it runs.
        public void LoadZoneFromMenu(string name)
        {
            if (string.IsNullOrEmpty(name)) return;

            ClearCurrentZone();

            LoadZone(name);

            // Pick a default character model for the fallback slot used by SpawnManager.
            try
            {
                LoadDefaultCharacterForZone(name);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Default character load failed: {ex.Message}");
            }

            Camera.Position = new Vector3(0, 0, 1000);

            LoadZoneSpawnsSync(name);
            LoadZonePointsSync(name);
            LoadDoorsSync(name);
            LoadAreasSync(name);
            // Recent-zones tracking lives in LoadZone (called above) so every
            // load path is covered.
        }

        // Newest-first, deduped, capped to AppSettings.RecentZonesMax. Persisted
        // to settings.json so the list survives app restarts.
        void RecordRecentZone(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            var list = Settings.RecentZones;
            list.RemoveAll(z => string.Equals(z, name, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, name);
            if (list.Count > AppSettings.RecentZonesMax)
                list.RemoveRange(AppSettings.RecentZonesMax, list.Count - AppSettings.RecentZonesMax);
            try { SettingsManager.Save(Settings); }
            catch (Exception ex) { Console.WriteLine($"[Controller] RecentZones save failed: {ex.Message}"); }
        }

        // Fetches trilogy_zone_points for the zone and hands them to ZonePointManager.
        // No GL work — safe to call on any thread, but we call it on the GL thread for
        // consistency with the sibling spawn-load call (§7 GL-thread rule in CLAUDE.md).
        public void LoadZonePointsSync(string zoneName)
        {
            if (DbFactory == null)
            {
                Console.WriteLine("[Controller] Zone point load skipped — no DB connection.");
                return;
            }

            // Snapshot hit — feed cached rows straight into the managers and skip the
            // 3 zone-point queries. Shortnames use the session-wide cache (below) since
            // they're global-to-DB, not per-zone. Uses HasZonePointRowData (not
            // HasRowData) because a commit can invalidate the zone-point row lists on a
            // snapshot while leaving spawn/grid rows intact — see OnCommitSucceeded.
            if (_zoneSnapshots.TryGetValue(zoneName, out var snap) && snap.HasZonePointRowData)
            {
                ZonePointManager.LoadFromRows(snap.ZonePointsOutgoing);
                ZonePointManager.LoadIncomingFromRows(snap.ZonePointsIncoming);
                foreach (var kv in snap.PeerZoneRows)
                    foreach (var row in kv.Value)
                    {
                        if (!ZonePointManager.PeerZoneRows.TryGetValue(kv.Key, out var list))
                        {
                            list = new List<Database.Models.TrilogyZonePoint>();
                            ZonePointManager.PeerZoneRows[kv.Key] = list;
                        }
                        list.Add(row);
                    }
                if (_cachedZoneShortNames != null && ZoneShortNames.Count == 0)
                    ZoneShortNames.AddRange(_cachedZoneShortNames);
                Console.WriteLine($"[Controller] Zone point cache hit for '{zoneName}' — skipped DB.");
                PrefetchConnectedZones();
                return;
            }

            try
            {
                var repo = new ZonePointRepository(DbFactory);
                var rows = repo.GetZonePointsAsync(zoneName).GetAwaiter().GetResult();
                ZonePointManager.LoadFromRows(rows);

                // Incoming rows — foreign zones that land in this zone. Shown as landing
                // pads + heading arrows so users can see where arriving players face.
                var incoming = repo.GetIncomingZonePointsAsync(zoneName).GetAwaiter().GetResult();
                ZonePointManager.LoadIncomingFromRows(incoming);

                // Peer-zone rows — every row in each destination zone reached by an
                // owned outgoing row. Used only by the sandwich detector.
                var destinations = ZonePointManager.ZonePoints
                    .Select(z => z.Row.TargetZone)
                    .Where(t => !string.IsNullOrEmpty(t)
                                && !string.Equals(t, zoneName, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (destinations.Count > 0)
                {
                    var peers = repo.GetZonePointsForZonesAsync(destinations).GetAwaiter().GetResult();
                    ZonePointManager.LoadPeerRows(peers);
                    Console.WriteLine($"[Controller] Loaded peer-zone rows for {ZonePointManager.PeerZoneRows.Count} destination zones (sandwich detector).");
                }

                // Populate the dropdown-backing list once per zone load. Cached because
                // it's used every inspector-render frame. Session-wide _cachedZoneShortNames
                // survives F10 → new zone so subsequent zones skip the query too.
                if (ZoneShortNames.Count == 0)
                {
                    if (_cachedZoneShortNames != null)
                    {
                        ZoneShortNames.AddRange(_cachedZoneShortNames);
                    }
                    else
                    {
                        var shortnames = repo.GetAllZoneShortNamesAsync().GetAwaiter().GetResult()
                            .Where(s => !string.IsNullOrEmpty(s)).ToList();
                        ZoneShortNames.AddRange(shortnames);
                        _cachedZoneShortNames = shortnames;
                        Console.WriteLine($"[Controller] Cached {ZoneShortNames.Count} zone shortnames for target dropdown.");
                    }
                }

                PrefetchConnectedZones();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Zone point load error: {ex}");
            }
        }

        // Creates a new trilogy_zone_points row at the camera's current ground projection
        // (X/Y from Camera.Position, Z from a downward collision probe so it lands on the
        // floor). Wraps in a ZonePointInsertAction so the create is undoable, selects the
        // new row so the inspector focuses it, and flies the camera to give the user a
        // visual anchor.
        public void CreateZonePoint(byte useNewZoning)
        {
            if (CurrentZoneName == null) return;

            // Scene camera position → DB coords (swap XY). Ground-snap Z so the new box
            // isn't floating.
            var cam = Camera.Position;
            float dbX = cam.Y;
            float dbY = cam.X;
            float dbZ = cam.Z;
            if (Collider != null)
            {
                var probe = new Vector3(cam.X, cam.Y, cam.Z + 5f);
                var hit = Collider.FindIntersection(probe, new Vector3(0, 0, -1), 0.5f);
                if (hit.HasValue) dbZ = hit.Value.Item2.Z + 5f;
            }

            var row = new Database.Models.TrilogyZonePoint
            {
                Id           = ZonePointManager.NextTempId(),
                Zone         = CurrentZoneName,
                X            = dbX,
                Y            = dbY,
                Z            = dbZ,
                Heading      = 0f,
                TargetZone   = ZoneShortNames.FirstOrDefault(z =>
                                    !string.Equals(z, CurrentZoneName, StringComparison.OrdinalIgnoreCase))
                                ?? CurrentZoneName,
                TargetX      = 0f,
                TargetY      = 0f,
                TargetZ      = 0f,
                Zrange       = 15,
                MaxZDiff     = 0,
                UseNewZoning = useNewZoning,
                MinVert      = 0f,
                MaxVert      = 0f,
                CenterPoint  = 0f,
                KeepX        = 0,
                KeepY        = 0,
                KeepZ        = 0,
                ToZoneId     = 0,
            };

            RecordAction(new EditSystem.ZonePointInsertAction(row));

            // Select the fresh row so the inspector focuses on it and the user sees a
            // handle to tune.
            var created = ZonePointManager.ZonePoints.FirstOrDefault(z => z.Row.Id == row.Id);
            if (created != null) ZonePointManager.Select(created);
        }

        // Grid Mode double-click handler — called by EngineCore when the user double-
        // clicks a collision surface with Grid Mode active. Target grid resolution:
        //   1. If SelectedGridId is set → append waypoint there (sidebar-picked grid).
        //   2. Else if a waypoint is selected in the WaypointEditor → target its grid.
        //   3. Else → create a new grid + first waypoint at the hit point.
        // hitPoint is scene-space (x=east, y=north-in-scene, z=up); the DB swap happens
        // here so downstream code always sees DB coords.
        public void OnGridModeDoubleClick(Vector3 hitPoint)
        {
            if (CurrentZoneName == null || CurrentZoneId == null)
            {
                Console.WriteLine("[Controller] Grid Mode double-click ignored — no zone/zoneId.");
                return;
            }

            var dbX = hitPoint.Y;
            var dbY = hitPoint.X;
            var dbZ = hitPoint.Z;

            var targetGridId = SelectedGridId;
            if (targetGridId == null)
            {
                var wp = Engine.WaypointEditor?.Selected;
                if (wp.HasValue) targetGridId = wp.Value.GridId;
            }

            if (targetGridId.HasValue)
            {
                // Compute next waypoint number for the target grid (scan both SpawnPoints
                // and ZoneGrids — matches RenderWaypointAddButton's behaviour).
                var gridId = targetGridId.Value;
                int maxNumber = 0;
                foreach (var sp in SpawnManager.SpawnPoints)
                    foreach (var w in sp.Record.Waypoints)
                        if (w.GridId == gridId && w.Number > maxNumber)
                            maxNumber = w.Number;
                foreach (var zg in ZoneGrids)
                    foreach (var w in zg.Waypoints)
                        if (w.GridId == gridId && w.Number > maxNumber)
                            maxNumber = w.Number;

                RecordAction(new EditSystem.GridEntryInsertAction(
                    gridId, CurrentZoneId.Value, maxNumber + 1,
                    (float)dbX, (float)dbY, (float)dbZ,
                    heading: 0f, pause: 0, centerpoint: 0));
                return;
            }

            // No grid targeted → create a fresh one at the hit point.
            var tempId = NextTempGridId();
            RecordAction(new EditSystem.GridInsertAction(
                tempId, CurrentZoneId.Value,
                type: 0, type2: 0,
                seedX: (float)dbX, seedY: (float)dbY, seedZ: (float)dbZ));
        }

        // Grid List sidebar entry point — creates a fresh grid with one seed waypoint at
        // the camera XY (ground-snapped Z). Defaults: type=0 (Circular), type2=0 (Half-
        // random pause) — the two most common EQEmu wander settings. User can edit via
        // the Grid Info combos in the Waypoint Info section post-creation. No-op if no
        // zone is loaded, no DB connection, or the zone's numeric id wasn't resolved.
        public void CreateNewGridAtCamera()
        {
            if (CurrentZoneName == null || CurrentZoneId == null)
            {
                Console.WriteLine("[Controller] CreateNewGridAtCamera skipped — no zone loaded or CurrentZoneId unresolved.");
                return;
            }

            // Scene camera position → DB coords (swap XY). Ground-snap Z so the seed
            // waypoint sits on terrain, not floating.
            var cam = Camera.Position;
            float dbX = cam.Y;
            float dbY = cam.X;
            float dbZ = cam.Z;
            if (Collider != null)
            {
                var probe = new Vector3(cam.X, cam.Y, cam.Z + 5f);
                var hit = Collider.FindIntersection(probe, new Vector3(0, 0, -1), 0.5f);
                if (hit.HasValue) dbZ = hit.Value.Item2.Z;
            }

            var tempId = NextTempGridId();
            RecordAction(new EditSystem.GridInsertAction(
                tempId, CurrentZoneId.Value,
                type: 0, type2: 0,
                seedX: dbX, seedY: dbY, seedZ: dbZ));
        }

        // Removes the currently-selected zone_point (persisted rows go to buffer.Deletes,
        // pending-insert rows get their Insert entry dropped). No-op when nothing is
        // selected.
        public void DeleteSelectedZonePoint()
        {
            var zp = ZonePointManager.Selected;
            if (zp == null) return;
            RecordAction(new EditSystem.ZonePointDeleteAction(zp));
        }

        // Marks the currently-selected spawn as pending-delete. Gated on edit mode: same
        // convention as move/rotate actions so the Delete key doesn't fire in read-only
        // sessions. No-op when nothing is selected or the spawn is already pending-delete.
        // Wired to the Delete key by EngineCore.OnKeyDown.
        public void DeleteSelectedSpawn()
        {
            if (!EditModeEnabled) return;
            if (DoorManager.Selected != null) { DeleteDoor(DoorManager.Selected); return; }
            if (NpcShown?.Invoke() == false) return;
            var sp = SpawnManager.Selected;
            if (sp == null) return;
            // Idempotency: if this id is already in the buffer, don't push a duplicate action.
            if (PendingBuffer != null && PendingBuffer.SpawnDeletes.ContainsKey(sp.Record.Spawn.Id)) return;

            // Pending-insert path: pass the current SpawnInsert entry so Revert can put
            // it back verbatim. Detected by the negative-id convention (real spawn2 ids
            // are always positive AUTO_INCREMENT).
            EditSystem.SpawnInsert insertSnapshot = null;
            if (sp.Record.Spawn.Id < 0 && PendingBuffer != null)
            {
                PendingBuffer.SpawnInserts.TryGetValue(sp.Record.Spawn.Id, out insertSnapshot);
            }
            RecordAction(new EditSystem.SpawnDeleteAction(sp, insertSnapshot));
        }

        // Detaches a spawn from every scene register (SpawnManager visible list, engine
        // model list, character-models pick list). Called by SpawnDeleteAction.Apply and
        // by ApplyPendingBuffer during session recovery. The SpawnPoint itself is parked
        // in SpawnManager.HiddenSpawnPoints so Restore can splice it back with no DB call.
        public void HideSpawnFromScene(SpawnPoint sp)
        {
            if (sp == null) return;
            Engine.Remove(sp.Model);
            CharacterModels.Remove(sp.Model);
            SpawnManager.Hide(sp);
        }

        // Inverse of HideSpawnFromScene — pulls the parked SpawnPoint out of
        // HiddenSpawnPoints and re-registers it with the engine + selector list. No-op
        // when the id isn't hidden (idempotent).
        public void RestoreSpawnToScene(int spawnId)
        {
            var sp = SpawnManager.Restore(spawnId);
            if (sp == null) return;
            Engine.Add(sp.Model);
            CharacterModels.Add(sp.Model);
        }

        // ─── Slice 3: place-new-spawn from terrain via NPC picker ────────────────────

        // Scene-space hit point captured when the user Ctrl+double-clicks terrain.
        // Held so the NPC picker modal (opened via PendingPlacementRequested) can
        // fetch it on Confirm. Null when no placement is pending.
        public Vector3? PendingPlacementScenePos { get; private set; }

        // Fires when the user Ctrl+double-clicks terrain (and edit mode is on + DB is
        // configured). SidebarView subscribes to open the NPC picker modal. The event
        // carries no payload — the sidebar reads PendingPlacementScenePos on demand.
        public event Action PendingPlacementRequested;

        // Called by EngineCore.OnMouseDown when the user Ctrl+double-clicks a
        // terrain hit. Gated on edit mode + DB configured + availableModels ready.
        // Records the scene hit and lets the sidebar open its picker.
        public void OnCtrlDoubleClickTerrain(Vector3 sceneHitPos)
        {
            if (!EditModeEnabled) return;
            if (CurrentZoneName == null) return;
            if (DbFactory == null)
            {
                Console.WriteLine("[Controller] Ctrl+double-click ignored — no DB connection (open Settings to configure).");
                return;
            }
            if (_availableModels == null || _availableModels.Count == 0)
            {
                Console.WriteLine("[Controller] Ctrl+double-click ignored — availableModels not yet populated.");
                return;
            }
            PendingPlacementScenePos = sceneHitPos;
            PendingPlacementRequested?.Invoke();
        }

        // The same for the ground in the middle of the view, or else the ground just in front of the camera.
        public void PlaceSpawnInView()
        {
            const float InFront = 15f, Reach = 150f, Step = 10f;
            var eye = Camera.Position + new Vector3(0, 0, FpsCamera.CameraHeight);
            var ahead = Vector3.Normalize(Vector3.Transform(FpsCamera.Forward, Camera.LookRotation));
            var hit = Collider?.FindIntersection(eye, ahead);
            var reach = hit.HasValue ? (hit.Value.Item2 - eye).Length() - 2f : float.MaxValue;

            // Down to the floor from somewhere along the view, but never behind a wall.
            Vector3 Floor(float distance)
            {
                var above = eye + ahead * Math.Max(0f, Math.Min(reach, distance));
                return Collider?.FindIntersection(above + new Vector3(0, 0, 2f), new Vector3(0, 0, -1))?.Item2 ?? above;
            }

            // Only a look down is at the ground. Otherwise closer by when the floor drops away, as at a canal.
            var spot = Floor(ahead.Z < -0.2f && reach < Reach ? Reach : InFront);
            if (ahead.Z >= -0.2f || reach >= Reach)
                foreach (var distance in new[] { InFront, 10f, 6f, 3f })
                {
                    var closer = Floor(distance);
                    if (Math.Abs(closer.Z - Camera.Position.Z) > Step) continue;
                    spot = closer;
                    break;
                }
            OnCtrlDoubleClickTerrain(spot);
        }

        // Cleared when the picker modal is dismissed (either confirmed or cancelled).
        public void ClearPendingPlacement() => PendingPlacementScenePos = null;

        // Places a fresh spawn at `sceneHitPos` for the picked NPC. Builds a new
        // spawngroup + one spawnentry (100% chance) + spawn2 row, wraps it in a
        // SpawnInsertAction so the commit path + undo stack treat it identically to
        // a duplicated spawn. Called by the NPC picker's Confirm button.
        public void PlaceNewSpawn(Database.Models.NpcType npc, Vector3 sceneHitPos)
        {
            if (!EditModeEnabled) return;
            if (npc == null) return;
            if (CurrentZoneName == null) return;
            if (_availableModels == null || _availableModels.Count == 0) return;

            // Scene → DB coord swap (X = east/west, Y = north/south, Z = up).
            float dbX = sceneHitPos.Y;
            float dbY = sceneHitPos.X;
            float dbZ = sceneHitPos.Z;

            var tempId = SpawnManager.NextTempSpawnId();

            // Spawngroup name — no source to clone from, so use "vqp_<npcname>_<hex>"
            // as a discoverable prefix. UNIQUE-safe within a ~1/65k Guid-suffix window
            // (same reasoning as DuplicateSelectedSpawn); on collision the commit
            // rolls back and the user retries.
            var baseName = (npc.Name ?? "npc").Trim();
            var suffix = "_new" + Guid.NewGuid().ToString("N").Substring(0, 4);
            const int maxLen = 30;
            var prefixMax = maxLen - "vqp_".Length - suffix.Length;
            if (prefixMax < 1) prefixMax = 1;
            var prefix = baseName.Length > prefixMax ? baseName.Substring(0, prefixMax) : baseName;
            var newGroupName = "vqp_" + prefix + suffix;

            var record = new Database.Models.SpawnRecord
            {
                Spawn = new Database.Models.Spawn2
                {
                    Id             = tempId,
                    SpawnGroupId   = 0,        // resolved at commit
                    Zone           = CurrentZoneName,
                    Version        = 0,        // most spawn2 rows use version 0 in EQEmu classic data
                    X              = dbX,
                    Y              = dbY,
                    Z              = dbZ,
                    Heading        = 0f,       // face north; user can rotate afterwards
                    RespawnTime    = 600,      // 10 min — reasonable default per EQEmu convention
                    Variance       = 0,
                    PathGrid       = 0,        // no path — user can assign later
                    Animation      = 0,
                    SpawnGroupName = newGroupName,
                },
                Entries = new System.Collections.Generic.List<Database.Models.SpawnEntryWithNpc>
                {
                    new Database.Models.SpawnEntryWithNpc
                    {
                        Entry = new Database.Models.SpawnEntry
                        {
                            SpawnGroupId = 0,  // resolved at commit
                            NpcId        = npc.Id,
                            Chance       = 100,
                        },
                        Npc = npc,
                    }
                },
                Waypoints = new System.Collections.Generic.List<Database.Models.GridEntry>(),
                Grid = null,
            };

            var insert = new EditSystem.SpawnInsert
            {
                TempSpawnId    = tempId,
                SourceSpawnId  = 0, // no source — placed from picker
                DisplayName    = npc.Name ?? "?",
                SpawnGroupName = newGroupName,
                Zone           = record.Spawn.Zone,
                Version        = record.Spawn.Version,
                X              = record.Spawn.X,
                Y              = record.Spawn.Y,
                Z              = record.Spawn.Z,
                Heading        = record.Spawn.Heading,
                RespawnTime    = record.Spawn.RespawnTime,
                Variance       = record.Spawn.Variance,
                PathGrid       = record.Spawn.PathGrid,
                Animation      = record.Spawn.Animation,
                Entries        = new System.Collections.Generic.List<EditSystem.SpawnInsertEntry>
                {
                    new EditSystem.SpawnInsertEntry { NpcId = npc.Id, Chance = 100 }
                },
                CreatedAt      = DateTime.UtcNow,
            };

            RecordAction(new EditSystem.SpawnInsertAction(record, insert));

            var created = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == tempId);
            if (created != null) SpawnManager.Select(created.Model);
        }

        public void DuplicateSelected()
        {
            if (DoorManager.Selected != null) DuplicateDoor(DoorManager.Selected);
            else if (ZonePointManager.Selected != null) DuplicateSelectedBox();
            else DuplicateSelectedSpawn();
        }

        // Puts a copy of the picked box next to it, edge to edge, and picks the copy. Pressing it again
        // makes a row.
        public void DuplicateSelectedBox()
        {
            var source = ZonePointManager.Selected;
            if (!EditModeEnabled || source == null || !source.CanDuplicate) return;

            var row = EditSystem.ZonePointInsertAction.CloneRow(source.Row);
            row.Id = ZonePointManager.NextTempId();
            (row.X, row.Y) = PlaceNextTo(source.Row);
            RecordAction(new EditSystem.ZonePointInsertAction(row));
            ZonePointManager.Select(row.Id);
        }

        // First to the right and left as the user sees it, then towards the camera and away. The server only
        // takes players who see the middle of a box, so not where a wall is in between, if there is a choice.
        (float X, float Y) PlaceNextTo(Database.Models.TrilogyZonePoint box)
        {
            var look = Vector3.Transform(FpsCamera.Right, Camera.LookRotation);
            // The scene's Y is the database's X.
            var right = Math.Abs(look.Y) > Math.Abs(look.X) ? new Vector2(Math.Sign(look.Y), 0) : new Vector2(0, look.X < 0 ? -1 : 1);
            var near = new Vector2(Camera.Position.Y - box.X, Camera.Position.X - box.Y);
            var closer = new Vector2(right.Y, right.X);
            if (Vector2.Dot(near, closer) < 0) closer = -closer;

            var middle = new Vector2(box.X, box.Y);
            var size = Math.Max(box.Zrange, 1) * 2f;
            var sight = new ServerMaps.WayFinder(null, null, Collider);
            foreach (var side in new[] { right, closer })
                for (var step = 1; step <= 4; step++)
                    foreach (var way in new[] { side, -side })
                    {
                        var spot = middle + way * size * step;
                        var taken = ZonePointManager.ZonePoints.Any(z => z.Row.UseNewZoning == 0 &&
                            Math.Abs(z.Row.X - spot.X) < size * 0.5f && Math.Abs(z.Row.Y - spot.Y) < size * 0.5f &&
                            Math.Abs(z.Row.Z - box.Z) < 20f);
                        if (!taken && sight.Sees(new Vector3(middle, box.Z + 3f), new Vector3(spot, box.Z + 3f))) return (spot.X, spot.Y);
                    }
            return (box.X + right.X * size, box.Y + right.Y * size);
        }

        // Duplicates the currently-selected spawn: clones spawngroup + spawnentries +
        // spawn2 into a pending-insert SpawnPoint at the camera's ground-projected
        // position (matches the CreateNewGridAtCamera / CreateZonePoint convention).
        // Gated on edit mode + a selection existing + at least one available model
        // (otherwise even the fallback can't render). Wired to Ctrl+D (DuplicateSelected) + sidebar button.
        public void DuplicateSelectedSpawn()
        {
            if (!EditModeEnabled) return;
            var src = SpawnManager.Selected;
            if (src == null) return;
            if (_availableModels == null || _availableModels.Count == 0)
            {
                Console.WriteLine("[Controller] Duplicate skipped — availableModels not yet populated (no zone load?).");
                return;
            }

            // Near-source placement — 5 units offset from the source in the horizontal
            // direction of the camera (so the duplicate is always inside the camera's
            // line of sight to the source). Keeps the source's Z, which is a known-good
            // ground level. Reasoning: camera-anchor placement was cumbersome (WASD-only
            // navigation), and a downward-probe from camera Z lands inside geometry in
            // small zones like cshome.
            var srcScene = src.Model.Position;
            var camScene = Camera.Position;
            var dx = camScene.X - srcScene.X;
            var dy = camScene.Y - srcScene.Y;
            var lenSq = dx * dx + dy * dy;
            Vector3 sceneOffset;
            if (lenSq > 0.001f)
            {
                var invLen = 1f / System.MathF.Sqrt(lenSq);
                sceneOffset = new Vector3(dx * invLen * 5f, dy * invLen * 5f, 0f);
            }
            else
            {
                sceneOffset = new Vector3(5f, 0f, 0f); // camera directly above source
            }
            var newScene = srcScene + sceneOffset;

            // Scene → DB coord swap (X = east/west, Y = north/south, Z = up).
            float dbX = newScene.Y;
            float dbY = newScene.X;
            float dbZ = newScene.Z;

            // Fresh negative temp id — never collides with real spawn2 ids
            // (AUTO_INCREMENT is always positive) and never with other temp ids in-session.
            var tempId = SpawnManager.NextTempSpawnId();

            // spawngroup name has a UNIQUE constraint. Cloning the source's name
            // verbatim would guarantee a commit failure. Truncate source name + suffix
            // with 4 hex digits from a fresh Guid (~1-in-65k collision within the same
            // spawngroup name prefix — accept the retry cost on the extremely rare hit).
            var sourceGroupName = src.Record.Spawn.SpawnGroupName ?? "spawngroup";
            var suffix = "_dup" + Guid.NewGuid().ToString("N").Substring(0, 4);
            const int maxLen = 30;
            var prefix = sourceGroupName;
            if (prefix.Length + suffix.Length > maxLen)
                prefix = prefix.Substring(0, maxLen - suffix.Length);
            var newGroupName = prefix + suffix;

            // Build the cloned SpawnRecord. Position uses camera anchor; heading + other
            // fields copied verbatim so the duplicate behaves identically until edited.
            var cloned = new Database.Models.SpawnRecord
            {
                Spawn = new Database.Models.Spawn2
                {
                    Id             = tempId,
                    SpawnGroupId   = 0,  // resolved at commit time
                    Zone           = src.Record.Spawn.Zone,
                    Version        = src.Record.Spawn.Version,
                    X              = dbX,
                    Y              = dbY,
                    Z              = dbZ,
                    Heading        = src.Record.Spawn.Heading,
                    RespawnTime    = src.Record.Spawn.RespawnTime,
                    Variance       = src.Record.Spawn.Variance,
                    PathGrid       = src.Record.Spawn.PathGrid,
                    Animation      = src.Record.Spawn.Animation,
                    SpawnGroupName = newGroupName,
                },
                Entries = src.Record.Entries
                    .Select(e => new Database.Models.SpawnEntryWithNpc
                    {
                        Entry = new Database.Models.SpawnEntry
                        {
                            SpawnGroupId = 0, // resolved at commit time
                            NpcId        = e.Entry.NpcId,
                            Chance       = e.Entry.Chance,
                        },
                        Npc = e.Npc, // shared — read-only for rendering
                    })
                    .ToList(),
                Waypoints = new System.Collections.Generic.List<Database.Models.GridEntry>(),
                Grid = null,
            };

            var insert = new EditSystem.SpawnInsert
            {
                TempSpawnId    = tempId,
                SourceSpawnId  = src.Record.Spawn.Id,
                // Undo-history label uses the source spawn's currently-focused NPC (the
                // one the user was looking at when they pressed Ctrl+D) rather than the
                // absolute highest-Chance entry, matching what's visible in the scene.
                DisplayName    = src.FocusedNpc?.Name ?? cloned.Entries.FirstOrDefault()?.Npc?.Name ?? "?",
                SpawnGroupName = newGroupName,
                Zone           = cloned.Spawn.Zone,
                Version        = cloned.Spawn.Version,
                X              = cloned.Spawn.X,
                Y              = cloned.Spawn.Y,
                Z              = cloned.Spawn.Z,
                Heading        = cloned.Spawn.Heading,
                RespawnTime    = cloned.Spawn.RespawnTime,
                Variance       = cloned.Spawn.Variance,
                PathGrid       = cloned.Spawn.PathGrid,
                Animation      = cloned.Spawn.Animation,
                Area           = AreaForCopy(src),
                Entries        = cloned.Entries
                    .Select(e => new EditSystem.SpawnInsertEntry { NpcId = e.Entry.NpcId, Chance = e.Entry.Chance })
                    .ToList(),
                CreatedAt      = DateTime.UtcNow,
            };

            RecordAction(new EditSystem.SpawnInsertAction(cloned, insert));

            // Auto-select the new spawn so the sidebar focuses on it + drag pipeline
            // grabs it on the very next left-click.
            var created = SpawnManager.SpawnPoints.FirstOrDefault(p => p.Record.Spawn.Id == tempId);
            if (created != null) SpawnManager.Select(created.Model);
        }

        // Builds the in-scene SpawnPoint for a pending-insert action's snapshot record.
        // Called by SpawnInsertAction.Apply. Uses the same model-resolution pipeline as
        // initial zone load (SpawnManager.LoadSingle) so armor/helm/face textures + race
        // scaling match. Attaches to engine + CharacterModels so the model renders and
        // is pickable.
        public void SpawnPendingInsertFromSnapshot(Database.Models.SpawnRecord record)
        {
            var sp = SpawnManager.LoadSingle(record, Engine, _modelCache, _availableModels, LastModelLoaded, CurrentZoneName);
            if (sp == null)
            {
                Console.WriteLine($"[Controller] SpawnPendingInsertFromSnapshot: LoadSingle returned null (no model + no fallback) for temp #{record.Spawn.Id}");
                return;
            }
            CharacterModels.Add(sp.Model);
        }

        // Detaches a pending-insert SpawnPoint from every scene register. Different from
        // HideSpawnFromScene: no HiddenSpawnPoints stash — the row was never in the DB,
        // so if the action is later Reverted we re-Apply via ReattachPendingInsertSpawn
        // (which re-adds the same AniModelInstance).
        public void DetachPendingInsertSpawn(SpawnPoint sp)
        {
            if (sp == null) return;
            if (SpawnManager.Selected == sp)
                SpawnManager.Select(null);
            Engine.Remove(sp.Model);
            CharacterModels.Remove(sp.Model);
            SpawnManager.SpawnPoints.Remove(sp);
        }

        // Inverse of DetachPendingInsertSpawn — re-attach a previously-detached snapshot
        // node. Used by SpawnDeleteAction.Revert on the pending-insert path.
        public void ReattachPendingInsertSpawn(SpawnPoint sp)
        {
            if (sp == null) return;
            if (SpawnManager.SpawnPoints.Any(p => p.Record.Spawn.Id == sp.Record.Spawn.Id))
                return; // already attached — idempotent
            SpawnManager.SpawnPoints.Add(sp);
            Engine.Add(sp.Model);
            CharacterModels.Add(sp.Model);
        }

        // Sandwich fix: shift the landing coord (target_x/y) 50 units directly away from
        // the offending peer row's source coord. Uses ZonePointFieldEditAction on TargetX
        // + TargetY so the edit shows up as two undoable steps (fine per existing
        // convention — user hits Ctrl+Z twice to fully revert).
        public void ShiftLandingAwayFromSandwich(int zonePointId)
        {
            if (!SandwichResults.TryGetValue(zonePointId, out var r) || !r.Sandwiched) return;
            var zp = ZonePointManager.ZonePoints.FirstOrDefault(z => z.Row.Id == zonePointId);
            if (zp == null) return;

            var lx = zp.Row.TargetX;
            var ly = zp.Row.TargetY;
            var ox = r.OffendingRow.X;
            var oy = r.OffendingRow.Y;
            var dx = lx - ox;
            var dy = ly - oy;
            var len = System.MathF.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f)
            {
                // Landing sits exactly on the offender — pick an arbitrary +X direction so
                // the shift is deterministic.
                dx = 1f; dy = 0f; len = 1f;
            }
            const float ShiftDistance = 50f;
            var nx = dx / len;
            var ny = dy / len;
            var newX = lx + nx * ShiftDistance;
            var newY = ly + ny * ShiftDistance;

            RecordAction(new EditSystem.ZonePointFieldEditAction(
                zp, EditSystem.ZonePointFieldEditAction.Field.TargetX, lx, newX));
            RecordAction(new EditSystem.ZonePointFieldEditAction(
                zp, EditSystem.ZonePointFieldEditAction.Field.TargetY, ly, newY));
        }

        // Preloads the placeholder-fallback model for the zone. Sets LastModelLoaded so
        // SpawnManager has something to instance for spawns whose race can't be resolved.
        // Does NOT add a visible character to the scene — that was the "phantom orc" bug.
        public void LoadDefaultCharacterForZone(string zoneName)
        {
            const string placeholder = "ORC";
            if (Assets.ModelsFor(zoneName).TryGetValue(placeholder, out var archive))
                LastModelLoaded = Loader.LoadCharacter(Assets, archive, placeholder);
        }

        // Puts one model in the scene, for the command line.
        public void LoadCharacter(string zoneName, string name)
        {
            if (!Assets.ModelsFor(zoneName).TryGetValue(name, out var archive))
            {
                Console.WriteLine($"No model '{name}'. Use --list-models to see them.");
                return;
            }
            var instance = new AniModelInstance(Loader.LoadCharacter(Assets, archive, name)) { Position = vec3(-153, 149, 80) };
            Engine.Add(instance);
            CharacterModels.Add(instance);
        }

        // Step-based spawn loading, used by the menu widget so a progress bar can animate.
        // BeginSpawnLoad → repeated ContinueSpawnLoad(chunkSize) → FinishSpawnLoad.
        List<Database.Models.SpawnRecord> _spawnLoadRecords;
        Dictionary<string, string> _spawnLoadAvailable;
        int _spawnLoadIndex;
        string _spawnLoadZoneName;

        public int SpawnLoadTotal     => _spawnLoadRecords?.Count ?? 0;
        public int SpawnLoadProcessed => _spawnLoadIndex;
        public bool SpawnLoadDone     => _spawnLoadRecords == null || _spawnLoadIndex >= _spawnLoadRecords.Count;

        // Fetches records + available models on the calling thread. Returns false if the
        // DB isn't configured or spawns are already loaded.
        public bool BeginSpawnLoad(string zoneName)
        {
            if (DbFactory == null)
            {
                Console.WriteLine("[Controller] Spawn load skipped — no DB connection.");
                return false;
            }
            if (SpawnManager.SpawnPoints.Count > 0)
            {
                Console.WriteLine("[Controller] Spawns already loaded — skipping.");
                return false;
            }

            if (_zoneSnapshots.TryGetValue(zoneName, out var snap) && snap.HasRowData)
            {
                _spawnLoadRecords   = snap.SpawnRecords.ToList();
                _spawnLoadAvailable = new Dictionary<string, string>(snap.AvailableModels);
                Console.WriteLine($"[Controller] Spawn cache hit for '{zoneName}' — skipped DB.");
            }
            else
            {
                var repo = new SpawnRepository(DbFactory);
                _spawnLoadRecords   = repo.GetZoneSpawnsFullAsync(zoneName).GetAwaiter().GetResult().ToList();
                _spawnLoadAvailable = Assets.ModelsFor(zoneName);
            }
            _availableModels = _spawnLoadAvailable;
            _spawnLoadZoneName = zoneName;
            SpawnManager.PrepareForLoad();
            _spawnLoadIndex = 0;
            return true;
        }

        // Processes up to chunkSize records from where we left off.
        public void ContinueSpawnLoad(int chunkSize)
        {
            if (SpawnLoadDone) return;
            int end = Math.Min(_spawnLoadIndex + chunkSize, _spawnLoadRecords.Count);
            SpawnManager.LoadBatch(
                _spawnLoadRecords.GetRange(_spawnLoadIndex, end - _spawnLoadIndex),
                Engine, _modelCache, _spawnLoadAvailable, LastModelLoaded, _spawnLoadZoneName);
            _spawnLoadIndex = end;
        }

        // Emits the summary log, registers spawn models with the selector, drops load state.
        public void FinishSpawnLoad()
        {
            if (_spawnLoadRecords == null) return;
            SpawnManager.FinishLoad();
            foreach (var sp in SpawnManager.SpawnPoints)
                CharacterModels.Add(sp.Model);
            _spawnLoadRecords = null;
            _spawnLoadAvailable = null;
            _spawnLoadIndex = 0;

            // Grid + zone-point tables are small (grid: dozens per zone, zone_point: dozens);
            // load synchronously right after spawns so the menu flow's Done phase sees the
            // full scene.
            LoadZoneGridsSync(CurrentZoneName);
            LoadZonePointsSync(CurrentZoneName);
            LoadDoorsSync(CurrentZoneName);
            LoadAreasSync(CurrentZoneName);
        }

        // Fetches all spawn data for zoneName and places model instances in the scene. Blocks the
        // caller so all GL-touching work (LoadFromRecords → AnimatedMesh ctors) stays on the GL thread.
        // The DB fetch's internal continuations still run on ThreadPool, but they don't touch GL.
        public void LoadZoneSpawnsSync(string zoneName)
        {
            if (DbFactory == null)
            {
                Console.WriteLine("[Controller] Spawn load skipped — no DB connection.");
                return;
            }

            if (SpawnManager.SpawnPoints.Count > 0)
            {
                Console.WriteLine("[Controller] Spawns already loaded — skipping.");
                return;
            }

            try
            {
                IEnumerable<Database.Models.SpawnRecord> records;
                if (_zoneSnapshots.TryGetValue(zoneName, out var snap) && snap.HasRowData)
                {
                    records = snap.SpawnRecords;
                    _availableModels = new Dictionary<string, string>(snap.AvailableModels);
                    Console.WriteLine($"[Controller] Spawn cache hit for '{zoneName}' — skipped DB.");
                }
                else
                {
                    var repo = new SpawnRepository(DbFactory);
                    records = repo.GetZoneSpawnsFullAsync(zoneName).GetAwaiter().GetResult();
                    _availableModels = Assets.ModelsFor(zoneName);
                }
                SpawnManager.LoadFromRecords(records, Engine, _modelCache, _availableModels, LastModelLoaded, zoneName);

                foreach (var sp in SpawnManager.SpawnPoints)
                    CharacterModels.Add(sp.Model);

                LoadZoneGridsSync(zoneName);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Spawn load error: {ex}");
            }
        }

        // Loads every grid (with waypoints) for the zone — attached AND orphan. Runs after
        // spawns land so we can fill in each record's SpawnCount from SpawnManager.SpawnPoints
        // without a second DB round trip. No GL work; safe on any thread. Silently no-ops
        // when there's no DB connection.
        public void LoadZoneGridsSync(string zoneName)
        {
            if (DbFactory == null) return;

            // Snapshot hit — reuse cached grid records (and CurrentZoneId) so we skip the
            // GetZoneGridsAsync round-trip. SpawnCount is recomputed against the freshly-
            // loaded SpawnPoints since edits may have moved spawns between grids.
            if (_zoneSnapshots.TryGetValue(zoneName, out var snap) && snap.HasRowData)
            {
                ZoneGrids.Clear();
                foreach (var g in snap.ZoneGrids)
                {
                    g.SpawnCount = SpawnManager.SpawnPoints.Count(sp => sp.Record.Spawn.PathGrid == g.Grid.Id);
                    ZoneGrids.Add(g);
                }
                CurrentZoneId = snap.CurrentZoneId;
                Console.WriteLine($"[Controller] Zone grid cache hit for '{zoneName}' — skipped DB.");
                return;
            }

            try
            {
                var repo = new SpawnRepository(DbFactory);
                var records = repo.GetZoneGridsAsync(zoneName).GetAwaiter().GetResult().ToList();

                ZoneGrids.Clear();
                foreach (var g in records)
                {
                    g.SpawnCount = SpawnManager.SpawnPoints.Count(sp => sp.Record.Spawn.PathGrid == g.Grid.Id);
                    ZoneGrids.Add(g);
                }

                // Cache CurrentZoneId for GridInsertAction. First prefer any loaded
                // grid's ZoneId (free — no extra round-trip); fall back to a direct
                // GetZoneId query for the edge case where the zone has zero grids.
                if (records.Count > 0)
                    CurrentZoneId = records[0].Grid.ZoneId;
                else
                {
                    using (var conn = DbFactory.CreateConnection())
                    {
                        conn.Open();
                        var zid = Dapper.SqlMapper.QueryFirstOrDefault<int>(
                            conn, Database.Constants.SqlQueries.GetZoneId,
                            new { ZoneName = zoneName });
                        CurrentZoneId = zid == 0 ? (int?)null : zid;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Controller] Zone grid load error: {ex}");
            }
        }

        // Called by DatabaseConnectionView after the user saves valid credentials.
        public void SetDbConnection(DatabaseSettings db)
        {
            Settings.Database = db;
            DbFactory = new MySqlConnectionFactory(db);
            Console.WriteLine($"[DB] Connection configured: {db.Server}:{db.Port}/{db.Database}");

            // If a zone is already loaded, kick off spawn loading immediately.
            if (CurrentZoneName != null)
            {
                LoadZoneSpawnsSync(CurrentZoneName);
                LoadZonePointsSync(CurrentZoneName);
                LoadDoorsSync(CurrentZoneName);
                LoadAreasSync(CurrentZoneName);
            }
        }

        public void Start()
        {
            Engine.Start();
        }

        public IReadOnlyList<AniModelInstance> GetCharacterModels() => CharacterModels;

        // Builds the per-frame list of spawn marker lines. Two visual layers:
        //   selected spawn → wireframe cage (spine + 3 hoops at feet/waist/head).
        //                    Green when clean, orange when there's a pending edit.
        //   non-selected   → vertical spike (dirty=orange, placeholder=yellow).
        // Normal (modelled, in-DB, unselected) spawns get no marker.
        //
        // Cage geometry sizes to the model's authored mesh height * scale so
        // a halfling and a giant both get properly-fitting cages.
        void UpdateSpawnMarkers()
        {
            var lines = new List<(Vector3 A, Vector3 B, Vector4 Color)>();
            var selected = SpawnManager.Selected;

            var showSelected    = Settings.ShowSelectedMarker;
            var showDirty       = Settings.ShowDirtyMarkers;
            var showPlaceholder = Settings.ShowPlaceholderMarkers;

            // Selected spawn: draw a full cage so the selection is unmissable from
            // any camera angle. Color still reflects dirty state (same priority
            // convention as the spike markers below — dirty > clean).
            if (selected != null && showSelected)
            {
                var cageColor = (selected.IsDirty && showDirty)
                    ? new Vector4(1f, 0.55f, 0.15f, 0.95f)   // orange (pending edit)
                    : new Vector4(0.25f, 1f, 0.35f, 0.95f);  // green (clean selection)
                EmitSelectionCage(lines, selected, cageColor);
            }

            foreach (var sp in SpawnManager.SpawnPoints)
            {
                if (sp == selected) continue; // cage above already represents it

                bool isDirty = sp.IsDirty;
                bool isPlaceholder = sp.IsPlaceholder;

                Vector4 color;
                float height;
                if (isDirty && showDirty)
                {
                    color = new Vector4(1f, 0.55f, 0.15f, 0.95f); // orange
                    height = 40f;
                }
                else if (isPlaceholder && showPlaceholder)
                {
                    color = new Vector4(1f, 0.9f, 0.2f, 0.75f);  // yellow
                    height = 40f;
                }
                else continue;

                // Base the spike at rendered feet so it visually attaches to the mesh,
                // not the raw spawn.z (which sits below the mesh for RenderZBias-lifted
                // dragons/wurms). Falls back to Position when authored bounds aren't set.
                var authMinZ = sp.Model.Model?.AuthoredMinZ ?? 0f;
                var basePos = sp.Model.Position + new Vector3(0, 0, authMinZ * sp.Model.Scale + sp.Model.RenderZBias);
                lines.Add((basePos, basePos + new Vector3(0, 0, height), color));
            }

            Engine.SetSpawnMarkerLines(lines);
        }

        // Wireframe cage — vertical spine + 3 axis-aligned hoops (feet/waist/head).
        // 37 line segments per cage (1 spine + 3 hoops × 12 segs); one selection at
        // a time so total marker line count stays trivial vs. SpawnMarkers' 4096 cap.
        static void EmitSelectionCage(
            List<(Vector3 A, Vector3 B, Vector4 Color)> lines,
            SpawnSystem.SpawnPoint sp, Vector4 color)
        {
            if (sp?.Model == null) return;

            var pos    = sp.Model.Position;
            var scale  = Math.Max(0.1f, sp.Model.Scale);

            // Use the actual rendered bounds (matches ModelSelector picker's cylinder).
            // AuthoredMinZ/MaxZ are per-model from the idle animation; RenderZBias is
            // the ground-alignment lift that isn't reflected in Position. Falling back
            // to a human's height when bounds aren't computed (older cached models).
            var authoredMinZ = sp.Model.Model?.AuthoredMinZ ?? 0f;
            var authoredMaxZ = sp.Model.Model?.AuthoredMaxZ ?? 0f;
            var authoredHeight = authoredMaxZ - authoredMinZ;
            if (authoredHeight <= 0.1f)
            {
                authoredHeight = 6f;
                authoredMinZ = 0f;
            }
            var height = authoredHeight * scale;
            var radius = Math.Max(2f, authoredHeight * 0.4f) * scale;

            var feet = pos + new Vector3(0, 0, authoredMinZ * scale + sp.Model.RenderZBias);
            var top  = feet + new Vector3(0, 0, height + 4f);
            lines.Add((feet, top, color));

            EmitHoop(lines, feet + new Vector3(0, 0, height * 0.05f), radius, color);
            EmitHoop(lines, feet + new Vector3(0, 0, height * 0.50f), radius, color);
            EmitHoop(lines, feet + new Vector3(0, 0, height * 0.95f), radius, color);
        }

        static void EmitHoop(
            List<(Vector3 A, Vector3 B, Vector4 Color)> lines,
            Vector3 center, float radius, Vector4 color)
        {
            const int segments = 12;
            for (int i = 0; i < segments; i++)
            {
                float a1 = (i * MathF.PI * 2f) / segments;
                float a2 = ((i + 1) * MathF.PI * 2f) / segments;
                var p1 = center + new Vector3(MathF.Cos(a1) * radius, MathF.Sin(a1) * radius, 0);
                var p2 = center + new Vector3(MathF.Cos(a2) * radius, MathF.Sin(a2) * radius, 0);
                lines.Add((p1, p2, color));
            }
        }

        // Repopulates sp.Record.Waypoints from ZoneGrids after a pathgrid change so the
        // amber polyline (driven off the selected spawn's Waypoints in UpdatePathGrids)
        // reflects the new assignment straight away. Shared between the runtime action
        // (SpawnPathGridAction), session recovery (ApplyPendingBuffer), and revert
        // (DiscardPendingBuffer) so the three paths can't drift.
        //
        // Each spawn owns fresh GridEntry copies — the waypoint edit machinery mutates
        // per-spawn instances in place (see GridActionHelpers.MutateEveryWaypoint), so
        // sharing GridEntry references across spawns would silently corrupt neighbours.
        internal void RefreshSpawnWaypointsFromZoneGrids(SpawnSystem.SpawnPoint sp, int gridId)
        {
            sp.Record.Waypoints.Clear();
            if (gridId == 0)
            {
                sp.Record.Grid = null;
                return;
            }

            var zg = ZoneGrids.FirstOrDefault(g => g.Grid != null && g.Grid.Id == gridId);
            if (zg == null) return;

            sp.Record.Grid = zg.Grid;
            foreach (var wp in zg.Waypoints)
            {
                sp.Record.Waypoints.Add(new Database.Models.GridEntry
                {
                    GridId      = wp.GridId,
                    Number      = wp.Number,
                    X           = wp.X,
                    Y           = wp.Y,
                    Z           = wp.Z,
                    Heading     = wp.Heading,
                    Pause       = wp.Pause,
                    Centerpoint = wp.Centerpoint,
                });
            }
        }

        // The ways NPCs take between waypoints, from the server's navigation mesh.
        ServerMaps.NpcPaths _npcPaths;
        public ServerMaps.NpcPaths NpcPaths => _npcPaths;
        string _npcPathsFolder;
        int _pathLinks, _pathLost, _pathPending;

        // What the lines of the shown grid mean, for the panels; null when no grid is shown.
        public string PathNote { get; private set; }
        public bool PathNoteIsBad { get; private set; }

        void BeginNpcPaths()
        {
            _pathLinks = _pathLost = _pathPending = 0;
            PathNote = null;
            PathNoteIsBad = false;
            if (_npcPaths == null || _npcPaths.Zone != CurrentZoneName || _npcPathsFolder != Settings.QuestsPath)
            {
                _npcPathsFolder = Settings.QuestsPath;
                _npcPaths = CurrentZoneName == null ? null : new ServerMaps.NpcPaths(CurrentZoneName, _npcPathsFolder);
            }
            _npcPaths?.BeginFrame(Collider);
        }

        // Walls that zone the wrong people. Finding out takes up to some seconds, so it runs in the
        // background, one wall at a time, and again when a wall changes.
        readonly Dictionary<int, (string Shape, ZonePointSystem.WallSide.Finding Finding)> _wallSides =
            new Dictionary<int, (string, ZonePointSystem.WallSide.Finding)>();
        System.Threading.Tasks.Task<ZonePointSystem.WallSide.Finding> _wallTask;
        (int Id, string Shape, ServerMaps.NpcPaths Maps) _wallAsked;
        ServerMaps.NpcPaths _wallMaps;

        static string WallShape(TrilogyZonePoint r) =>
            FormattableString.Invariant($"{r.UseNewZoning} {r.X} {r.Y} {r.MinVert} {r.MaxVert} {r.KeepX} {r.KeepY} {r.KeepZ}");

        // Null while it isn't known yet, or when the wall is fine.
        public ZonePointSystem.WallSide.Finding BadWall(ZonePoint line) =>
            line != null && _wallSides.TryGetValue(line.Row.Id, out var known) && known.Finding?.Bad == true &&
            known.Shape == WallShape(line.Row) ? known.Finding : null;

        void CheckWallSides()
        {
            if (_wallMaps != _npcPaths) _wallSides.Clear();
            _wallMaps = _npcPaths;
            if (_wallTask != null)
            {
                if (!_wallTask.IsCompleted) return;
                if (_wallTask.IsFaulted) Console.WriteLine($"[WallSide] {_wallTask.Exception?.GetBaseException()}");
                if (_wallAsked.Maps == _npcPaths)
                    _wallSides[_wallAsked.Id] = (_wallAsked.Shape, _wallTask.IsFaulted ? null : _wallTask.Result);
                _wallTask = null;
            }
            if (_npcPaths?.Ready != true || Collider == null || _npcPaths.Zone != CurrentZoneName) return;

            bool Unknown(ZonePoint l) => l.Row.UseNewZoning != 0 &&
                (!_wallSides.TryGetValue(l.Row.Id, out var known) || known.Shape != WallShape(l.Row));
            var picked = ZonePointManager.Selected;
            var next = picked != null && !picked.IsIncoming && Unknown(picked) ? picked : ZonePointManager.ZonePoints.FirstOrDefault(Unknown);
            if (next == null) return;

            var r = next.Row;
            var wall = new TrilogyZonePoint
            {
                UseNewZoning = r.UseNewZoning, X = r.X, Y = r.Y, Z = r.Z, MinVert = r.MinVert, MaxVert = r.MaxVert,
                KeepX = r.KeepX, KeepY = r.KeepY, KeepZ = r.KeepZ, Zone = r.Zone,
            };
            var npcs = SpawnManager.SpawnPoints.Select(sp => new Vector3(sp.OriginalPosition.Y, sp.OriginalPosition.X, sp.OriginalPosition.Z)).ToList();
            var ways = _npcPaths.NewFinder(Collider);
            _wallAsked = (r.Id, WallShape(r), _npcPaths);
            _wallTask = System.Threading.Tasks.Task.Run(() => ZonePointSystem.WallSide.Check(wall, npcs, ways));
        }

        public void TurnWallIntoBoxes(ZonePoint line)
        {
            var boxes = BadWall(line)?.Boxes;
            if (boxes == null) return;
            foreach (var box in boxes)
            {
                // Where it leads may have changed since the check.
                box.TargetZone = line.Row.TargetZone;
                box.TargetX = line.Row.TargetX;
                box.TargetY = line.Row.TargetY;
                box.TargetZ = line.Row.TargetZ;
                box.Heading = line.Row.Heading;
                box.Id = ZonePointManager.NextTempId();
            }
            RecordAction(new EditSystem.ZonePointWallToBoxAction(line, boxes));
        }

        static readonly Vector3 NoWayColor = new Vector3(1f, 0.2f, 0.2f);

        // Draws how an NPC gets from one place to the next (DB coordinates): red where the server finds
        // no way and the NPC goes straight, faint and straight until the way is worked out.
        void AddNpcPath(List<(Vector3 A, Vector3 B, Vector4 Color)> lines, Vector3 from, Vector3 to, Vector4 color,
            Vector3 lift, bool count)
        {
            Vector3 Scene(Vector3 p) => new Vector3(p.Y, p.X, p.Z) + lift;

            if (count) _pathLinks++;
            var path = _npcPaths?.Find(from, to);
            if (path == null)
            {
                if (_npcPaths != null && _npcPaths.Error == null)
                {
                    color.W *= 0.35f;
                    if (count) _pathPending++;
                }
                lines.Add((Scene(from), Scene(to), color));
                return;
            }
            if (count && path.LostAt >= 0) _pathLost++;
            var lost = new Vector4(NoWayColor, color.W);
            for (var i = 0; i + 1 < path.Points.Count; i++)
                lines.Add((Scene(path.Points[i]), Scene(path.Points[i + 1]), i == path.LostAt ? lost : color));
        }

        void SetPathNote()
        {
            if (_pathLinks == 0) return;
            PathNoteIsBad = _npcPaths?.Error != null || _pathLost > 0;
            PathNote = _npcPaths?.Error != null
                    ? $"The lines are straight, not the way NPCs walk: {_npcPaths.Error}."
                : _pathPending > 0
                    ? "Working out the way NPCs walk..."
                : _pathLost > 0
                    ? $"{_pathLost} of {_pathLinks} stretches have no way on the server's map. In red: there the NPC goes straight, through whatever is in between."
                    : "The lines show the way the server leads the NPCs.";
        }

        // Grid Health's proposal for the selected grid: drawn over a dimmed line of the current route.
        // The panel hands it over again every frame it is on screen, so it disappears with the panel.
        GridHealth.GridCleaning _gridPreview;
        float _gridPreviewAt;

        public void ShowGridPreview(GridHealth.GridCleaning cleaning)
        {
            _gridPreview = cleaning;
            _gridPreviewAt = FrameTime;
        }

        // Gives the waypoints back to the mouse at once.
        public void HideGridPreview() => _gridPreview = null;

        // The stretch picked in Grid Health, shown through walls. Handed over every frame, like the preview.
        (int Grid, int From, int To) _shownStretch;
        float _shownStretchAt = float.NegativeInfinity;

        public void ShowStretch(int gridId, int from, int to)
        {
            _shownStretch = (gridId, from, to);
            _shownStretchAt = FrameTime;
        }

        bool StretchShown => _shownStretch.Grid == SelectedGridId && FrameTime - _shownStretchAt <= 0.25f;

        // The waypoints can't be grabbed while the preview is up: the old and new ones would be hard
        // to tell apart.
        bool DrawGridPreview(List<(Vector3 A, Vector3 B, Vector4 Color)> lines, List<(Vector3 A, Vector3 B, Vector4 Color)> onTop)
        {
            var c = _gridPreview;
            if (c == null || c.GridId != SelectedGridId || FrameTime - _gridPreviewAt > 0.25f) return false;

            Vector3 At(Database.Models.GridEntry g) => new Vector3(g.Y, g.X, g.Z);
            Vector3 Db(Database.Models.GridEntry g) => new Vector3(g.X, g.Y, g.Z);
            var lift = new Vector3(0, 0, 1.5f);
            var free = new Vector4(0.3f, 1f, 0.4f, 1f);
            var blocked = new Vector4(1f, 0.6f, 0.15f, 1f);
            var pause = new Vector4(0.4f, 0.8f, 1f, 1f);
            var old = new Vector4(1f, 0.85f, 0.2f, 0.35f);

            foreach (var leg in c.Legs())
                AddNpcPath(lines, Db(c.After[leg.From]), Db(c.After[leg.To]), c.Blocked.Contains(leg) ? blocked : free, lift, true);
            foreach (var w in c.After)
            {
                var p = At(w) + lift;
                var color = w.Pause > 0 ? pause : free;
                lines.Add((p - new Vector3(3, 0, 0), p + new Vector3(3, 0, 0), color));
                lines.Add((p - new Vector3(0, 3, 0), p + new Vector3(0, 3, 0), color));
                lines.Add((p, p + new Vector3(0, 0, 12), color));
            }
            var was = new List<(Vector3 A, Vector3 B, Vector4 Color)>();
            for (var i = 0; i + 1 < c.Before.Count; i++)
                AddNpcPath(was, Db(c.Before[i]), Db(c.Before[i + 1]), old, Vector3.Zero, false);
            // What is wrong with the old route shows, also through walls.
            foreach (var l in was)
                if (new Vector3(l.Color.X, l.Color.Y, l.Color.Z) == NoWayColor) onTop.Add((l.A, l.B, new Vector4(NoWayColor, 1f)));
                else lines.Add(l);
            SetPathNote();
            return true;
        }

        // Builds path grid line list for the current grid source: the way the server leads an NPC
        // from waypoint to waypoint, not straight lines. Priority: sidebar-picked
        // grid (SelectedGridId, from the Grid List section, may be orphan → magenta) →
        // selected spawn's grid (amber) → empty. Also pushes the current waypoint set into
        // WaypointEditor so clicks near a crosshair can grab the waypoint before the spawn
        // selection.
        void UpdatePathGrids()
        {
            var lines = new List<(Vector3 A, Vector3 B, Vector4 Color)>();
            var onTop = new List<(Vector3 A, Vector3 B, Vector4 Color)>();
            var candidates = new List<Engine.WaypointEditor.Handle>();
            BeginNpcPaths();

            if (Settings.ShowPathGrids && !StretchShown && DrawGridPreview(lines, onTop))
            {
                Engine.WaypointEditor.SetCandidates(candidates);
                Engine.SetPathGridLines(lines, onTop);
                return;
            }

            List<Database.Models.GridEntry> sourceWaypoints = null;
            int? gridType = null;       // none: the grid table has no row, so its NPCs don't walk
            var baseColor = new Vector4(1f, 0.85f, 0.2f, 1f); // amber (attached)
            if (Settings.ShowPathGrids)
            {
                if (SelectedGridId.HasValue)
                {
                    var zg = ZoneGrids.FirstOrDefault(g => g.Grid.Id == SelectedGridId.Value);
                    if (zg != null && zg.Waypoints.Count > 0)
                    {
                        sourceWaypoints = zg.Waypoints;
                        gridType = zg.Grid.Type;
                        if (zg.SpawnCount == 0)
                            baseColor = new Vector4(0.9f, 0.3f, 0.9f, 1f); // magenta (orphan)
                    }
                }
                else
                {
                    var sp = SpawnManager.Selected;
                    // The server ignores the route of an NPC that wanders in an area.
                    if (sp != null && sp.Record.Waypoints.Count > 0 && !WandersNow(sp))
                    {
                        sourceWaypoints = sp.Record.Waypoints;
                        gridType = sp.Record.Grid?.Type;
                    }
                }
            }

            if (sourceWaypoints != null)
            {
                var green      = new Vector4(0.3f, 1f, 0.3f, 1f);
                var brightGreen= new Vector4(0.5f, 1f, 0.5f, 1f);
                var selectedHandle = Engine.WaypointEditor.Selected;
                var wpEditor   = Engine.WaypointEditor;
                var isDragging = wpEditor.IsDragging;

                var waypoints = sourceWaypoints.OrderBy(w => w.Number).ToList();

                Vector3 ToScene(Database.Models.GridEntry g) => new Vector3(g.Y, g.X, g.Z);

                // The actively-dragged waypoint is where the crosshair is, so the way follows it.
                Vector3 Live(Database.Models.GridEntry g) =>
                    isDragging && selectedHandle.HasValue &&
                    selectedHandle.Value.GridId == g.GridId && selectedHandle.Value.Number == g.Number
                        ? selectedHandle.Value.ScenePos : ToScene(g);
                Vector3 ToDb(Vector3 scene) => new Vector3(scene.Y, scene.X, scene.Z);

                var inOrder = gridType.HasValue && GridHealth.GridHealthAnalyzer.WalksInOrder(gridType.Value);
                var faint = new Vector4(baseColor.X, baseColor.Y, baseColor.Z, 0.35f);
                // Next to a picked stretch, the rest of the grid steps back.
                var stretchShown = StretchShown;
                var lineColor = stretchShown ? faint : baseColor;
                if (!inOrder)
                    for (int i = 0; i + 1 < waypoints.Count; i++)
                        lines.Add((Live(waypoints[i]), Live(waypoints[i + 1]), faint));
                foreach (var link in GridHealth.GridHealthAnalyzer.Links(gridType, waypoints.Count))
                {
                    var from = waypoints[link.From];
                    var to = waypoints[link.To];
                    AddNpcPath(lines, ToDb(Live(from)), ToDb(Live(to)), lineColor, Vector3.Zero, true);
                    if (!stretchShown || from.Number != _shownStretch.From || to.Number != _shownStretch.To) continue;

                    AddNpcPath(onTop, ToDb(Live(from)), ToDb(Live(to)), baseColor, Vector3.Zero, false);
                    foreach (var end in new[] { from, to })
                    {
                        var isSelected = selectedHandle.HasValue && selectedHandle.Value.GridId == end.GridId
                            && selectedHandle.Value.Number == end.Number;
                        onTop.Add((Live(end), Live(end) + new Vector3(0, 0, 30f), isSelected ? green : baseColor));
                    }
                }

                if (inOrder) SetPathNote();
                else if (waypoints.Count > 1)
                {
                    PathNoteIsBad = !gridType.HasValue;
                    PathNote = gridType.HasValue
                        ? "The NPCs pick their next waypoint at random. The faint lines only show the order in the database."
                        : "The grid table has no row for this grid, so its NPCs don't walk it.";
                }

                // Waypoint markers were getting lost on bright surfaces (cshome marble
                // floor, freporte cobblestone). Two changes: (1) bumped arm length so
                // the ground-plane cross has more presence; (2) the vertical arm is now
                // an upward pole only, so the marker protrudes into the air above the
                // floor instead of half-burying itself.
                const float armLength = 8f;
                const float selectedArmLength = 12f;
                const float draggingArmLength = 20f;
                const float PoleMultiplier = 2.5f;   // vertical pole = arm × this
                const float FloorLift = 0.5f;        // lift X/Y arms this much above WP to avoid z-fighting with the floor
                foreach (var wp in waypoints)
                {
                    var isSelected = selectedHandle.HasValue
                        && selectedHandle.Value.GridId == wp.GridId
                        && selectedHandle.Value.Number == wp.Number;

                    // Live drag position for the selected+dragging waypoint; static for the rest.
                    var scenePos = (isSelected && isDragging)
                        ? selectedHandle.Value.ScenePos
                        : ToScene(wp);

                    Vector4 color;
                    float arm;
                    if (isSelected && isDragging) { color = brightGreen; arm = draggingArmLength; }
                    else if (isSelected)          { color = green;       arm = selectedArmLength; }
                    else                          { color = lineColor;   arm = armLength; }

                    var xyLevel = scenePos + new Vector3(0, 0, FloorLift);
                    lines.Add((xyLevel - new Vector3(arm, 0, 0), xyLevel + new Vector3(arm, 0, 0), color));
                    lines.Add((xyLevel - new Vector3(0, arm, 0), xyLevel + new Vector3(0, arm, 0), color));
                    // Upward pole only (previously ±arm on Z, but the negative half was
                    // buried in the floor). Now every waypoint has a visible vertical
                    // beacon even on flat, brightly-lit surfaces.
                    lines.Add((scenePos, scenePos + new Vector3(0, 0, arm * PoleMultiplier), color));

                    // Heading arrow — points in the direction the NPC will face at this
                    // waypoint. Same 0-511 convention as spawn2.heading (grid_entries.heading
                    // uses the same scale), so we can hand it straight to HeadingToRotation.
                    // Longer arrow when selected/dragged so the highlighted waypoint stays
                    // legible against terrain.
                    //
                    // Skip only the arrow — not the whole waypoint — when heading is EQEmu's
                    // -1 sentinel ("no rotation on arrival"; mob keeps its incoming facing,
                    // no direction to draw) or a clearly-invalid legacy value. Crosshair,
                    // vertical pole, and the candidates-list entry must still emit so the
                    // waypoint stays visible and clickable.
                    var showArrow = wp.Heading >= -0.001f && wp.Heading <= 512f;
                    if (showArrow)
                    {
                        float arrowLen = (isSelected && isDragging) ? 22f
                                       : isSelected                 ? 14f
                                                                    : 10f;
                        var rot = SpawnSystem.SpawnManager.HeadingToRotation(wp.Heading);
                        var forward = Vector3.Normalize(Vector3.Transform(new Vector3(0, 1, 0), rot));
                        var arrowStart = scenePos;
                        var arrowEnd = arrowStart + forward * arrowLen;
                        lines.Add((arrowStart, arrowEnd, color));

                        // Arrowhead: two short lines splaying back from the tip.
                        var perp = new Vector3(-forward.Y, forward.X, 0);   // 90° CCW around Z
                        var head = arrowLen * 0.28f;
                        lines.Add((arrowEnd, arrowEnd - forward * head + perp * head, color));
                        lines.Add((arrowEnd, arrowEnd - forward * head - perp * head, color));
                    }

                    // Vertical pole from ground straight up to a tall marker so the dragged
                    // waypoint never disappears against textured floors.
                    if (isSelected && isDragging)
                    {
                        var ground = scenePos;
                        if (Collider != null)
                        {
                            var probe = scenePos + new Vector3(0, 0, 20f);
                            var hit = Collider.FindIntersection(probe, new Vector3(0, 0, -1), 0.5f);
                            if (hit.HasValue) ground = new Vector3(scenePos.X, scenePos.Y, hit.Value.Item2.Z);
                        }
                        var top = scenePos + new Vector3(0, 0, 80f);
                        lines.Add((ground, top, brightGreen));
                    }

                    candidates.Add(new Engine.WaypointEditor.Handle
                    {
                        GridId   = wp.GridId,
                        Number   = wp.Number,
                        // Give WaypointEditor the current authoritative position so a fresh
                        // click hits the crosshair where it's actually drawn.
                        ScenePos = (isSelected && isDragging) ? selectedHandle.Value.ScenePos : ToScene(wp),
                    });
                }
            }

            Engine.WaypointEditor.SetCandidates(candidates);
            Engine.SetPathGridLines(lines, onTop);
        }

        // Builds and pushes the zone-point primitive lists AND the editor's candidate
        // handle set. Runs every frame — every row renders at its health color; the
        // selected row also gets corner + Z-face handles; and the editor's candidate
        // list is refreshed so a click near any glyph engages the drag.
        void UpdateZonePoints()
        {
            var emptyLines = System.Array.Empty<(Vector3, Vector3, Vector4)>();
            var emptyTris  = System.Array.Empty<(Vector3, Vector3, Vector3, Vector4)>();

            if (ZonePointManager.ZonePoints.Count == 0 && ZonePointManager.IncomingPoints.Count == 0)
            {
                Engine.SetZonePointPrimitives(emptyLines, emptyTris);
                Engine.ZonePointEditor.SetCandidates(System.Array.Empty<ZonePointEditor.Handle>());
                return;
            }

            CheckWallSides();
            var selected = ZonePointManager.Selected;

            // Recompute sandwich status for every owned row. Cheap enough to run per frame
            // (dozens × dozens ≤ a few hundred comparisons); avoids invalidation bookkeeping
            // and reflects target-coord edits immediately.
            SandwichResults.Clear();
            foreach (var zp in ZonePointManager.ZonePoints)
            {
                var r = ZonePointSystem.SandwichDetector.Check(zp, ZonePointManager.PeerZoneRows);
                if (r.Sandwiched) SandwichResults[zp.Row.Id] = r;
            }

            var built = ZonePointSystem.ZonePointPrimitiveBuilder.Build(
                ZonePointManager.ZonePoints,
                ZonePointManager.IncomingPoints,
                selected,
                Engine.ZoneBounds,
                SandwichResults);

            // Handle-glyph lines + candidates. Small crosses at center handles for every
            // zone point; larger contrast crosses at corner/face handles for the selected.
            var handleColor        = new Vector4(0.85f, 0.95f, 1f, 1f);
            var selectedHandleClr  = new Vector4(0.30f, 1.00f, 1.00f, 1f);
            var incomingHandleClr  = new Vector4(0.30f, 0.95f, 1.00f, 1f);
            var candidates = new List<ZonePointEditor.Handle>(
                ZonePointManager.ZonePoints.Count * 3 + ZonePointManager.IncomingPoints.Count);

            const float centerArm = 4f;
            const float handleArm = 6f;

            foreach (var zp in ZonePointManager.ZonePoints)
            {
                // Skip source-wildcard rows for now — their "center" sits at the sentinel
                // coord and dragging it is meaningless without an inspector-level toggle.
                if (zp.HasSourceWildcard) continue;

                var c = zp.SceneCenter;
                built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                    c - new Vector3(centerArm, 0, 0), c + new Vector3(centerArm, 0, 0), handleColor));
                built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                    c - new Vector3(0, centerArm, 0), c + new Vector3(0, centerArm, 0), handleColor));
                built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                    c - new Vector3(0, 0, centerArm), c + new Vector3(0, 0, centerArm), handleColor));

                candidates.Add(new Engine.ZonePointEditor.Handle
                {
                    ZonePointId = zp.Row.Id,
                    Kind        = ZonePointEditor.HandleKind.Center,
                    ScenePos    = c,
                });

                if (ReferenceEquals(zp, selected) && zp.Row.UseNewZoning == 0)
                {
                    var xy = System.MathF.Max(1f, zp.Row.Zrange);
                    // Draw corner + face handles at the row's center Z so they stay visible
                    // even inside a very tall (infinite-Z) volume.
                    var corners = new[]
                    {
                        (ZonePointEditor.HandleKind.CornerXmYm, new Vector3(c.X - xy, c.Y - xy, c.Z)),
                        (ZonePointEditor.HandleKind.CornerXpYm, new Vector3(c.X + xy, c.Y - xy, c.Z)),
                        (ZonePointEditor.HandleKind.CornerXpYp, new Vector3(c.X + xy, c.Y + xy, c.Z)),
                        (ZonePointEditor.HandleKind.CornerXmYp, new Vector3(c.X - xy, c.Y + xy, c.Z)),
                    };
                    foreach (var (kind, pos) in corners)
                    {
                        AddHandleCross(built.Lines, pos, handleArm, selectedHandleClr);
                        candidates.Add(new ZonePointEditor.Handle { ZonePointId = zp.Row.Id, Kind = kind, ScenePos = pos });
                    }

                    // On the box as it is drawn. Dragging one gives a box without a limit its height.
                    var zHalf = zp.Row.MaxZDiff == 0
                        ? ZonePointSystem.ZonePointPrimitiveBuilder.InfiniteZHalfExtent
                        : System.MathF.Max(1f, zp.Row.MaxZDiff);
                    var faceZm = new Vector3(c.X, c.Y, c.Z - zHalf);
                    var faceZp = new Vector3(c.X, c.Y, c.Z + zHalf);
                    AddHandleCross(built.Lines, faceZm, handleArm, selectedHandleClr);
                    AddHandleCross(built.Lines, faceZp, handleArm, selectedHandleClr);
                    candidates.Add(new ZonePointEditor.Handle { ZonePointId = zp.Row.Id, Kind = ZonePointEditor.HandleKind.FaceZm, ScenePos = faceZm });
                    candidates.Add(new ZonePointEditor.Handle { ZonePointId = zp.Row.Id, Kind = ZonePointEditor.HandleKind.FaceZp, ScenePos = faceZp });
                }
                else if (ReferenceEquals(zp, selected) && (zp.Row.UseNewZoning == 1 || zp.Row.UseNewZoning == 2))
                {
                    // Plane-crossing end-cap handles. Position depends on mode:
                    //   mode 1 (X-plane, perpendicular = scene X axis) → handles at (min/maxVert, c.Y, c.Z)
                    //   mode 2 (Y-plane, perpendicular = scene Y axis) → handles at (c.X, min/maxVert, c.Z)
                    Vector3 minPos, maxPos;
                    if (zp.Row.UseNewZoning == 1)
                    {
                        minPos = new Vector3(zp.Row.MinVert, c.Y, c.Z);
                        maxPos = new Vector3(zp.Row.MaxVert, c.Y, c.Z);
                    }
                    else
                    {
                        minPos = new Vector3(c.X, zp.Row.MinVert, c.Z);
                        maxPos = new Vector3(c.X, zp.Row.MaxVert, c.Z);
                    }
                    AddHandleCross(built.Lines, minPos, handleArm, selectedHandleClr);
                    AddHandleCross(built.Lines, maxPos, handleArm, selectedHandleClr);
                    candidates.Add(new ZonePointEditor.Handle { ZonePointId = zp.Row.Id, Kind = ZonePointEditor.HandleKind.PlaneEndMinVert, ScenePos = minPos });
                    candidates.Add(new ZonePointEditor.Handle { ZonePointId = zp.Row.Id, Kind = ZonePointEditor.HandleKind.PlaneEndMaxVert, ScenePos = maxPos });
                }
            }

            // Incoming rows: only a center-handle candidate (at the landing coord) so
            // clicking the pad selects the row for inspector heading edit. IsIncoming=true
            // makes TrySelect prefer this over any overlapping owned-box handles that
            // would otherwise win the depth sort.
            foreach (var zp in ZonePointManager.IncomingPoints)
            {
                candidates.Add(new ZonePointEditor.Handle
                {
                    ZonePointId = zp.Row.Id,
                    Kind        = ZonePointEditor.HandleKind.Center,
                    ScenePos    = zp.SceneTarget,
                    IsIncoming  = true,
                });
            }

            // Drag-to-create preview. When the user is mid-drag with an active creation
            // mode, sketch the pending shape in a distinct yellow so they can see what
            // they're about to commit.
            if (ActiveCreation != CreationMode.None
                && _creationDragStart.HasValue && _creationDragCurrent.HasValue)
            {
                var start = _creationDragStart.Value;
                var end   = _creationDragCurrent.Value;
                var previewWire = new Vector4(1.0f, 0.85f, 0.20f, 1.0f);
                var previewFill = new Vector4(1.0f, 0.85f, 0.20f, 0.20f);

                if (ActiveCreation == CreationMode.DrawBox)
                {
                    // Ground-hugging rectangle. Preview the SQUARE-fit that the box will
                    // actually snap to (max of width/height) — that's what commit produces.
                    var cx = (start.X + end.X) * 0.5f;
                    var cy = (start.Y + end.Y) * 0.5f;
                    var cz = (start.Z + end.Z) * 0.5f;
                    var half = System.MathF.Max(1f, System.MathF.Max(
                        System.MathF.Abs(end.X - start.X) * 0.5f,
                        System.MathF.Abs(end.Y - start.Y) * 0.5f));
                    var min = new Vector3(cx - half, cy - half, cz - 5f);
                    var max = new Vector3(cx + half, cy + half, cz + 5f);
                    var v000 = new Vector3(min.X, min.Y, min.Z);
                    var v100 = new Vector3(max.X, min.Y, min.Z);
                    var v110 = new Vector3(max.X, max.Y, min.Z);
                    var v010 = new Vector3(min.X, max.Y, min.Z);
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(v000, v100, previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(v100, v110, previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(v110, v010, previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(v010, v000, previewWire));
                    built.Tris.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Tri(v000, v100, v110, previewFill));
                    built.Tris.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Tri(v000, v110, v010, previewFill));
                }
                else if (ActiveCreation == CreationMode.DrawPlane)
                {
                    // A tall thin wall along the drag line. Height = a modest preview
                    // (real plane extends to zone bounds; showing that at 2000px scale
                    // during drag is visually noisy).
                    var mid = new Vector3(
                        (start.X + end.X) * 0.5f,
                        (start.Y + end.Y) * 0.5f,
                        (start.Z + end.Z) * 0.5f);
                    var height = 80f;
                    var top   = mid + new Vector3(0, 0, height);
                    var bot   = mid - new Vector3(0, 0, height);
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(start, end, previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                        new Vector3(start.X, start.Y, start.Z + height),
                        new Vector3(end.X, end.Y, end.Z + height), previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                        new Vector3(start.X, start.Y, start.Z),
                        new Vector3(start.X, start.Y, start.Z + height), previewWire));
                    built.Lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(
                        new Vector3(end.X, end.Y, end.Z),
                        new Vector3(end.X, end.Y, end.Z + height), previewWire));
                }
            }

            var lines = new (Vector3, Vector3, Vector4)[built.Lines.Count];
            for (int i = 0; i < built.Lines.Count; i++)
                lines[i] = (built.Lines[i].A, built.Lines[i].B, built.Lines[i].Color);

            var tris = new (Vector3, Vector3, Vector3, Vector4)[built.Tris.Count];
            for (int i = 0; i < built.Tris.Count; i++)
                tris[i] = (built.Tris[i].A, built.Tris[i].B, built.Tris[i].C, built.Tris[i].Color);

            // Body candidates for the click hit-test fallback — every owned zone-point
            // box contributes its AABB (using the SAME clamping the renderer applies for
            // infinite-Z boxes so visible and clickable stay in sync). Clicking the box
            // wireframe/fill selects the box even though the tiny 12px center handle is
            // otherwise the only precise target.
            var bodies = new List<ZonePointEditor.BoxBody>(ZonePointManager.ZonePoints.Count);
            foreach (var zp in ZonePointManager.ZonePoints)
            {
                var aabb = ZonePointSystem.ZonePointPrimitiveBuilder.TryGetBoxSceneAabb(zp, Engine.ZoneBounds);
                if (!aabb.HasValue) continue;
                bodies.Add(new ZonePointEditor.BoxBody
                {
                    ZonePointId = zp.Row.Id,
                    Min         = aabb.Value.Min,
                    Max         = aabb.Value.Max,
                    Center      = zp.SceneCenter,
                });
            }
            Engine.ZonePointEditor.SetBodyCandidates(bodies);

            Engine.SetZonePointPrimitives(lines, tris);
            Engine.ZonePointEditor.SetCandidates(candidates);
        }

        static void AddHandleCross(List<ZonePointSystem.ZonePointPrimitiveBuilder.Line> lines, Vector3 pos, float arm, Vector4 color)
        {
            lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(pos - new Vector3(arm, 0, 0), pos + new Vector3(arm, 0, 0), color));
            lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(pos - new Vector3(0, arm, 0), pos + new Vector3(0, arm, 0), color));
            lines.Add(new ZonePointSystem.ZonePointPrimitiveBuilder.Line(pos - new Vector3(0, 0, arm), pos + new Vector3(0, 0, arm), color));
        }
    }
}

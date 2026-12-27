using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace VisualEQ.EditSystem
{
    // Per-zone pending edits, serialized to JSON at %APPDATA%\VisualEQ\pending\<zone>.json.
    // Only mutated items appear — an unmodified spawn is not present in Spawns.
    //
    // Every edit records both the original DB values (for revert-to-source) and the current
    // in-progress values (for commit + session recovery). Commit writes Current* to DB and
    // clears the buffer.
    public class EditBuffer
    {
        public string Zone { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime LastModifiedAt { get; set; }

        // Bump when the on-disk shape changes. EditBufferManager will refuse to load
        // buffers whose version is higher than the current code understands.
        //   v1 — spawns + grid entries only
        //   v2 — adds ZonePoints (trilogy_zone_points edits, position + size only)
        //   v3 — adds scalar fields to ZonePointEdit (target/heading/mode/keep*/plane bounds)
        //   v4 — adds ZonePointInserts + ZonePointDeletes for new-row / delete-row support
        //   v5 — adds Centerpoint on GridEntryEdit, plus Grids + GridEntryInserts +
        //        GridEntryDeletes for grid metadata edits and per-waypoint add/delete
        //   v6 — adds GridInserts for whole-grid creation (temp id → real id at commit)
        //   v7 — adds SpawnDeletes for pending spawn2 row removals (delete-key + commit)
        //   v8 — adds SpawnInserts for pending spawn2 duplicates. Each carries the cloned
        //        spawngroup name + spawnentries so commit can INSERT spawngroup → spawnentries
        //        → spawn2 in one go, then remap the negative TempSpawnId to the real
        //        AUTO_INCREMENT id on the in-memory SpawnPoint.
        //   v9 — NPC field edits. NpcEdit gets sparse OriginalValues / CurrentValues
        //        dictionaries keyed by SQL column name, so a ~100-column table doesn't
        //        require 200 property pairs. Type parsing at commit time is driven by
        //        NpcFieldCatalog.
        //   v10 — NPC faction entries (Slice 5). NpcFactionEntries dict keyed by
        //         "npcFactionId:factionId"; each entry carries Original (null →
        //         insert) + Current (null → delete) so the three ops share one
        //         collection.
        //   v11 — Loot editor CRUD (Slice 6b). Two new op dicts, same encoding
        //         pattern as v10: LootTableEntries keyed by
        //         "loottableId:lootdropId" (which lootdrops sit under a
        //         loottable, with roll params), and LootDropEntries keyed by
        //         "lootdropId:itemId" (which items sit under a lootdrop, with
        //         chance / equip / etc.).
        //   v12 — Loottable header edits (Slice 6c follow-up). LootTables dict
        //         keyed by loottable id; each LootTableEdit holds sparse
        //         OriginalValues / CurrentValues (name / mincash / maxcash /
        //         avgcoin) mirroring the NpcEdit shape.
        //   v13 — npc_faction header edits (Slice 7b). NpcFactions dict keyed
        //         by npc_faction id; each NpcFactionEdit holds sparse
        //         OriginalValues / CurrentValues (name / primaryfaction /
        //         ignore_primary_assist), same shape as v12.
        //   v14 — spawnentry per-row ops (add-npc-to-spawngroup slice). Insert /
        //         update / delete of individual (spawngroupID, npcID) rows share
        //         one SpawnEntries dict keyed by "spawngroupID:npcID"; encoding
        //         mirrors NpcFactionEntryOp — Original null → INSERT, Current
        //         null → DELETE, both non-null → UPDATE. Pending-insert
        //         spawngroups (SpawnInsert entries) mutate their own
        //         SpawnInsert.Entries list instead of touching this dict, since
        //         their spawngroupID isn't known until commit.
        //   v15 — SpawnEdit gains OriginalPathGrid / CurrentPathGrid so the
        //         grid-picker in Spawn Info can assign / clear pathgrid on an
        //         existing spawn. v14 buffers deserialize with both fields at 0;
        //         EditCommitter guards the UPDATE with "Current != Original" so
        //         a legacy buffer never wipes an unrelated spawn's pathgrid.
        //   v16 — adds GridRewrites: all waypoints of a grid replaced at once (Grid Health).
        //   v17 — adds Doors.
        //   v18 — adds Areas, and SpawnInsert.Area for the areas of new spawns.
        public const int CurrentSchemaVersion = 18;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public Dictionary<int, SpawnEdit> Spawns { get; set; } = new Dictionary<int, SpawnEdit>();

        // Pending spawn2 row deletes — DB ids of rows the user removed via Delete key or
        // sidebar. The removed SpawnPoint object is held live in SpawnManager.HiddenSpawnPoints
        // so Revert / Discard can re-attach it to the scene without a DB round-trip; a fresh
        // session load re-fetches from DB and hides again by matching this set.
        public Dictionary<int, SpawnDelete> SpawnDeletes { get; set; } = new Dictionary<int, SpawnDelete>();

        // Pending spawn2 row inserts — keyed by their negative temp id (see
        // SpawnManager.NextTempSpawnId). On commit each becomes a three-step INSERT
        // (spawngroup → spawnentries → spawn2) and its returned AUTO_INCREMENT spawn2 id
        // replaces the temp id on the in-memory SpawnPoint via Controller.OnCommitSucceeded.
        public Dictionary<int, SpawnInsert> SpawnInserts { get; set; } = new Dictionary<int, SpawnInsert>();
        public Dictionary<string, GridEntryEdit> GridEntries { get; set; } = new Dictionary<string, GridEntryEdit>();
        public Dictionary<int, ZonePointEdit> ZonePoints { get; set; } = new Dictionary<int, ZonePointEdit>();

        // Pending inserts — keyed by their negative temp id (see ZonePointManager.NextTempId).
        // On commit each becomes an INSERT and its returned AUTO_INCREMENT id replaces the
        // temp id on the in-memory ZonePoint.
        public Dictionary<int, ZonePointInsert> ZonePointInserts { get; set; } = new Dictionary<int, ZonePointInsert>();

        // Pending deletes — DB ids of rows the user removed. Excludes pending-insert rows
        // (those are dropped straight from ZonePointInserts instead of being tracked here).
        public HashSet<int> ZonePointDeletes { get; set; } = new HashSet<int>();

        // Grid metadata edits (grid.type / grid.type2). Key = "gridId:zoneId".
        public Dictionary<string, GridEdit> Grids { get; set; } = new Dictionary<string, GridEdit>();

        // Pending waypoint inserts. Key = "gridId:number". Number for a pending insert is
        // determined at edit time (append at max+1 within the grid).
        public Dictionary<string, GridEntryInsert> GridEntryInserts { get; set; } = new Dictionary<string, GridEntryInsert>();

        // Pending waypoint deletes. Key = "gridId:number". Row snapshot is preserved so
        // Discard/Revert can restore the waypoint into the scene.
        public Dictionary<string, GridEntryDelete> GridEntryDeletes { get; set; } = new Dictionary<string, GridEntryDelete>();

        // Pending whole-grid inserts. Key = negative temp id (see Controller.NextTempGridId).
        // On commit each becomes an INSERT into `grid` with a MAX(id)+1 resolution; the real
        // id then replaces the temp id via post-commit ZoneGrids reload. The seed waypoint
        // for a new grid is a normal GridEntryInsert entry with GridId = temp id.
        public Dictionary<int, GridInsert> GridInserts { get; set; } = new Dictionary<int, GridInsert>();

        // Grids whose waypoints were all replaced at once, by grid id. Committed before the
        // per-waypoint changes above, which refer to the new waypoints.
        public Dictionary<int, GridRewrite> GridRewrites { get; set; } = new Dictionary<int, GridRewrite>();

        // Changed, new and deleted doors, by doors.id. New ones have an id below 0.
        public Dictionary<int, DoorEdit> Doors { get; set; } = new Dictionary<int, DoorEdit>();

        // Changed areas where NPCs wander, by spawngroup.id. That of a new spawn is in its SpawnInsert.
        public Dictionary<int, AreaEdit> Areas { get; set; } = new Dictionary<int, AreaEdit>();

        // Pending changes to single waypoints, or to the type, of a grid.
        public bool HasWaypointEdits(int gridId) =>
            GridEntries.Values.Any(e => e.GridId == gridId) || GridEntryInserts.Values.Any(e => e.GridId == gridId) ||
            GridEntryDeletes.Values.Any(e => e.GridId == gridId) || Grids.Values.Any(e => e.Id == gridId);

        // Reserved for Phase 5.9+ (npc_types edits).
        public Dictionary<int, NpcEdit> Npcs { get; set; } = new Dictionary<int, NpcEdit>();

        // Pending npc_faction_entries operations (Slice 5). Key = "npcFactionId:factionId".
        // Each NpcFactionEntryOp carries Original (null → this op is an insert) and
        // Current (null → this op is a delete); both non-null → update. If a user
        // adds an entry then removes it before commit, the op is dropped from this
        // dict entirely (walk-back cleanup — matches NpcEdit's pattern).
        public Dictionary<string, NpcFactionEntryOp> NpcFactionEntries { get; set; }
            = new Dictionary<string, NpcFactionEntryOp>();

        // Pending loottable_entries operations (Slice 6b). Key = "loottableId:
        // lootdropId". Same Original/Current null-encoding as NpcFactionEntries:
        // insert / update / delete share one collection.
        public Dictionary<string, LootTableEntryOp> LootTableEntries { get; set; }
            = new Dictionary<string, LootTableEntryOp>();

        // Pending lootdrop_entries operations (Slice 6b). Key = "lootdropId:
        // itemId". Same encoding pattern.
        public Dictionary<string, LootDropEntryOp> LootDropEntries { get; set; }
            = new Dictionary<string, LootDropEntryOp>();

        // Pending loottable-header edits (Slice 6c follow-up). Key = loottable id.
        // Sparse per-field updates — CurrentValues holds only the columns the
        // user touched, same shape as NpcEdit.
        public Dictionary<int, LootTableEdit> LootTables { get; set; }
            = new Dictionary<int, LootTableEdit>();

        // Pending npc_faction header edits (Slice 7b). Key = npc_faction id.
        // Same sparse-per-field shape as LootTables — CurrentValues carries
        // just the columns the user touched, EditCommitter builds a dynamic
        // UPDATE SET at commit.
        public Dictionary<int, NpcFactionRowEdit> NpcFactions { get; set; }
            = new Dictionary<int, NpcFactionRowEdit>();

        // Pending spawnentry ops (v14) — insert / update / delete of individual
        // (spawngroupID, npcID) rows in an existing spawngroup. Key =
        // "spawngroupID:npcID". Original/Current null-encoding matches
        // NpcFactionEntryOp so one collection covers all three ops. Ops that
        // target a pending-insert spawngroup (SpawnInsert entry, negative temp
        // id, unresolved spawngroupID) mutate the SpawnInsert.Entries list in
        // place instead of landing here — the commit path for SpawnInserts
        // already writes those entries.
        public Dictionary<string, SpawnEntryOp> SpawnEntries { get; set; }
            = new Dictionary<string, SpawnEntryOp>();

        public bool IsEmpty =>
            Spawns.Count == 0 && SpawnDeletes.Count == 0 && SpawnInserts.Count == 0 && GridEntries.Count == 0 &&
            ZonePoints.Count == 0 && ZonePointInserts.Count == 0 && ZonePointDeletes.Count == 0 &&
            Grids.Count == 0 && GridInserts.Count == 0 && GridRewrites.Count == 0 &&
            GridEntryInserts.Count == 0 && GridEntryDeletes.Count == 0 &&
            Npcs.Count == 0 && NpcFactionEntries.Count == 0 &&
            LootTableEntries.Count == 0 && LootDropEntries.Count == 0 &&
            LootTables.Count == 0 && NpcFactions.Count == 0 &&
            SpawnEntries.Count == 0 && Doors.Count == 0 && Areas.Count == 0;
        public int TotalPending =>
            Spawns.Count + SpawnDeletes.Count + SpawnInserts.Count + GridEntries.Count +
            ZonePoints.Count + ZonePointInserts.Count + ZonePointDeletes.Count +
            Grids.Count + GridInserts.Count + GridRewrites.Count +
            GridEntryInserts.Count + GridEntryDeletes.Count +
            Npcs.Count + NpcFactionEntries.Count +
            LootTableEntries.Count + LootDropEntries.Count +
            LootTables.Count + NpcFactions.Count +
            SpawnEntries.Count + Doors.Count + Areas.Count;

        // Composite key helper for npc_faction_entries: (npcFactionId, factionId).
        public static string NpcFactionEntryKey(int npcFactionId, int factionId) =>
            $"{npcFactionId}:{factionId}";

        // Composite key helpers for the loot editor buffer (Slice 6b).
        public static string LootTableEntryKey(int loottableId, int lootdropId) =>
            $"{loottableId}:{lootdropId}";

        public static string LootDropEntryKey(int lootdropId, int itemId) =>
            $"{lootdropId}:{itemId}";

        // Composite key helper for grid entries: (gridId, number).
        public static string GridEntryKey(int gridId, int number) => $"{gridId}:{number}";

        // Composite key helper for grid metadata: (gridId, zoneId).
        public static string GridKey(int gridId, int zoneId) => $"{gridId}:{zoneId}";

        // Composite key helper for spawnentry ops: (spawngroupID, npcID).
        public static string SpawnEntryKey(int spawnGroupId, int npcId) =>
            $"{spawnGroupId}:{npcId}";
    }

    // The row as the database has it (null: a new door) and as it will be (null: deleted).
    public class DoorEdit
    {
        public Database.Models.Door Original { get; set; }
        public Database.Models.Door Current { get; set; }
    }

    // The columns of a spawn group that say where its NPCs wander. No row is added or deleted.
    public class AreaEdit
    {
        public Database.Models.WanderArea Original { get; set; }
        public Database.Models.WanderArea Current { get; set; }

        // Whose area it is, for the list of unsaved changes.
        public string DisplayName { get; set; }
    }

    public class SpawnEdit
    {
        public int SpawnId { get; set; }

        // DB-space coordinates (X = east/west, Y = north/south, Z = up).
        public float OriginalX { get; set; }
        public float OriginalY { get; set; }
        public float OriginalZ { get; set; }
        public float OriginalHeading { get; set; }

        public float CurrentX { get; set; }
        public float CurrentY { get; set; }
        public float CurrentZ { get; set; }
        public float CurrentHeading { get; set; }

        // v15 — spawn2.pathgrid assignment. Default 0 = "no grid" so v14 buffers
        // deserialize benignly (Current == Original == 0 → commit skips the pathgrid
        // UPDATE for those legacy entries).
        public int OriginalPathGrid { get; set; }
        public int CurrentPathGrid { get; set; }

        // Human-readable label for the sidebar list (populated at edit time from the primary
        // NPC's name). Not authoritative — DB is source of truth on commit.
        public string DisplayName { get; set; }
        public DateTime LastModifiedAt { get; set; }
    }

    // Pending spawn2 row delete. Persisted fields are only what the sidebar + commit need:
    // the id (PK for the DELETE statement) and a display label. The live SpawnPoint that
    // was removed from the scene is held in SpawnManager.HiddenSpawnPoints so Revert /
    // Discard can splice it back without reloading from DB.
    public class SpawnDelete
    {
        public int SpawnId { get; set; }
        public string DisplayName { get; set; }
        public DateTime DeletedAt { get; set; }

        // The unsaved change the NPC had when it was removed. It comes back with the NPC. Not in
        // the file, because a new session loads the NPC the way the database has it.
        [JsonIgnore]
        public SpawnEdit UnsavedEdit { get; set; }
    }

    // Pending spawn2 duplicate. Carries every field the three-step commit INSERT chain
    // needs: spawngroup metadata (name — UNIQUE in DB, so generated at duplicate time),
    // per-entry NPC rotation, and the spawn2 row itself. The in-scene SpawnPoint is
    // built at duplicate time and re-hydrated on session recovery via ApplyPendingBuffer
    // (which re-runs the same model-resolution pipeline used by the initial zone load).
    //
    // TempSpawnId is a negative sentinel from SpawnManager.NextTempSpawnId(); real
    // spawn2 ids are always positive AUTO_INCREMENT so a negative id unambiguously
    // marks a pre-commit row throughout scene + buffer.
    public class SpawnInsert
    {
        public int TempSpawnId { get; set; }

        // For sidebar display + revert (which restores the source spawn's DB record shape).
        public int SourceSpawnId { get; set; }
        public string DisplayName { get; set; }

        // spawngroup row — cloned from source. Name is generated unique at duplicate time
        // (spawngroup.name has a UNIQUE constraint); everything else stays default, but for the area.
        public string SpawnGroupName { get; set; }

        // Where it wanders; null when it never did.
        public Database.Models.WanderArea Area { get; set; }

        // spawn2 row fields — DB-space X/Y/Z (X = east/west, Y = north/south, Z = up).
        public string Zone { get; set; }
        public short Version { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Heading { get; set; }
        public int RespawnTime { get; set; }
        public int Variance { get; set; }
        public int PathGrid { get; set; }
        public byte Animation { get; set; }

        // NPC rotation — cloned from source's spawnentries. Chances preserved verbatim.
        public List<SpawnInsertEntry> Entries { get; set; } = new List<SpawnInsertEntry>();

        public DateTime CreatedAt { get; set; }
    }

    public class SpawnInsertEntry
    {
        public int NpcId { get; set; }
        public int Chance { get; set; }
    }

    public class GridEntryEdit
    {
        public int GridId { get; set; }
        public int Number { get; set; }

        public float OriginalX { get; set; }
        public float OriginalY { get; set; }
        public float OriginalZ { get; set; }
        public float OriginalHeading { get; set; }
        public int OriginalPause { get; set; }
        public byte OriginalCenterpoint { get; set; }

        public float CurrentX { get; set; }
        public float CurrentY { get; set; }
        public float CurrentZ { get; set; }
        public float CurrentHeading { get; set; }
        public int CurrentPause { get; set; }
        public byte CurrentCenterpoint { get; set; }

        public DateTime LastModifiedAt { get; set; }
    }

    // Grid-level metadata edits (grid.type / grid.type2). ZoneId is stored so the commit
    // WHERE clause can key on the composite PK; the runtime grid revert uses (gridId, zoneId).
    public class GridEdit
    {
        public int Id { get; set; }
        public int ZoneId { get; set; }
        public int OriginalType { get; set; }
        public int OriginalType2 { get; set; }
        public int CurrentType { get; set; }
        public int CurrentType2 { get; set; }
        public DateTime LastModifiedAt { get; set; }
    }

    // All waypoints and the type of a grid, before and after. Original is what the database had.
    public class GridRewrite
    {
        public int GridId { get; set; }
        public int ZoneId { get; set; }
        public int OriginalType { get; set; }
        public int CurrentType { get; set; }
        public List<VisualEQ.Database.Models.GridEntry> Original { get; set; }
        public List<VisualEQ.Database.Models.GridEntry> Current { get; set; }
        public DateTime LastModifiedAt { get; set; }
    }

    // Pending waypoint insert. Number is chosen at edit time (append at max+1). ZoneId is
    // carried so the commit doesn't need to re-resolve it from the zone lookup.
    public class GridEntryInsert
    {
        public int GridId { get; set; }
        public int ZoneId { get; set; }
        public int Number { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Heading { get; set; }
        public int Pause { get; set; }
        public byte Centerpoint { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    // Pending whole-grid insert. Real (id, zoneid) PK gets assigned at commit time via
    // MAX(id)+1 within the transaction; TempId is the negative sentinel used in-scene
    // and as the GridEntryInsert.GridId of the seed waypoint until commit remaps it.
    public class GridInsert
    {
        public int TempId { get; set; }
        public int ZoneId { get; set; }
        public int Type { get; set; }
        public int Type2 { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    // Pending waypoint delete. Snapshot of the removed row so Discard/Revert can restore it.
    public class GridEntryDelete
    {
        public int GridId { get; set; }
        public int ZoneId { get; set; }
        public int Number { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Heading { get; set; }
        public int Pause { get; set; }
        public byte Centerpoint { get; set; }
        public DateTime DeletedAt { get; set; }
    }

    // Pending npc_types field edits. Storage is sparse: each entry only holds the columns
    // the user has actually touched. Keys are SQL column names (lowercase, matches
    // npc_types schema); values are stringified via InvariantCulture on write and parsed
    // per catalog on commit. A hardcoded per-field pair (like SpawnEdit's OriginalX etc.)
    // would need ~200 properties for the ~100 editable columns — sparse dict keeps the
    // JSON small and lets us grow the field set without model changes.
    //
    // Contract: OriginalValues[k] is the DB-baseline value at first-touch; CurrentValues[k]
    // is the in-progress value. If a subsequent edit walks a field back to its original,
    // both entries for that key are removed. When both dicts are empty, the whole NpcEdit
    // is removed from buffer.Npcs so commit sees no pending change.
    public class NpcEdit
    {
        public int NpcId { get; set; }
        public string DisplayName { get; set; }
        public Dictionary<string, string> OriginalValues { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> CurrentValues  { get; set; } = new Dictionary<string, string>();
        public DateTime LastModifiedAt { get; set; }
    }

    // One pending operation on npc_faction_entries. Original + Current combine to
    // encode all three ops in a single collection:
    //   Original == null && Current != null  → INSERT (new row)
    //   Original != null && Current != null  → UPDATE (Value/NpcValue/Temp change)
    //   Original != null && Current == null  → DELETE
    //   Original == null && Current == null  → invalid; the op should have been
    //                                          removed from buffer.NpcFactionEntries
    //
    // NpcFactionId + FactionId are duplicated onto the snapshots so the commit path
    // can DELETE by (npcFactionId, factionId) without cross-referencing the dict key.
    public class NpcFactionEntryOp
    {
        public int NpcFactionId { get; set; }
        public int FactionId    { get; set; }
        public NpcFactionEntrySnapshot Original { get; set; }
        public NpcFactionEntrySnapshot Current  { get; set; }
        public DateTime LastModifiedAt { get; set; }
        // Display-only cache of the faction name captured at edit time (from the
        // baseline row's LEFT JOIN, or from the FK picker's selection). Not
        // written back to the DB — the commit path only touches nfe columns. Used
        // by the sidebar overlay merge so newly-INSERTed rows still show a name
        // in the editor before the next reload.
        public string FactionName { get; set; }
    }

    // Flat serializable copy of one npc_faction_entries row. Kept separate from
    // Database.Models.NpcFactionEntry so the buffer JSON is decoupled from the
    // read-side model (schema drift on either side stays independent).
    public class NpcFactionEntrySnapshot
    {
        public int   Value    { get; set; }
        public sbyte NpcValue { get; set; }
        public sbyte Temp     { get; set; }
    }

    // ─── Slice 6b: loot editor ops ────────────────────────────────────────
    //
    // Same encoding as NpcFactionEntryOp — Original/Current null-pairing lets
    // the three ops (insert / update / delete) share one collection. Composite
    // PK columns duplicated onto the op so the commit path can DELETE without
    // parsing the dict key.
    public class LootTableEntryOp
    {
        public int LoottableId { get; set; }
        public int LootdropId  { get; set; }
        public LootTableEntrySnapshot Original { get; set; }
        public LootTableEntrySnapshot Current  { get; set; }
        public DateTime LastModifiedAt { get; set; }
        // Display-only cache of the lootdrop's name so newly-INSERTed rows
        // still render a readable label in the editor pre-commit.
        public string LootdropName { get; set; }
    }

    public class LootTableEntrySnapshot
    {
        public byte  Multiplier  { get; set; }
        public byte  DropLimit   { get; set; }
        public byte  MinDrop     { get; set; }
        public float Probability { get; set; }
    }

    public class LootDropEntryOp
    {
        public int LootdropId { get; set; }
        public int ItemId     { get; set; }
        public LootDropEntrySnapshot Original { get; set; }
        public LootDropEntrySnapshot Current  { get; set; }
        public DateTime LastModifiedAt { get; set; }
        // Display-only cache of the item's name (captured from either the
        // baseline row's JOIN or the search picker's selection).
        public string ItemName { get; set; }
    }

    public class LootDropEntrySnapshot
    {
        public ushort ItemCharges     { get; set; }
        public byte   EquipItem       { get; set; }
        public float  Chance          { get; set; }
        public float  DisabledChance  { get; set; }
        public ushort TrivialMinLevel { get; set; }
        public ushort TrivialMaxLevel { get; set; }
        public byte   Multiplier      { get; set; }
        public ushort NpcMinLevel     { get; set; }
        public ushort NpcMaxLevel     { get; set; }
    }

    // Sparse per-field edit for one loottable row (Slice 6c follow-up).
    // Mirrors NpcEdit — Original/Current dicts keyed by column name, so the
    // commit path can build a dynamic SET clause for just the fields the user
    // touched. Currently used for name / mincash / maxcash / avgcoin; adding a
    // new column is a single-line entry in LootTableFieldCatalog + a case in
    // the widget wiring.
    public class LootTableEdit
    {
        public int LoottableId { get; set; }
        public string DisplayName { get; set; }
        public Dictionary<string, string> OriginalValues { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> CurrentValues  { get; set; } = new Dictionary<string, string>();
        public DateTime LastModifiedAt { get; set; }
    }

    // Slice 7b — sparse per-field edit for one npc_faction row. Same shape
    // as LootTableEdit. Field set: name / primaryfaction / ignore_primary_assist.
    public class NpcFactionRowEdit
    {
        public int NpcFactionId { get; set; }
        public string DisplayName { get; set; }
        public Dictionary<string, string> OriginalValues { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> CurrentValues  { get; set; } = new Dictionary<string, string>();
        public DateTime LastModifiedAt { get; set; }
    }

    // One pending operation on spawnentry (v14). Same Original/Current
    // null-encoding as NpcFactionEntryOp:
    //   Original == null && Current != null  → INSERT
    //   Original != null && Current != null  → UPDATE (Chance change)
    //   Original != null && Current == null  → DELETE
    // Walk-back cleanup: if the user edits chance then reverts to the baseline
    // (or adds then removes a fresh entry pre-commit), the op is dropped from
    // the dict entirely so a "no-op" commit doesn't hit the DB.
    //
    // Only used for spawnentries owned by *persisted* spawngroups (real
    // spawngroupID). Pending-insert spawngroups (SpawnInsert entries) route
    // per-entry edits through their SpawnInsert.Entries list because their
    // spawngroupID isn't assigned until commit.
    public class SpawnEntryOp
    {
        public int SpawnGroupId { get; set; }
        public int NpcId { get; set; }
        public SpawnEntrySnapshot Original { get; set; }
        public SpawnEntrySnapshot Current { get; set; }
        public DateTime LastModifiedAt { get; set; }
        // Display-only cache of the NPC's name (captured from the sidebar's
        // existing entry list or from the picker's selection). Not written
        // to the DB — spawnentry has no name column — but lets the sidebar
        // overlay show a readable label for pending INSERTs before the next
        // reload rehydrates full NpcType rows.
        public string NpcName { get; set; }
    }

    // Flat serializable copy of one spawnentry row. Kept separate from
    // Database.Models.SpawnEntry so buffer JSON stays independent from the
    // read-side model.
    public class SpawnEntrySnapshot
    {
        public int Chance { get; set; }
    }

    // A brand-new trilogy_zone_points row waiting to be INSERTed on commit. Holds every
    // schema column plus a negative temp id that the in-memory ZonePoint uses as its
    // Row.Id until the INSERT lands and the real AUTO_INCREMENT id is stitched back in.
    public class ZonePointInsert
    {
        public int TempId { get; set; }
        public string Zone { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Heading { get; set; }
        public string TargetZone { get; set; }
        public float TargetX { get; set; }
        public float TargetY { get; set; }
        public float TargetZ { get; set; }
        public int Zrange { get; set; }
        public int MaxZDiff { get; set; }
        public byte UseNewZoning { get; set; }
        public float MinVert { get; set; }
        public float MaxVert { get; set; }
        public float CenterPoint { get; set; }
        public int KeepX { get; set; }
        public int KeepY { get; set; }
        public int KeepZ { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    // One row of pending edits for trilogy_zone_points. Covers every column exposed by
    // the inspector: source position (X/Y/Z), source size (Zrange, MaxZDiff), landing
    // heading, target zone + coords, trigger mode, plane-crossing bounds (MinVert/MaxVert/
    // CenterPoint), and keep-axis flags.
    //
    // v2 buffers written before scalar fields existed load with the scalar Original*/
    // Current* pairs defaulted to 0/null; ApplyPendingBuffer seeds them from the live row
    // so post-load inspector edits still get a valid revert baseline.
    public class ZonePointEdit
    {
        public int Id { get; set; }

        // DB-space coordinates (X = east/west, Y = north/south, Z = up).
        public float OriginalX { get; set; }
        public float OriginalY { get; set; }
        public float OriginalZ { get; set; }
        public int OriginalZrange { get; set; }
        public int OriginalMaxZDiff { get; set; }

        public float CurrentX { get; set; }
        public float CurrentY { get; set; }
        public float CurrentZ { get; set; }
        public int CurrentZrange { get; set; }
        public int CurrentMaxZDiff { get; set; }

        // ─── v3 scalar fields ────────────────────────────────────────────────────────
        public float OriginalHeading { get; set; }
        public float CurrentHeading { get; set; }

        public string OriginalTargetZone { get; set; }
        public string CurrentTargetZone { get; set; }

        public float OriginalTargetX { get; set; }
        public float OriginalTargetY { get; set; }
        public float OriginalTargetZ { get; set; }
        public float CurrentTargetX { get; set; }
        public float CurrentTargetY { get; set; }
        public float CurrentTargetZ { get; set; }

        public byte OriginalUseNewZoning { get; set; }
        public byte CurrentUseNewZoning { get; set; }

        public float OriginalMinVert { get; set; }
        public float OriginalMaxVert { get; set; }
        public float OriginalCenterPoint { get; set; }
        public float CurrentMinVert { get; set; }
        public float CurrentMaxVert { get; set; }
        public float CurrentCenterPoint { get; set; }

        public int OriginalKeepX { get; set; }
        public int OriginalKeepY { get; set; }
        public int OriginalKeepZ { get; set; }
        public int CurrentKeepX { get; set; }
        public int CurrentKeepY { get; set; }
        public int CurrentKeepZ { get; set; }

        // Flip once ApplyPendingBuffer has seeded Original* from the live row for a
        // v2-loaded entry, so subsequent seed passes skip it. Not persisted:
        // EditBufferManager sets it for files that already have the scalar fields.
        [System.Text.Json.Serialization.JsonIgnore]
        public bool ScalarOriginalsSeeded { get; set; }

        // Human-readable label for the sidebar list ("→ felwithea" etc.). Not authoritative.
        public string DisplayName { get; set; }
        public DateTime LastModifiedAt { get; set; }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using VisualEQ.Database.Models;
using VisualEQ.SpawnSystem;

namespace VisualEQ.EditSystem
{
    // Marks a spawn2 row for deletion. Two paths:
    //
    //   Persisted row (Spawn.Id > 0):
    //     Apply  → SpawnManager.Hide + engine/CharacterModels detach + add SpawnDelete
    //              entry. SpawnPoint parked in SpawnManager.HiddenSpawnPoints for revert,
    //              its unsaved change in the SpawnDelete entry.
    //     Revert → SpawnManager.Restore + engine/CharacterModels re-attach + drop entry +
    //              put the unsaved change back.
    //
    //   Pending-insert row (Spawn.Id < 0):
    //     Apply  → engine/CharacterModels detach + SpawnManager.SpawnPoints.Remove +
    //              drop the SpawnInsert entry from the buffer. Never lands in
    //              HiddenSpawnPoints — the row was never in the DB to begin with.
    //     Revert → re-attach the snapshot SpawnPoint to scene + put SpawnInsert back
    //              in the buffer.
    //
    // Session recovery: on zone reload, persisted deletes replay via ApplyPendingBuffer
    // (hides matching just-loaded SpawnPoints). Pending-insert deletes don't need
    // recovery — the buffer.SpawnInserts entry was dropped at Apply time, so the
    // reloaded scene simply won't contain the row.
    public sealed class SpawnDeleteAction : IEditAction
    {
        public int SpawnId { get; }
        public string DisplayName { get; }
        public DateTime Timestamp { get; }
        public bool WasPendingInsert => _pendingInsertSnapshot != null;

        // Held for the pending-insert Revert path — must re-add both the scene node and
        // the buffer entry. For persisted rows this is null; revert flows through
        // SpawnManager.HiddenSpawnPoints instead. Taken again at every Apply: undoing and
        // redoing the duplicate makes a new SpawnPoint.
        SpawnPoint _snapshot;
        SpawnInsert _pendingInsertSnapshot;

        public string Description => WasPendingInsert
            ? $"Deleted new '{DisplayName}' (temp #{SpawnId})"
            : $"Deleted '{DisplayName}' (#{SpawnId})";
        public string TargetKey   => $"spawn:{SpawnId}";

        // pendingInsertSnapshot: pass the current buffer.SpawnInserts entry when
        // sp.Record.Spawn.Id < 0. Controller.DeleteSelectedSpawn handles the lookup so
        // callers don't have to know about the buffer.
        public SpawnDeleteAction(SpawnPoint sp, SpawnInsert pendingInsertSnapshot = null)
        {
            SpawnId                = sp.Record.Spawn.Id;
            DisplayName            = PrimaryName(sp);
            Timestamp              = DateTime.UtcNow;
            _snapshot              = sp;
            _pendingInsertSnapshot = pendingInsertSnapshot;
        }

        public void Apply(Controller controller)
        {
            var sp = controller.SpawnManager.SpawnPoints
                .FirstOrDefault(p => p.Record.Spawn.Id == SpawnId);
            if (sp == null) return; // already removed — idempotent

            if (WasPendingInsert)
            {
                controller.DetachPendingInsertSpawn(sp);
                _snapshot = sp;
                var buffer = controller.PendingBuffer;
                if (buffer != null)
                {
                    if (buffer.SpawnInserts.TryGetValue(SpawnId, out var insert))
                        _pendingInsertSnapshot = insert;
                    buffer.SpawnInserts.Remove(SpawnId);
                    buffer.Spawns.Remove(SpawnId);
                    controller.MarkBufferDirty();
                }
                return;
            }

            Remove(controller, sp, DisplayName);
        }

        public void Revert(Controller controller)
        {
            if (WasPendingInsert)
            {
                // Re-attach the snapshot node + restore the buffer entry so the temp
                // row shows up in Pending Changes again and can be committed on the
                // next Save. Snapshot node is safe to re-Add because we never disposed
                // its AniModelInstance (Engine.Remove doesn't drop the ref).
                controller.ReattachPendingInsertSpawn(_snapshot);
                var buffer = controller.PendingBuffer;
                if (buffer != null)
                {
                    buffer.SpawnInserts[SpawnId] = _pendingInsertSnapshot;
                    controller.MarkBufferDirty();
                }
                return;
            }

            BringBack(controller, SpawnId);
        }

        // Removes an NPC of the database. Its unsaved change waits in the SpawnDelete entry.
        internal static void Remove(Controller controller, SpawnPoint sp, string displayName)
        {
            controller.HideSpawnFromScene(sp);

            var buffer = controller.PendingBuffer;
            if (buffer == null) return;
            var id = sp.Record.Spawn.Id;
            buffer.Spawns.TryGetValue(id, out var edit);
            buffer.Spawns.Remove(id);
            buffer.SpawnDeletes[id] = new SpawnDelete
            {
                SpawnId     = id,
                DisplayName = displayName,
                DeletedAt   = DateTime.UtcNow,
                UnsavedEdit = edit,
            };
            controller.MarkBufferDirty();
        }

        // The opposite: the NPC is back exactly as it was, with its unsaved change. Every way to
        // bring one back goes through here.
        internal static void BringBack(Controller controller, int spawnId)
        {
            controller.RestoreSpawnToScene(spawnId);

            var buffer = controller.PendingBuffer;
            if (buffer == null || !buffer.SpawnDeletes.TryGetValue(spawnId, out var delete)) return;
            buffer.SpawnDeletes.Remove(spawnId);
            if (delete.UnsavedEdit != null) buffer.Spawns[spawnId] = delete.UnsavedEdit;
            controller.MarkBufferDirty();
        }

        // Undo-history label uses the focused NPC (what the user actually saw when
        // they hit Delete/Ctrl+D) rather than the absolute highest-Chance entry, so
        // the pending list matches their mental picture. Falls through to the first
        // entry if focus somehow points off the end.
        static string PrimaryName(SpawnPoint sp) =>
            sp.FocusedNpc?.Name
            ?? sp.Record.Entries.FirstOrDefault()?.Npc?.Name
            ?? "?";
    }

    // Sidebar "Revert" affordance for a pending spawn delete. Symmetric with
    // SpawnDeleteAction — Apply un-hides the SpawnPoint, Revert re-hides. Undo history
    // stays coherent: after clicking Revert, Ctrl+Z re-deletes; a second Ctrl+Z restores.
    //
    // Only used for persisted-row deletes (id > 0). Pending-insert deletes are undone
    // by SpawnDeleteAction.Revert (Ctrl+Z) since the snapshot lives on the action.
    public sealed class SpawnRestoreAction : IEditAction
    {
        public int SpawnId { get; }
        public string DisplayName { get; }
        public DateTime Timestamp { get; }

        public string Description => $"Restored '{DisplayName}' (#{SpawnId})";
        public string TargetKey   => $"spawn:{SpawnId}";

        public SpawnRestoreAction(int spawnId, string displayName)
        {
            SpawnId     = spawnId;
            DisplayName = displayName ?? "?";
            Timestamp   = DateTime.UtcNow;
        }

        public void Apply(Controller controller) => SpawnDeleteAction.BringBack(controller, SpawnId);

        public void Revert(Controller controller)
        {
            var sp = controller.SpawnManager.SpawnPoints
                .FirstOrDefault(p => p.Record.Spawn.Id == SpawnId);
            if (sp != null) SpawnDeleteAction.Remove(controller, sp, DisplayName);
        }
    }

    // Creates a fresh spawn2 row + spawngroup + spawnentries from a cloned SpawnRecord.
    // Apply builds the in-scene SpawnPoint via SpawnManager.LoadSingle (same model
    // pipeline as initial zone load) and adds a SpawnInsert to the buffer; Revert
    // detaches + drops the buffer entry.
    //
    // The in-memory SpawnPoint uses a negative temp id (SpawnManager.NextTempSpawnId)
    // until commit lands a real spawn2.id via Controller.OnCommitSucceeded's remap.
    //
    // On session recovery ApplyPendingBuffer replays each SpawnInsert by rebuilding
    // the SpawnRecord from stored fields + walking npc_types for the primary NPC's
    // race/size/textures — the same lookups the initial load performs. Slice 2
    // deliberately relies on the fresh session having a DB connection (no offline
    // recovery of pending inserts).
    public sealed class SpawnInsertAction : IEditAction
    {
        public int TempSpawnId { get; }
        public string DisplayName { get; }
        public DateTime Timestamp { get; }

        // Snapshot: the fully-cloned SpawnRecord (spawn2 + entries) + the SpawnInsert
        // buffer entry to write on Apply. Both frozen at duplicate time so undo/redo
        // stays consistent even if the user later moves / rotates the temp spawn (those
        // edits mirror into buffer.SpawnInserts directly via the move/rotate actions;
        // the snapshot here is only used for Revert-and-Redo-of-the-original-Apply).
        readonly SpawnRecord _record;
        readonly SpawnInsert _initialInsert;

        public string Description => $"Duplicated '{DisplayName}' (temp #{TempSpawnId})";
        public string TargetKey   => $"spawn:{TempSpawnId}";

        public SpawnInsertAction(SpawnRecord record, SpawnInsert initialInsert)
        {
            TempSpawnId    = record.Spawn.Id;
            DisplayName    = record.Entries.OrderByDescending(e => e.Entry.Chance).FirstOrDefault()?.Npc?.Name ?? "?";
            Timestamp      = DateTime.UtcNow;
            _record        = record;
            _initialInsert = initialInsert;
        }

        public void Apply(Controller controller)
        {
            // Idempotent: skip if the temp SpawnPoint is already attached (Ctrl+Y after
            // Ctrl+Z, or ApplyPendingBuffer replay after session recovery).
            if (controller.SpawnManager.SpawnPoints.Any(p => p.Record.Spawn.Id == TempSpawnId))
                return;

            controller.SpawnPendingInsertFromSnapshot(_record);

            var buffer = controller.PendingBuffer;
            if (buffer != null)
            {
                buffer.SpawnInserts[TempSpawnId] = _initialInsert;
                controller.MarkBufferDirty();
            }
        }

        public void Revert(Controller controller)
        {
            var sp = controller.SpawnManager.SpawnPoints
                .FirstOrDefault(p => p.Record.Spawn.Id == TempSpawnId);
            if (sp != null) controller.DetachPendingInsertSpawn(sp);

            var buffer = controller.PendingBuffer;
            if (buffer != null)
            {
                buffer.SpawnInserts.Remove(TempSpawnId);
                // Drop any post-duplicate field edits too — the row is gone.
                buffer.Spawns.Remove(TempSpawnId);
                controller.MarkBufferDirty();
            }
        }
    }
}

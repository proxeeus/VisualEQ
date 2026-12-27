using System;
using System.Collections.Generic;
using System.Linq;
using VisualEQ.Database.Models;
using VisualEQ.SpawnSystem;

namespace VisualEQ.EditSystem
{
    // Any change of the area an NPC wanders in: a new one, another size, other waits, or none any more.
    public sealed class AreaChangeAction : IEditAction
    {
        // Of a spawn that isn't saved yet: it has no group to look the area up by.
        readonly int? NewSpawnId;
        readonly int GroupId;
        readonly WanderArea From, To;
        readonly string Name;

        public string Description { get; }
        public string TargetKey => NewSpawnId.HasValue ? $"spawn:{NewSpawnId}" : $"area:{GroupId}";
        public DateTime Timestamp { get; } = DateTime.UtcNow;

        // `what` is the start of a sentence: "Moved the area of".
        public AreaChangeAction(string what, SpawnPoint sp, WanderArea from, WanderArea to)
            : this(what, sp.FocusedNpc?.Name ?? sp.Record.Entries.FirstOrDefault()?.Npc?.Name ?? "?", sp.Record.Spawn.SpawnGroupId, from, to)
        {
            if (sp.Record.Spawn.Id < 0) NewSpawnId = sp.Record.Spawn.Id;
        }

        public AreaChangeAction(string what, string name, int groupId, WanderArea from, WanderArea to)
        {
            GroupId = groupId;
            From = from.Clone();
            To = to.Clone();
            Name = name;
            Description = $"{what} '{name}'";
        }

        public void Apply(Controller controller) => Change(controller, From, To);
        public void Revert(Controller controller) => Change(controller, To, From);

        void Change(Controller controller, WanderArea from, WanderArea to)
        {
            var buffer = controller.PendingBuffer;
            if (buffer == null) return;
            if (NewSpawnId.HasValue)
            {
                if (buffer.SpawnInserts.TryGetValue(NewSpawnId.Value, out var insert)) insert.Area = to.Clone();
            }
            else
            {
                // Without an entry it is as the database has it.
                var original = buffer.Areas.TryGetValue(GroupId, out var edit) ? edit.Original : from.Clone();
                if (WanderArea.Differences(original, to).Any())
                    buffer.Areas[GroupId] = new AreaEdit { Original = original, Current = to.Clone(), DisplayName = Name };
                else buffer.Areas.Remove(GroupId);
                controller.SetArea(GroupId, to.Clone());
            }
            controller.MarkBufferDirty();
        }
    }

    // Changes that belong together, undone with one key.
    public sealed class CombinedAction : IEditAction
    {
        readonly IReadOnlyList<IEditAction> Parts;

        public string Description { get; }
        public string TargetKey => Parts[0].TargetKey;
        public DateTime Timestamp { get; } = DateTime.UtcNow;

        public CombinedAction(string description, params IEditAction[] parts)
        {
            Description = description;
            Parts = parts;
        }

        public void Apply(Controller controller)
        {
            foreach (var part in Parts) part.Apply(controller);
        }

        public void Revert(Controller controller)
        {
            foreach (var part in Parts.Reverse()) part.Revert(controller);
        }
    }
}

using System;
using System.Linq;
using VisualEQ.Database.Models;

namespace VisualEQ.EditSystem
{
    // Any change of one door: from one state of its row to another. No state means that the door isn't
    // there, so this also adds and deletes.
    public sealed class DoorChangeAction : IEditAction
    {
        readonly int Id;
        readonly Door From, To;

        public string Description { get; }
        public string TargetKey => $"door:{Id}";
        public DateTime Timestamp { get; } = DateTime.UtcNow;

        // `what` is the start of a sentence: "Moved".
        public DoorChangeAction(string what, Door from, Door to)
        {
            From = from;
            To = to;
            var row = from ?? to;
            Id = row.Id;
            Description = $"{what} door {row.DoorId}";
        }

        public void Apply(Controller controller) => Change(controller, Id, From, To);
        public void Revert(Controller controller) => Change(controller, Id, To, From);

        // Puts the door into the state `to` in the scene and in the list of unsaved changes.
        internal static void Change(Controller controller, int id, Door from, Door to)
        {
            var buffer = controller.PendingBuffer;
            if (buffer == null) return;
            // Without an entry the door is as the database has it; new ones have ids below 0.
            var original = buffer.Doors.TryGetValue(id, out var edit) ? edit.Original : id < 0 ? null : from;
            if (original == null && to == null || original != null && to != null && !Door.Differences(original, to).Any())
            {
                buffer.Doors.Remove(id);
                to = original;
            }
            else buffer.Doors[id] = new DoorEdit { Original = original, Current = to };
            controller.SetDoor(id, to, original);
            controller.MarkBufferDirty();
        }
    }
}

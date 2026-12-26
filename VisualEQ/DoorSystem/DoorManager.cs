using System;
using System.Collections.Generic;
using System.Linq;
using VisualEQ.Database.Models;

namespace VisualEQ.DoorSystem
{
    // The doors of the zone and the picked one.
    public class DoorManager
    {
        public List<ZoneDoor> Doors { get; } = new List<ZoneDoor>();
        public ZoneDoor Selected { get; private set; }

        // Also when it is another state of the same door.
        public event Action<ZoneDoor> DoorSelected;

        int _nextTempId = -1;
        public int NextTempId() => _nextTempId--;
        public void ReserveTempId(int id) => _nextTempId = Math.Min(_nextTempId, id - 1);

        public ZoneDoor Find(int id) => Doors.FirstOrDefault(d => d.Row.Id == id);

        // The door another one opens. Both have to belong to the same version of the zone.
        public ZoneDoor ByNumber(int doorId, int version) => Doors.FirstOrDefault(d => d.Row.DoorId == doorId && d.Row.Version == version);

        // What this door opens, and what opens it.
        public ZoneDoor Opens(ZoneDoor door) => door.Row.TriggerDoor == 0 ? null : ByNumber(door.Row.TriggerDoor, door.Row.Version);
        public IEnumerable<ZoneDoor> OpenersOf(ZoneDoor door) =>
            Doors.Where(d => d != door && d.Row.TriggerDoor != 0 && d.Row.TriggerDoor == door.Row.DoorId && d.Row.Version == door.Row.Version);

        // The client only gets the last byte of the number, so two doors 256 apart would be one.
        public const int MaxNumber = 255;

        // The lowest number that no door has, or null when all are taken.
        public int? FreeNumber(int version, IEnumerable<int> alsoTaken)
        {
            var taken = new HashSet<int>(Doors.Where(d => d.Row.Version == version).Select(d => d.Row.DoorId).Concat(alsoTaken));
            for (var number = 1; number <= MaxNumber; number++)
                if (!taken.Contains(number)) return number;
            return null;
        }

        public void Select(ZoneDoor door)
        {
            if (ReferenceEquals(Selected, door)) return;
            Selected?.ShowOpen(false);
            Selected = door;
            DoorSelected?.Invoke(door);
        }

        public void ClearSelection() => Select(null);

        public void Clear()
        {
            ClearSelection();
            Doors.Clear();
            _nextTempId = -1;
        }
    }
}

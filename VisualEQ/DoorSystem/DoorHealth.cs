using System;
using VisualEQ.ConverterCore;

namespace VisualEQ.DoorSystem
{
    // What keeps a door from working in the game.
    static class DoorHealth
    {
        // What the packet has room for, with the zero at the end (BuildTrilogyDoorWire).
        const int LongestName = 15, ShortestName = 4;

        // Null when it is fine. The short text is for the list, the long one for the panel.
        public static (string Short, string Long)? ProblemOf(ZoneDoor door, DoorManager doors, ClientAssets assets)
        {
            var row = door.Row;
            var name = row.Name ?? "";
            if (row.DoorId < 0 || row.DoorId > DoorManager.MaxNumber)
                return ("number too high", $"The game only knows door numbers up to {DoorManager.MaxNumber}, so it takes this for door {row.DoorId & 255}. Change the number under Details.");
            if (name.Length < ShortestName)
                return ("never shown", $"The server doesn't send doors whose model name is shorter than {ShortestName} letters, so nobody sees it. Pick another model.");
            if (name.Length > LongestName && !door.Kind.IsEffect)
                return ("model name too long", $"Only the first {LongestName} letters of the model name reach the game. Pick another model.");
            // Of an unseen door nobody sees the model.
            if (door.ModelMissing && !DoorKind.IsUnseen(row))
                return ("model isn't in the client", "Your EverQuest folder has no such model for this zone. Players see a small bag there.");
            if (row.TriggerDoor != 0 && doors.Opens(door) == null)
                return ($"opens door {row.TriggerDoor}, which isn't there", $"It is meant to open door {row.TriggerDoor}, but this zone has no such door.");
            if (door.LeadsSomewhere && !assets.HasZone(row.DestZone))
                return ($"leads to {row.DestZone}, which isn't in the client", $"It leads to \"{row.DestZone}\". Your EverQuest folder has no such zone.");
            if (door.LeadsSomewhere && row.DestX == 0 && row.DestY == 0 && row.DestZ == 0)
                return ("lands at 0, 0, 0", $"Players land at 0, 0, 0 in {row.DestZone}. Set where they should land.");
            return null;
        }
    }
}

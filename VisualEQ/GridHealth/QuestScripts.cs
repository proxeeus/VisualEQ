using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace VisualEQ.GridHealth
{
    // What one quest script does with path grids. Line numbers are 1-based; 0 means "not in this script".
    public sealed class QuestScript
    {
        public string Name;                 // e.g. "qeynos2/Guard_Ginton.lua"
        public int WaypointLine;            // a waypoint event handler
        public int PositionLine;            // compares the NPC's coordinates
        public int CountLine;               // uses the number of waypoints, or jumps to one
        public int ControlLine;             // pauses, resumes or redirects the NPC
        public List<int> Waypoints = new List<int>();   // the e.wp / $wp values it compares with
        public List<(int Grid, int Line)> Starts = new List<(int, int)>();
        public List<(string Npc, int Grid, int Line)> Spawns = new List<(string, int, int)>();
        public HashSet<int> Grids = new HashSet<int>();     // every grid it starts, spawns an NPC on or compares with
        public HashSet<int> EncounterNpcs = new HashSet<int>();  // waypoint events registered per NPC id

        // Changing the waypoints of an NPC that runs this script could break the script.
        public bool DependsOnWaypoints => WaypointLine > 0 || PositionLine > 0 || CountLine > 0;
    }

    // Reads the quest scripts of one zone and answers which of them an NPC runs. Follows the lookup
    // order of the server (QuestParserCollection::GetQIByNPCQuest).
    //
    // It matches text, it doesn't run the scripts. When in doubt it reports a dependency, because a
    // grid that is locked for nothing costs less than a broken quest.
    public sealed class QuestScripts
    {
        const RegexOptions Opt = RegexOptions.Compiled | RegexOptions.CultureInvariant;

        static readonly Regex WaypointEvent = new Regex(@"EVENT_WAYPOINT|event_waypoint|Event\.waypoint", Opt);
        static readonly Regex WaypointNumber = new Regex(@"(?:\be\.wp|\$wp)\s*==\s*(\d+)", Opt);
        // The > of $npc->GetX() is not a comparison.
        static readonly Regex Position = new Regex(
            @"Get[XY]\(\)\s*(?:==|~=|!=|<|>)|(?:==|~=|!=|<|(?<!-)>)=?\s*[\w.:$]+(?:->|:)Get[XY]\(\)" +
            @"|\b[xy]_?loc\s*(?:==|~=|!=|<|>)|\$[xy]\s*(?:==|!=|<|>)", Opt);
        static readonly Regex Count = new Regex(@"\b(?:GetMaxWp|GetWaypointMax|UpdateWaypoint)\s*\(", Opt);
        static readonly Regex Control = new Regex(
            @"(?:quest::|\beq\.)(?:pause|stop|resume|moveto)\s*\(" +
            @"|\b(?:PauseWandering|StopWandering|ResumeWandering|MoveTo)\s*\(", Opt);
        static readonly Regex Start = new Regex(
            @"(?:quest::start|\beq\.start|\bAssignWaypoints|\bSetGrid)\s*\(\s*(\d+)\s*\)", Opt);
        static readonly Regex Spawn = new Regex(
            @"\b(?:spawn2|unique_spawn)\s*\(\s*([^,()]+?)\s*,\s*(\d+)\s*,", Opt);
        static readonly Regex OnGrid = new Regex(@"\bGetGrid\(\)\s*(?:==|~=|!=)\s*(\d+)", Opt);
        static readonly Regex Registered = new Regex(@"Event\.waypoint_\w+\s*,\s*(\d+)", Opt);

        readonly Dictionary<string, List<QuestScript>> _byPath =
            new Dictionary<string, List<QuestScript>>(StringComparer.OrdinalIgnoreCase);
        readonly List<QuestScript> _zone = new List<QuestScript>();
        readonly List<string> _versions = new List<string>();

        // False when the folder isn't a quests folder: then nothing is known about any grid.
        public bool Found { get; private set; }
        public string Folder { get; private set; }

        // Every script of the zone, including its encounters.
        public IReadOnlyList<QuestScript> Zone => _zone;

        public static QuestScripts Load(string folder, string zone)
        {
            var scripts = new QuestScripts { Folder = folder };
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrEmpty(zone) || !Directory.Exists(folder))
                return scripts;

            // A zone can have no scripts of its own, so any folder with scripts one level down will do.
            var zoneFolder = Path.Combine(folder, zone);
            scripts.Found = Directory.Exists(Path.Combine(folder, "global")) || HasScripts(zoneFolder);
            if (!scripts.Found) return scripts;

            scripts.Read(zoneFolder, "zone", zone, true);
            scripts.Read(Path.Combine(zoneFolder, "encounters"), "encounters", $"{zone}/encounters", true);
            if (Directory.Exists(zoneFolder))
                foreach (var dir in Directory.GetDirectories(zoneFolder))
                {
                    var name = Path.GetFileName(dir);
                    if (!Regex.IsMatch(name, @"^v\d+$")) continue;
                    scripts._versions.Add(name);
                    scripts.Read(dir, name, $"{zone}/{name}", true);
                }
            scripts.Read(Path.Combine(folder, "global"), "global", "global", false);
            return scripts;
        }

        // The scripts that run for this NPC: its own (the first match wins, as on the server), those
        // for instanced versions of the zone, and encounters that listen to its waypoints.
        public List<QuestScript> ForNpc(int id, string npcName)
        {
            var name = (npcName ?? "").Replace('`', '-');
            var found = new List<QuestScript>();

            foreach (var path in new[]
                     { $"zone/{id}", $"zone/{name}", $"global/{id}", $"global/{name}", "zone/default", "global/default" })
                if (_byPath.TryGetValue(path, out var scripts)) { found.AddRange(scripts); break; }

            foreach (var v in _versions)
                foreach (var path in new[] { $"{v}/{id}", $"{v}/{name}", $"{v}/default" })
                    if (_byPath.TryGetValue(path, out var scripts)) { found.AddRange(scripts); break; }

            found.AddRange(_zone.Where(s => s.EncounterNpcs.Contains(id) && !found.Contains(s)));
            return found;
        }

        static bool HasScripts(string dir) =>
            Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any(IsScript);

        static bool IsScript(string file) =>
            file.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".pl", StringComparison.OrdinalIgnoreCase);

        void Read(string dir, string key, string label, bool ofZone)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir).Where(IsScript).OrderBy(f => f, StringComparer.Ordinal))
            {
                var script = Parse(File.ReadAllText(file), file.EndsWith(".lua", StringComparison.OrdinalIgnoreCase));
                script.Name = $"{label}/{Path.GetFileName(file)}";
                var path = $"{key}/{Path.GetFileNameWithoutExtension(file)}";
                if (!_byPath.TryGetValue(path, out var list)) _byPath[path] = list = new List<QuestScript>();
                list.Add(script);
                if (ofZone) _zone.Add(script);
            }
        }

        internal static QuestScript Parse(string source, bool lua)
        {
            // Comments become empty lines, so the line numbers stay right. Some scripts end their
            // lines with a lone CR.
            var lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var i = 0; i < lines.Length; i++)
                lines[i] = lua
                    ? Regex.Replace(lines[i], @"(^|\s)--(?!\[\[|\]\]).*", "")
                    : Regex.Replace(lines[i], @"^\s*#.*", "");
            var text = string.Join("\n", lines);

            var lineAt = new int[text.Length + 1];
            for (int i = 0, line = 1; i < text.Length; i++) { lineAt[i] = line; if (text[i] == '\n') line++; }
            int First(Regex r) { var m = r.Match(text); return m.Success ? lineAt[m.Index] : 0; }

            var script = new QuestScript
            {
                WaypointLine = First(WaypointEvent),
                PositionLine = First(Position),
                CountLine    = First(Count),
                ControlLine  = First(Control),
                Waypoints    = WaypointNumber.Matches(text).Select(m => int.Parse(m.Groups[1].Value))
                                             .Distinct().OrderBy(n => n).ToList(),
            };
            foreach (Match m in Start.Matches(text))
                if (int.Parse(m.Groups[1].Value) is var grid && grid > 0)
                    script.Starts.Add((grid, lineAt[m.Index]));
            foreach (Match m in Spawn.Matches(text))
                if (int.Parse(m.Groups[2].Value) is var grid && grid > 0)
                    script.Spawns.Add((m.Groups[1].Value, grid, lineAt[m.Index]));
            script.Grids.UnionWith(script.Starts.Select(s => s.Grid).Concat(script.Spawns.Select(s => s.Grid))
                .Concat(OnGrid.Matches(text).Select(m => int.Parse(m.Groups[1].Value))));
            foreach (Match m in Registered.Matches(text))
                script.EncounterNpcs.Add(int.Parse(m.Groups[1].Value));
            return script;
        }
    }
}

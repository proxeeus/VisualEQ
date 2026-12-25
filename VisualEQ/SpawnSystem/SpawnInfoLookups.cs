using System.Collections.Generic;

namespace VisualEQ.SpawnSystem
{
    // Human-readable names for the numeric IDs the DB stores for race, class, body type,
    // and gender. Separate from RaceModelMapper (which is about model resolution) — this
    // is display-only. Unknown IDs fall back to a generic label so unusual values still
    // show something.
    public static class SpawnInfoLookups
    {
        public static string RaceName(int race) =>
            Races.TryGetValue(race, out var n) ? n : $"Race {race}";

        public static string ClassName(int cls) =>
            Classes.TryGetValue(cls, out var n) ? n : $"Class {cls}";

        public static string BodyTypeName(int bt) =>
            BodyTypes.TryGetValue(bt, out var n) ? n : $"Body {bt}";

        public static string GenderName(int gender)
        {
            switch (gender)
            {
                case 0:  return "Male";
                case 1:  return "Female";
                case 2:  return "Neuter";
                default: return $"Gender {gender}";
            }
        }

        // Melee-type / ranged-type — server-side Skill enum values used by npc_types
        // prim_melee_type, sec_melee_type, ranged_type. The full skill table has ~80
        // entries; only the ones an NPC can plausibly slot into a weapon type are named,
        // rest fall back to "Skill N". Default for HTH NPCs is 28.
        public static string MeleeTypeName(int skill) =>
            MeleeTypes.TryGetValue(skill, out var n) ? n : $"Skill {skill}";

        // Stuck-behavior — what an NPC does when pathfinding fails (from Mob::Stuck_Behavior).
        public static string StuckBehaviorName(int b)
        {
            switch (b)
            {
                case 0:  return "Run to target";
                case 1:  return "Warp to target";
                case 2:  return "Take no action";
                case 3:  return "Evade combat";
                default: return $"Behavior {b}";
            }
        }

        // Flymode — vertical movement rules. -1 = "use default for race", so it's a
        // valid stored value and gets its own label rather than the fallback.
        public static string FlymodeName(int fm)
        {
            switch (fm)
            {
                case -1: return "Default (race)";
                case 0:  return "Grounded";
                case 1:  return "Flying";
                case 2:  return "Levitating";
                case 3:  return "Water";
                case 4:  return "Floating (no gravity)";
                case 5:  return "Levitating over water";
                default: return $"Flymode {fm}";
            }
        }

        // Read-only exposures of the enum tables — used by the NPC editor's combo widgets
        // to build (value → label) picker options. Keeping the underlying dicts private
        // preserves the "look up one id" call-site pattern (RaceName/ClassName/BodyTypeName)
        // for readers that don't need the whole set.
        public static System.Collections.Generic.IReadOnlyDictionary<int, string> AllRaces     => Races;
        public static System.Collections.Generic.IReadOnlyDictionary<int, string> AllClasses   => Classes;
        public static System.Collections.Generic.IReadOnlyDictionary<int, string> AllBodyTypes => BodyTypes;

        // Race labels. 1-213 are the names the Trilogy client itself uses (eqgame.exe 0x4c9105),
        // with its typos corrected and the usual name added where players know another one.
        // Later races use the names from our server's common/races.h and races.cpp.
        // Always name the race, never one NPC that happens to use it.
        static readonly Dictionary<int, string> Races = new Dictionary<int, string>
        {
            {   1, "Human" },              {   2, "Barbarian" },
            {   3, "Erudite" },            {   4, "Wood Elf" },
            {   5, "High Elf" },           {   6, "Dark Elf" },
            {   7, "Half Elf" },           {   8, "Dwarf" },
            {   9, "Troll" },              {  10, "Ogre" },
            {  11, "Halfling" },           {  12, "Gnome" },
            {  13, "Aviak" },              {  14, "Werewolf" },
            {  15, "Brownie" },            {  16, "Centaur" },
            {  17, "Golem" },              {  18, "Giant / Cyclops" },
            {  19, "Trakanon" },           {  20, "Venril Sathir" },
            {  21, "Evil Eye" },           {  22, "Beetle" },
            {  23, "Kerra" },              {  24, "Fish" },
            {  25, "Fairy" },              {  26, "Froglok" },
            {  27, "Froglok Ghoul" },      {  28, "Fungus Man / Sporali" },
            {  29, "Gargoyle" },           {  30, "Gasbag" },
            {  31, "Gelatinous Cube" },    {  32, "Ghost" },
            {  33, "Ghoul" },              {  34, "Giant Bat" },
            {  35, "Giant Eel" },          {  36, "Giant Rat" },
            {  37, "Giant Snake" },        {  38, "Giant Spider" },
            {  39, "Gnoll" },              {  40, "Goblin" },
            {  41, "Gorilla" },            {  42, "Wolf" },
            {  43, "Bear" },               {  44, "Freeport Guard" },
            {  45, "Demi Lich" },          {  46, "Imp" },
            {  47, "Griffin" },            {  48, "Kobold" },
            {  49, "Lava Dragon" },        {  50, "Lion" },
            {  51, "Lizard Man" },         {  52, "Mimic" },
            {  53, "Minotaur" },           {  54, "Orc" },
            {  55, "Human Beggar" },       {  56, "Pixie" },
            {  57, "Drachnid" },           {  58, "Solusek Ro" },
            {  59, "Bloodgill" },          {  60, "Skeleton" },
            {  61, "Shark" },              {  62, "Tunare" },
            {  63, "Tiger" },              {  64, "Treant" },
            {  65, "Vampire" },            {  66, "Rallos Zek" },
            {  67, "Highpass Citizen" },   {  68, "Tentacle Terror" },
            {  69, "Will-o'-Wisp" },       {  70, "Zombie" },
            {  71, "Qeynos Citizen" },     {  72, "Ship" },
            {  73, "Launch" },             {  74, "Piranha" },
            {  75, "Elemental" },          {  76, "Puma" },
            {  77, "Neriak Citizen" },     {  78, "Erudin Citizen" },
            {  79, "Bixie" },              {  80, "Reanimated Hand" },
            {  81, "Rivervale Citizen" },  {  82, "Scarecrow" },
            {  83, "Skunk" },              {  84, "Snake Elemental" },
            {  85, "Spectre" },            {  86, "Sphinx" },
            {  87, "Armadillo" },          {  88, "Clockwork Gnome" },
            {  89, "Drake" },              {  90, "Halas Citizen" },
            {  91, "Alligator" },          {  92, "Grobb Citizen" },
            {  93, "Oggok Citizen" },      {  94, "Kaladim Citizen" },
            {  95, "Cazic Thule" },        {  96, "Cockatrice" },
            {  97, "Daisy Man" },          {  98, "Elf Vampire" },
            {  99, "Denizen / Amygdalan" },
            { 100, "Dervish" },            { 101, "Efreeti" },
            { 102, "Froglok Tadpole" },    { 103, "Kedge" },
            { 104, "Leech" },              { 105, "Swordfish" },
            { 106, "Felguard" },           { 107, "Mammoth" },
            { 108, "Eye of Zomm" },        { 109, "Wasp" },
            { 110, "Mermaid" },            { 111, "Harpy" },
            { 112, "Fayguard" },           { 113, "Drixie" },
            { 114, "Ghost Ship" },         { 115, "Clam" },
            { 116, "Sea Horse" },          { 117, "Ghost Dwarf" },
            { 118, "Erudite Ghost" },      { 119, "Sabertooth Cat" },
            { 120, "Wolf Elemental" },     { 121, "Gorgon" },
            { 122, "Dragon Skeleton / Dracoliche" },
            { 123, "Innoruuk" },           { 124, "Unicorn" },
            { 125, "Pegasus" },            { 126, "Djinn" },
            { 127, "Invisible Man" },      { 128, "Iksar" },
            { 129, "Scorpion" },           { 130, "Vah Shir" },
            { 131, "Sarnak" },             { 132, "Draglock" },
            { 133, "Lycanthrope / Drolvarg" },
            { 134, "Mosquito" },           { 135, "Rhino" },
            { 136, "Xalgoz" },             { 137, "Kunark Goblin" },
            { 138, "Yeti" },               { 139, "Iksar Citizen" },
            { 140, "Forest Giant" },       { 141, "Boat" },
            { 144, "Burynai" },            { 145, "Goo" },
            { 146, "Spectral Sarnak" },    { 147, "Spectral Iksar" },
            { 148, "Kunark Fish" },        { 149, "Iksar Scorpion" },
            { 150, "Erollisi Marr" },      { 151, "Tribunal" },
            { 152, "Bertoxxulous" },       { 153, "Bristlebane" },
            { 154, "Fay Drake" },          { 155, "Sarnak Skeleton" },
            { 156, "Ratman" },             { 157, "Wyvern" },
            { 158, "Wurm" },               { 159, "Devourer" },
            { 160, "Iksar Golem" },        { 161, "Iksar Skeleton" },
            { 162, "Man Eating Plant" },   { 163, "Raptor" },
            { 164, "Sarnak Golem" },       { 165, "Water Dragon" },
            { 166, "Iksar Hand" },         { 167, "Succulent" },
            { 168, "Flying Monkey / Holgresh" },
            { 169, "Brontotherium" },      { 170, "Snow Dervish" },
            { 171, "Dire Wolf" },          { 172, "Manticore" },
            { 173, "Totem" },              { 174, "Cold Spectre" },
            { 175, "Enchanted Armor" },    { 176, "Snow Bunny" },
            { 177, "Walrus" },             { 178, "Rock-gem Man / Geonid" },
            { 181, "Yak Man / Tizmak" },   { 182, "Faun" },
            { 183, "Coldain" },            { 184, "Velious Dragon" },
            { 185, "Hag" },                { 186, "Hippogriff" },
            { 187, "Siren" },              { 188, "Frost Giant" },
            { 189, "Storm Giant" },        { 190, "Otterman / Othmir" },
            { 191, "Walrus Man / Ulthork" },
            { 192, "Clockwork Dragon" },   { 193, "Abhorrent" },
            { 194, "Sea Turtle" },         { 195, "Black and White Dragon" },
            { 196, "Ghost Dragon" },       { 197, "Ronnie Test" },
            { 198, "Prismatic Dragon / Kerafyrm" },
            { 199, "Shik'Nar" },           { 200, "Rockhopper" },
            { 201, "Underbulk" },          { 202, "Grimling" },
            { 203, "Vacuum Worm / Xakra" },
            { 204, "Evan Test" },          { 205, "Khati Sha / Shadel" },
            { 206, "Owlbear" },            { 207, "Rhino Beetle" },
            { 208, "Vampyre" },            { 209, "Earth Elemental" },
            { 210, "Air Elemental" },      { 211, "Water Elemental" },
            { 212, "Fire Elemental" },     { 213, "Wetfang Minnow" },
            { 214, "Thought Horror" },     { 215, "Tegi" },
            { 216, "Horse" },              { 217, "Shissar" },
            { 218, "Fungal Fiend" },       { 219, "Vampire Volatalis" },
            { 220, "Stonegrabber" },       { 221, "Scarlet Cheetah" },
            { 222, "Zelniak" },            { 223, "Lightcrawler" },
            { 224, "Shade" },              { 225, "Sunflower" },
            { 226, "Sun Revenant / Khati Sha" },
            { 227, "Shrieker" },           { 228, "Galorian" },
            { 229, "Netherbian" },         { 230, "Akheva" },
            { 231, "Grieg Veneficus" },    { 232, "Sonic Wolf" },
            { 233, "Ground Shaker" },      { 234, "Vah Shir Skeleton" },
            { 235, "Wretch" },             { 236, "Lord Inquisitor Seru" },
            { 237, "Recuso" },             { 238, "Vah Shir King" },
            { 239, "Vah Shir Guard" },     { 240, "Teleport Man" },
            { 241, "Werewolf (later)" },   { 242, "Nymph" },
            { 243, "Dryad" },              { 244, "Treant (later)" },
            { 245, "Fly" },                { 246, "Tarew Marr" },
            { 248, "Clockwork Golem" },    { 249, "Clockwork Brain" },
            { 250, "Banshee" },            { 253, "Diseased Fiend" },
            { 259, "Crocodile" },          { 260, "Bat (later)" },
            { 261, "Hraquis" },            { 263, "Tin Soldier" },
            { 264, "Nightmare Wraith" },   { 265, "Malarian" },
            { 266, "Knight of Pestilence" },
            { 267, "Lepertoloth" },        { 268, "Bubonian" },
            { 269, "Bubonian Underling" }, { 270, "Pusling" },
            { 271, "Water Mephit" },       { 272, "Stormrider" },
            { 273, "Junk Beast" },         { 274, "Broken Clockwork" },
            { 275, "Giant Clockwork" },    { 276, "Clockwork Beetle" },
            { 277, "Nightmare Goblin" },   { 278, "Karana" },
            { 279, "Blood Raven" },        { 280, "Nightmare Gargoyle" },
            { 286, "Soul Devourer" },      { 287, "Nightmare" },
            { 294, "Nightmare Mephit" },   { 297, "Undead Knight" },
            { 302, "Crab" },               { 305, "Bear (later)" },
            { 306, "Earth Golem" },        { 307, "Iron Golem" },
            { 308, "Storm Golem" },        { 309, "Air Golem" },
            { 310, "Wood Golem" },         { 311, "Fire Golem" },
            { 312, "Water Golem" },        { 315, "Kraken" },
            { 316, "Poison Frog" },        { 321, "War Boar" },
            { 324, "Undead Footman" },     { 326, "Arachnid" },
            { 329, "Bastion of Thunder Portal" },
            { 330, "Froglok (later)" },    { 331, "Troll Crew Member" },
            { 332, "Pirate Deckhand" },    { 335, "One-Armed Pirate" },
            { 336, "Spiritmaster Nadox" }, { 337, "Broken Skull Taskmaster" },
            { 338, "Gnome Pirate" },       { 339, "Dark Elf Pirate" },
            { 340, "Ogre Pirate" },        { 341, "Human Pirate" },
            { 342, "Erudite Pirate" },     { 344, "Troll Zombie" },
            { 345, "Luggald (1)" },        { 346, "Luggald (2)" },
            { 347, "Luggald (3)" },        { 348, "Drogmor" },
            { 351, "Knight of Hate" },     { 352, "Arcanist of Hate" },
            { 353, "Veksar (1)" },         { 354, "Veksar (2)" },
            { 355, "Veksar (3)" },         { 357, "Undead Chokidai" },
            { 371, "Froglok Ghost" },      { 376, "Box" },
            { 377, "Barrel" },             { 378, "Chest" },
            { 383, "Bones" },              { 392, "Ukun" },
            { 394, "Ikaav" },              { 395, "Aneuk" },
            { 396, "Kyv" },                { 397, "Noc" },
            { 400, "Huvul" },              { 404, "Discord Ship" },
            { 405, "Stone Worker" },       { 406, "Mata Muram" },
            { 407, "Lightning Warrior" },  { 409, "Bazu" },
            { 410, "Feran" },              { 411, "Pyrilen" },
            { 412, "Chimera" },            { 413, "Dragorn" },
            { 414, "Murkglider" },         { 415, "Rat (later)" },
            { 416, "Bat (later, 2)" },     { 417, "Gelidran" },
            { 418, "Discordling" },        { 419, "Girplan" },
            { 420, "Minotaur (later)" },   { 422, "Runed Orb" },
            { 426, "Portal" },             { 428, "Rock Pile" },
            { 429, "Murkglider Egg Sack" },
            { 432, "Drake (later)" },      { 433, "Goblin (later)" },
            { 440, "Spider (later)" },     { 441, "Spider Queen" },
            { 449, "Spider Egg Sack" },    { 455, "Kobold (later)" },
            { 510, "Runic Symbol" },       { 513, "Spike Trap" },
            { 514, "Totem Trap" },
        };

        static readonly Dictionary<int, string> Classes = new Dictionary<int, string>
        {
            {  0, "None" },
            {  1, "Warrior" }, {  2, "Cleric" }, {  3, "Paladin" }, {  4, "Ranger" },
            {  5, "Shadow Knight" }, {  6, "Druid" }, {  7, "Monk" }, {  8, "Bard" },
            {  9, "Rogue" }, { 10, "Shaman" }, { 11, "Necromancer" }, { 12, "Wizard" },
            { 13, "Magician" }, { 14, "Enchanter" }, { 15, "Beastlord" }, { 16, "Berserker" },
            { 20, "Warrior GM" }, { 32, "Bard GM" },
            { 40, "Merchant" }, { 41, "Adventure Recruiter" }, { 42, "Adventure Merchant" },
            { 60, "LDoN Recruiter" }, { 61, "LDoN Merchant" }, { 62, "Guild Bank" },
            { 63, "Rewards Merchant" }, { 65, "Discord Merchant" },
        };

        // Server-side EQEmu Skill enum values pertinent to weapon-type slots on npc_types.
        // Only the weapon skills are named — the rest of the ~80-entry Skill table (Bind
        // Wound, Meditate, etc.) doesn't apply to prim_melee_type/sec_melee_type/ranged_type,
        // but we don't filter them out at the SQL layer so a legacy value still shows
        // "Skill N" via the fallback rather than crashing the picker.
        static readonly Dictionary<int, string> MeleeTypes = new Dictionary<int, string>
        {
            {  0, "1H Blunt" },       {  1, "1H Slashing" },
            {  2, "2H Blunt" },       {  3, "2H Slashing" },
            {  7, "Archery" },        {  8, "Backstab" },
            { 10, "Bash" },           { 21, "Dragon Punch" },
            { 23, "Eagle Strike" },   { 26, "Flying Kick" },
            { 28, "Hand to Hand" },   { 30, "Kick" },
            { 36, "1H Piercing" },    { 38, "Round Kick" },
            { 45, "2H Piercing" },    { 51, "Throwing" },
        };

        static readonly Dictionary<int, string> BodyTypes = new Dictionary<int, string>
        {
            {  0, "Undefined" }, {  1, "Humanoid" }, {  2, "Lycanthrope" }, {  3, "Undead" },
            {  4, "Giant" }, {  5, "Construct" }, {  6, "Extraplanar" }, {  7, "Magical" },
            {  8, "Summoned Undead" }, {  9, "Raid Giant" }, { 10, "Untargetable" },
            { 11, "Vampyre" }, { 12, "Atenha Ra" }, { 13, "Greater Akheva" },
            { 14, "Khati Sha" }, { 15, "Seru" }, { 16, "Draz Nurakk" }, { 17, "Zek" },
            { 18, "Luggald" }, { 19, "Animal" }, { 20, "Insect" }, { 21, "Reptile" },
            { 22, "Elemental / Planar" }, { 23, "Plant" }, { 24, "Dragon" },
            { 25, "Summoned2" }, { 27, "Special" }, { 33, "Muramite" },
        };
    }
}

using System;

namespace VisualEQ.SpawnSystem
{
    // How the Trilogy client dresses and sizes an NPC, from its npc_types row. Addresses are in
    // the client's eqgame.exe.
    public readonly struct NpcLook
    {
        const int Iksar = 128;
        const int Monk = 7;

        // The player races: armor part by part, robes and Velious armor (0x40798e). All others get
        // one texture for the whole body (0x4060a7). Our server decides which (IsPlayerRace).
        public readonly bool WearsArmor;

        public readonly int Armor;

        // The number in the robe's material names (CLK0501), or 0.
        public readonly int Robe;

        public readonly int Helm;
        public readonly int Face;

        public NpcLook(int race, int npcClass, int texture, int helmTexture, int face)
        {
            WearsArmor = race >= 1 && race <= 12 || race == Iksar || race == 130;
            Armor = Renumber(race, texture);
            Robe = 0;
            if (WearsArmor)
            {
                if (Armor >= 10 && Armor <= 16)
                {
                    Robe = Armor - 6; // 0x406c37
                    Armor = 0;
                }
                else if (Armor == 23 && npcClass != Monk) Armor = 1;
                else if (Armor > 23) Armor = 0;
            }
            Helm = Renumber(race, helmTexture);
            // The client knows faces 0-9. In a player race the tens are something newer clients
            // draw, and our server leaves them out.
            Face = face <= 9 ? Math.Max(0, face) : WearsArmor && face <= 87 ? face % 10 : 0;
        }

        // Number 7 is drawn as another one.
        static int Renumber(int race, int texture) => texture != 7 ? texture : race == Iksar ? 3 : 2;

        public override string ToString() => $"{(WearsArmor ? "worn" : "skin")}{Armor}#{Robe}#{Helm}#{Face}";

        // SetHeight, 0x4bc9ba: a fifth of the size, whatever the race. The rest have one fixed size.
        public static float Scale(int race, float size)
        {
            switch (race)
            {
                case 72: // Ship
                    return 2f;
                case 49:  // Lava dragon
                case 73:  // Launch
                case 114: // Ghost ship
                case 141: // Boat
                case 142:
                case 143:
                case 158: // Wurm
                case 196: // Ghost dragon
                    return 1f;
                case 108: // Eye of Zomm
                    return 0.05f;
                default:
                    return (size > 0f ? size : DefaultSize(race)) * 0.2f;
            }
        }

        // What our server sends for an NPC without a size (GetRaceGenderDefaultHeight; the same for
        // both genders in every race this client knows).
        static float DefaultSize(int race) => race >= 0 && race < DefaultSizes.Length ? DefaultSizes[race] : 6f;

        static readonly float[] DefaultSizes =
        {
            6f, 6f, 7f, 6f, 5f, 6f, 5f, 5.5f, 4f, 8f, // 0
            9f, 3.5f, 3f, 6f, 6f, 2f, 8.5f, 8f, 21f, 20f, // 10
            6f, 6f, 3.5f, 3f, 6f, 2f, 5f, 5f, 6f, 6f, // 20
            6f, 7.5f, 6f, 6f, 6f, 6f, 6f, 6f, 5f, 6f, // 30
            6f, 7f, 4f, 4.7f, 6f, 8f, 3f, 12f, 5f, 21f, // 40
            6f, 6f, 3f, 9f, 6f, 6f, 2f, 6f, 3f, 6f, // 50
            4f, 20f, 5f, 5f, 6f, 9f, 25f, 6f, 6f, 10f, // 60
            6f, 6f, 6f, 6f, 2.5f, 7f, 6f, 5f, 6f, 1.5f, // 70
            1f, 3.5f, 7f, 6f, 6f, 6f, 6f, 7f, 3f, 3f, // 80
            7f, 12f, 8f, 9f, 4f, 11.5f, 8f, 6f, 6f, 12f, // 90
            6f, 6f, 6f, 20f, 10f, 6.5f, 6f, 17f, 1f, 4f, // 100
            6f, 8f, 5f, 1f, 6f, 6f, 5f, 5f, 5f, 9f, // 110
            3f, 8f, 2f, 24f, 6f, 10f, 6f, 6f, 6f, 3f, // 120
            7f, 9f, 6f, 11f, 2.5f, 14f, 8f, 7f, 12f, 6f, // 130
            27f, 6f, 6f, 6f, 6f, 2f, 9f, 9f, 6f, 9f, // 140
            3f, 3f, 6f, 6f, 10f, 6f, 6f, 15f, 15f, 9f, // 150
            7f, 6f, 6f, 7f, 8f, 3f, 3f, 6f, 7f, 13f, // 160
            6f, 6f, 9f, 5f, 7f, 9f, 6f, 6f, 8f, 6f, // 170
            6f, 5.5f, 6f, 4f, 25f, 6f, 6f, 6f, 22f, 20f, // 180
            6f, 10f, 13.5f, 12f, 3f, 30f, 6f, 6f, 35f, 1.5f, // 190
            8f, 3f, 6f, 2f, 6f, 6f, 5f, 2f, 7f, 6f, // 200
            6f, 6f, 6f, 4f, 6f, 6f, 6f, 8f, 8f, 7f, // 210
            8f, 6f, 7f, 6f, 7f, 6f, 10f, 3f, 6f, 8f, // 220
            9f, 15f, 5f, 10f, 7f, 6f, 7f, 6f, 7f, 7f, // 230
        };
    }
}

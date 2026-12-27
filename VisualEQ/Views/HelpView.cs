using System.Numerics;
using System.Reflection;
using ImGuiNET;
using NsimGui;
using NsimGui.Widgets;
using VisualEQ.Engine;

namespace VisualEQ.Views
{
    // F1 cheat sheet. Registered once at App startup; the widget is added to the
    // GUI unconditionally but self-gates on Visible so we're free to toggle it
    // from the F1 hotkey without add/remove churn every keypress. See
    // Controller.ToggleHelp / EngineCore.OnKeyDown Key.F1.
    public class HelpView : BaseView
    {
        private readonly HelpWidget _widget;

        public HelpView(Controller controller) : base(controller)
        {
            _widget = new HelpWidget(controller);
        }

        public override void Setup(Gui gui) => gui.Add(_widget);

        public void Toggle() => _widget.Toggle();
    }

    // Standalone ImGui window. Non-declarative because it needs conditional
    // visibility and reads live engine state each frame for the footer.
    internal class HelpWidget : BaseWidget
    {
        private readonly Controller _controller;
        private readonly EngineCore _engine;
        private bool _visible;
        private bool _positioned;

        // Cached at construction; runtime probes Assembly.GetExecutingAssembly()
        // once. We show the informational version so publish-release.ps1's
        // AssemblyInformationalVersion (which carries the v-tag when built by CI)
        // renders instead of the placeholder 1.0.0.
        private readonly string _version;

        public HelpWidget(Controller controller)
        {
            _controller = controller;
            _engine = controller.Engine;
            var asm = Assembly.GetExecutingAssembly();
            _version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?? asm.GetName().Version?.ToString()
                       ?? "unknown";
        }

        public void Toggle() => _visible = !_visible;

        public override void Render(Gui gui)
        {
            if (!_visible) return;

            if (!_positioned)
            {
                ImGui.SetNextWindowSize(new Vector2(560, 600), Condition.FirstUseEver);
                ImGui.SetNextWindowPos(new Vector2(400, 90), Condition.FirstUseEver, Vector2.Zero);
                _positioned = true;
            }

            ImGui.BeginWindow($"Help (F1 to close)###{Id}");

            SectionHeader("How it works");
            Line("1. Click something in the zone, or in a list on the left.");
            Line("2. Change it on the right. The rows there open with a click. To change things, turn on Editing at the top.");
            Line("3. Press \"Save to database\", at the bottom. Before that, nothing is saved, and Undo takes back your last change. Review shows them all.");
            Line("4. Use #repop in game to see it.");
            Line("Only copies of an NPC or its loot, and new empty loot tables, drops and faction sets, are written to the database at once.");

            if (Part("Moving around", true))
            {
                Row("W A S D", "Move; with Shift faster");
                Row("Right-drag", "Look around (or the arrow keys)");
                Row("Space", "Fly to where the mouse points");
                Row("F", "Fly to the picked NPC or door");
                Row("Home", "Go high above the zone");
                Row("P", "Gravity on or off");
            }
            if (Part("Changing things with the mouse", true))
            {
                Row("Left-click", "Pick an NPC, a point of a route, a zone line or a door");
                Row("Left-drag", "Move it over the ground");
                Row("Ctrl + drag", "Move it, but keep its height");
                Row("Alt + drag", "Move it up, down and sideways as you see it");
                Row("Wheel + drag", "Push it away or pull it closer. A door: higher or lower");
                Row("Ctrl + dbl-click", "Put a new NPC there");
                Row("Double-click", "While drawing a route: add a point there");
            }
            if (Part("Other keys", true))
            {
                Row("E", "Editing on or off");
                Row("Ctrl+Z / Ctrl+Y", "Undo / redo (on AZERTY, Ctrl+W undoes too)");
                Row("Ctrl+D", "Duplicate the picked NPC, zone line box or door");
                Row("Delete", "Delete the picked NPC or door");
                Row("Escape", "Stop dragging or drawing, or close what is picked");
                Row("F1", "This help");
                Row("F8", "Trees on or off");
                Row("F9", "Hide the back of walls, on or off");
                Row("F10", "Change zone (asks first if something isn't saved)");
                Row("L", "Lighting on or off");
                Row("~", "Quit");
            }
            if (Part("NPCs", false))
            {
                Line("- A green cage is around the picked NPC, an orange one around those with unsaved changes. A yellow spike marks a stand-in: the NPC's own model isn't in the client. View turns these marks on and off.");
                Line("- A name with a percentage shares its spot with other NPCs, and the server picks one each time. \"Who spawns here\" shows them all. The number in each box is a weight: 1 and 1 is as good as 50 and 50.");
                Line("- The search finds those others too.");
            }
            if (Part("Routes", false))
            {
                Line("- The Routes tab starts with those that need fixing. Pick one, compare the green line with the old one, and press \"Fix this\". \"Fix many...\" does all the safe ones at once.");
                Line("- Routes of quests, events and boats are locked.");
                Line("- The lines show the way the server leads the NPCs, around walls. Red: it finds no way there, and the NPC goes straight. Faint: the NPCs pick their points at random, or don't walk. Magenta: no NPC uses the route.");
                Line("- Saving first writes the old points to an undo file.");
            }
            if (Part("Areas where NPCs wander", false))
            {
                Line("- Pick an NPC and choose \"Wanders in an area\" under Movement. Then drag on the ground, corner to corner. Later, drag a corner to resize the area, or the handle in the middle to move it. The sides always run north-south and east-west.");
                Line("- Green: the NPC walks there. Red: it has no way there and goes straight, through walls. No color: water, where it never stops.");
                Line("- The area is where it stops. On the way it may leave it, to get around a wall.");
                Line("- Spawns of the same group share one area. The panel says so before you change it.");
                Line("- \"All areas\" in the View menu shows those of the whole zone. Click one to pick an NPC that uses it, and again for the next one there.");
                Line("- Saving first writes the old areas to an undo file.");
            }
            if (Part("Zone lines", false))
            {
                Line("- A box is for a door or portal, a wall for the edge of an outdoor zone. Draw one, or put one where you are.");
                Line("- A box is as deep as it is wide. For a wide doorway, put small ones side by side with \"Duplicate\".");
                Line("- A box has no height limit until you give it one, so it also catches players on a floor above it that they can see it from. Use \"Limit the height\" under \"Shape and size\", or drag its top or bottom.");
                Line("- \"Doesn't work as a wall\": the server only looks at which side of a wall you are on, and there a part of the zone itself is on that side. Press \"Use ... instead\" to get boxes.");
                Line("- Red in the list: the line never works, or players land in another line that sends them on at once.");
                Line("- Where players land is picked and dragged like everything else. \"See where they land\" takes you there, also to another zone.");
            }
            if (Part("Doors", false))
            {
                Line("- The Doors tab has everything players can click or ride: doors, gates, lifts, levers, teleporters, and things that just stand there. Those with a problem come first, in red.");
                Line("- However you drag a door, it keeps its height, because it belongs in its doorway. The wheel changes that, or \"Position and tilt\".");
                Line("- \"Show it open\" moves it the way players see it.");
                Line("- A purple frame: players don't see it. The View menu hides all doors.");
                Line("- Saving first writes the old doors to an undo file. Then use #reload static in the zone.");
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Text($"VisualEQ {_version}   FPS {_engine.FPS:F0}");
            ImGui.Text($"Lighting: {(_engine.DeferredLightingOn ? "on" : "off")}   " +
                       $"Hidden backs: {(_engine.BackfaceCullingOn ? "on" : "off")}   " +
                       $"Trees: {(_engine.FoliageHidden ? "hidden" : "shown")}");
            ImGui.Text(_controller.DbFactory != null ? "Database: set up" : "Database: not set up (see Settings)");

            ImGui.EndWindow();
        }

        private bool Part(string title, bool open) =>
            ImGui.CollapsingHeader($"{title}###{Id}{title}", open ? TreeNodeFlags.DefaultOpen : 0);

        private static void Line(string text) => ImGui.TextWrapped(text);

        private static void SectionHeader(string title)
        {
            ImGui.Text(title);
            ImGui.Separator();
        }

        // Two-column row: fixed-width key on the left, description on the right.
        // ImGui.NET 0.4.6 has no LabelText overload we need — plain SameLine
        // with a fixed X offset is enough and lines the columns up cleanly.
        private static void Row(string key, string desc)
        {
            ImGui.Text(key);
            ImGui.SameLine(150);
            ImGui.Text(desc);
        }
    }
}

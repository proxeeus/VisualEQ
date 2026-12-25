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
            _widget = new HelpWidget(controller.Engine);
        }

        public override void Setup(Gui gui) => gui.Add(_widget);

        public void Toggle() => _widget.Toggle();
    }

    // Standalone ImGui window. Non-declarative because it needs conditional
    // visibility and reads live engine state each frame for the footer.
    internal class HelpWidget : BaseWidget
    {
        private readonly EngineCore _engine;
        private bool _visible;
        private bool _positioned;

        // Cached at construction; runtime probes Assembly.GetExecutingAssembly()
        // once. We show the informational version so publish-release.ps1's
        // AssemblyInformationalVersion (which carries the v-tag when built by CI)
        // renders instead of the placeholder 1.0.0.
        private readonly string _version;

        public HelpWidget(EngineCore engine)
        {
            _engine = engine;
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
                ImGui.SetNextWindowSize(new Vector2(460, 640), Condition.FirstUseEver);
                ImGui.SetNextWindowPos(new Vector2(20, 60), Condition.FirstUseEver, Vector2.Zero);
                _positioned = true;
            }

            ImGui.BeginWindow($"Cheat Sheet (F1 to close)###{Id}");

            SectionHeader("Camera");
            Row("W A S D",      "Move camera (forward / left / back / right)");
            Row("Arrow keys",   "Look up / down / left / right");
            Row("Shift + WASD", "Move faster (~3.3× speed)");
            Row("Space",        "Fly camera to cursor (raycast onto terrain)");
            Row("Home",         "Reset camera Z to 1000 (bird's-eye)");
            Row("F",            "Frame selected spawn (face-on, wall-aware)");

            ImGui.Spacing();
            SectionHeader("Keyboard");
            Row("F1",           "Show / hide this cheat sheet");
            Row("F8",           "Show / hide foliage (trees, pines, palms)");
            Row("F9",           "Toggle back-face culling (regression aid)");
            Row("F10",          "Return to main menu (prompts if unsaved)");
            Row("L",            "Toggle deferred lighting pass");
            Row("E",            "Toggle edit mode");
            Row("P",            "Toggle physics / gravity");
            Row("Delete",       "Mark selected spawn for deletion (edit mode)");
            Row("Escape",       "Cancel drag / exit grid mode / clear selection");
            Row("Ctrl+Z / Y",   "Undo / redo (Ctrl+W also works on AZERTY)");
            Row("Ctrl+D",       "Duplicate selected spawn (edit mode)");
            Row("Ctrl+LMB dbl", "Place new NPC at terrain hit (edit mode)");
            Row("~",            "Quit application");

            ImGui.Spacing();
            SectionHeader("Mouse");
            Row("Right-drag",   "Rotate camera (cursor hidden)");
            Row("Left-click",   "Select model (spawn / zone point / waypoint)");
            Row("Left-drag",    "Move selection along ground / surface");
            Row("Ctrl+drag",    "Move without Z snap (keep current altitude)");
            Row("Alt+drag",     "Move on camera-perpendicular plane");
            Row("Wheel + drag", "Push / pull selection along drag ray");
            Row("Dbl-click",    "In grid mode: place waypoint on terrain");

            ImGui.Spacing();
            SectionHeader("Workflow");
            ImGui.Text("- Press E to enter edit mode before moving or saving spawns.");
            ImGui.Text("- Sidebar (left) lists spawns; click to jump-frame, drag to");
            ImGui.Text("  move, Commit to save to the DB.");
            ImGui.Text("- Selected spawn shows a green wireframe cage (orange when");
            ImGui.Text("  it has a pending edit). Placeholder = yellow spike.");
            ImGui.Text("- Top-center HUD shows the selected spawn's focused NPC.");
            ImGui.Text("  Gold line means the spawngroup has multiple variants —");
            ImGui.Text("  open Spawn Info and use \"< prev variant / next >\" to swap");
            ImGui.Text("  the model + NPC editor onto a lower-chance sibling.");
            ImGui.Text("- Nameplates show on every spawn within 300 units; a (25%)");
            ImGui.Text("  suffix means the spawngroup has several variants.");
            ImGui.Text("- Spawn List search matches every NPC in every spawngroup, not");
            ImGui.Text("  just the primary — a lower-chance NPC still shows up.");
            ImGui.Text("- Spawn Info in edit mode shows every variant with an inline");
            ImGui.Text("  weight input, per-row delete X, and \"+ Add NPC to spawngroup\".");
            ImGui.Text("  chance is a WEIGHT: server rolls in [0, sum-1] and each row's");
            ImGui.Text("  effective % is shown next to its weight.");
            ImGui.Text("- Picking a grid in the Grid List flies the camera to its");
            ImGui.Text("  first waypoint. Grids with no spawn draw in magenta.");
            ImGui.Text("- Grid lines show the way the server leads the NPCs, around");
            ImGui.Text("  walls. Red: the server finds no way, the NPC goes straight.");
            ImGui.Text("  Faint: the NPCs pick waypoints at random, or don't walk.");
            ImGui.Text("- Grid Health lists the zone's grids worst first: broken,");
            ImGui.Text("  recorded walks, and grids locked by a quest. Pick a recorded");
            ImGui.Text("  or thinnable one to see its clean route and stage it.");
            ImGui.Text("  'Clean the whole zone' stages all the safe ones at once.");
            ImGui.Text("  Committing saves the old waypoints to an undo file first.");
            ImGui.Text("- Grid mode (sidebar toggle) turns LMB double-clicks into");
            ImGui.Text("  waypoint placements on the selected grid.");
            ImGui.Text("- NPC / FK pickers are floating windows — drag by the title");
            ImGui.Text("  bar to keep the sidebar visible while picking.");
            ImGui.Text("- Recent zones show at the top of the main menu (last 8).");
            ImGui.Text("- Configure the EQEmu DB via the Database Connection window.");
            ImGui.Text("- Ctrl+Z undoes any spawn edit before commit.");
            ImGui.Text("- F8 hides Kunark trees when they block your view.");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Text($"VisualEQ {_version}   FPS {_engine.FPS:F0}");
            ImGui.Text($"Deferred: {(_engine.DeferredLightingOn ? "ON" : "OFF")}   " +
                       $"Culling: {(_engine.BackfaceCullingOn ? "ON" : "OFF")}   " +
                       $"Foliage: {(_engine.FoliageHidden ? "HIDDEN" : "VISIBLE")}");

            ImGui.EndWindow();
        }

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

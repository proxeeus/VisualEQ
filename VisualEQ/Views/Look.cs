using System.Numerics;
using ImGuiNET;

namespace VisualEQ.Views
{
    // Colors and spacing of every window. Keep it calm: gray for everything, blue for the one button
    // that matters, orange for what isn't saved, red for what is wrong, green for what is fine.
    internal static class Look
    {
        public static readonly Vector4 Red = new Vector4(1f, 0.42f, 0.37f, 1f);
        public static readonly Vector4 Orange = new Vector4(1f, 0.68f, 0.27f, 1f);
        public static readonly Vector4 Green = new Vector4(0.52f, 0.9f, 0.55f, 1f);
        public static readonly Vector4 Dim = new Vector4(0.62f, 0.65f, 0.7f, 1f);
        static readonly Vector4 Blue = new Vector4(0.18f, 0.42f, 0.78f, 1f);
        static readonly Vector4 BlueHover = new Vector4(0.24f, 0.5f, 0.88f, 1f);
        static readonly Vector4 BlueActive = new Vector4(0.14f, 0.35f, 0.68f, 1f);

        public static void Apply()
        {
            var s = ImGui.GetStyle();
            s.WindowRounding = 0f;
            s.ChildWindowRounding = 4f;
            s.FrameRounding = 4f;
            s.GrabRounding = 4f;
            s.ScrollbarRounding = 6f;
            s.ScrollbarSize = 12f;
            s.WindowPadding = new Vector2(10, 8);
            s.FramePadding = new Vector2(8, 4);
            s.ItemSpacing = new Vector2(8, 5);

            void Gray(ColorTarget target, float v, float alpha = 1f) => s.SetColor(target, new Vector4(v, v * 1.04f, v * 1.12f, alpha));
            Gray(ColorTarget.Text, 0.88f);
            Gray(ColorTarget.WindowBg, 0.1f, 0.97f);
            Gray(ColorTarget.ChildBg, 0f, 0f);
            Gray(ColorTarget.PopupBg, 0.13f, 0.99f);
            Gray(ColorTarget.Border, 0.27f, 0.7f);
            Gray(ColorTarget.FrameBg, 0.18f);
            Gray(ColorTarget.FrameBgHovered, 0.24f);
            Gray(ColorTarget.FrameBgActive, 0.28f);
            Gray(ColorTarget.TitleBg, 0.13f);
            Gray(ColorTarget.TitleBgActive, 0.19f);
            Gray(ColorTarget.TitleBgCollapsed, 0.13f);
            Gray(ColorTarget.ScrollbarBg, 0.08f, 0.5f);
            Gray(ColorTarget.ScrollbarGrab, 0.3f);
            Gray(ColorTarget.ScrollbarGrabHovered, 0.38f);
            Gray(ColorTarget.ScrollbarGrabActive, 0.45f);
            Gray(ColorTarget.Button, 0.23f);
            Gray(ColorTarget.ButtonHovered, 0.31f);
            Gray(ColorTarget.ButtonActive, 0.37f);
            Gray(ColorTarget.Header, 0.2f);
            Gray(ColorTarget.HeaderHovered, 0.27f);
            Gray(ColorTarget.HeaderActive, 0.32f);
            Gray(ColorTarget.Separator, 0.27f);
            s.SetColor(ColorTarget.SliderGrab, Blue);
            s.SetColor(ColorTarget.SliderGrabActive, BlueHover);
            s.SetColor(ColorTarget.CheckMark, BlueHover);
        }

        // The one button of a panel that matters, or the tab that is open.
        public static bool MainButton(string label, Vector2 size)
        {
            ImGui.PushStyleColor(ColorTarget.Button, Blue);
            ImGui.PushStyleColor(ColorTarget.ButtonHovered, BlueHover);
            ImGui.PushStyleColor(ColorTarget.ButtonActive, BlueActive);
            var clicked = ImGui.Button(label, size);
            ImGui.PopStyleColor(3);
            return clicked;
        }

        public static bool Toggle(string label, bool on, Vector2 size) => on ? MainButton(label, size) : ImGui.Button(label, size);

        public static void Wrapped(string text, Vector4? color = null)
        {
            if (color.HasValue) ImGui.PushStyleColor(ColorTarget.Text, color.Value);
            ImGui.TextWrapped(text);
            if (color.HasValue) ImGui.PopStyleColor();
        }

        // Shown while the mouse is over the item drawn last.
        public static void Tip(string text)
        {
            if (ImGui.IsItemHovered(HoveredFlags.Default)) ImGui.SetTooltip(text);
        }
    }
}

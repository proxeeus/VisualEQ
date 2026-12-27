using System;
using System.Numerics;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Engine
{
    // Draws a new area on the ground, or drags the one that is shown: a corner to resize it, the handle in
    // its middle to move it. Boxes are in scene coordinates.
    public class AreaEditor
    {
        const float Reach = 13;             // pixels around a handle that still count
        const int DragThresholdPixels = 4;
        const float Smallest = 5;
        public const int Middle = 4;        // the handles before it are the corners

        readonly EngineCore Engine;

        public AreaEditor(EngineCore engine) => Engine = engine;

        // The area that can be dragged now; null when there is none. Set every frame.
        public Box? Shown;
        // The height of the ground at a place, for the handles.
        public Func<float, float, float> GroundAt;

        // Whether a place is under water, where that is known. An area lies on the water, not on the sea floor.
        public Func<Vector3, bool> InWater;

        // While it is on, the next drag draws a new area.
        public bool Drawing;

        // As it is under the mouse now. Null while nothing is dragged.
        public Box? Live { get; private set; }

        public event Action<Box> OnDrawn;                   // a new area
        public event Action<Box, bool> OnChanged;           // the shown one, and whether it was only moved
        public event Action<Vector3> OnGroundClicked;       // a click on nothing but the ground

        bool Held;
        int Handle, StartX, StartY;
        Box From;
        Vector2 Grab, Anchor;
        float PlaneZ;

        public Vector3[] Handles()
        {
            var box = Live ?? Shown;
            if (box == null || GroundAt == null || Drawing && !Held) return Array.Empty<Vector3>();
            var (min, max) = (box.Value.Min, box.Value.Max);
            var middle = (min + max) / 2;
            Vector3 At(float x, float y, float lift) => new Vector3(x, y, GroundAt(x, y) + lift);
            return new[]
            {
                At(min.X, min.Y, 0.5f), At(max.X, min.Y, 0.5f), At(max.X, max.Y, 0.5f), At(min.X, max.Y, 0.5f),
                // Above the heads: an NPC often stands right there.
                At(middle.X, middle.Y, MiddleLift),
            };
        }
        public const float MiddleLift = 14;

        // In pixels of the window; null behind the camera.
        public Vector2? OnScreen(Vector3 at)
        {
            var clip = Vector4.Transform(new Vector4(at, 1), FpsCamera.Matrix * ProjectionMat);
            return clip.W < 0.5f ? (Vector2?)null
                : new Vector2((clip.X / clip.W * 0.5f + 0.5f) * Engine.Width, (0.5f - clip.Y / clip.W * 0.5f) * Engine.Height);
        }

        public int? HandleAt(int mouseX, int mouseY)
        {
            var handles = Handles();
            int? best = null;
            var nearest = Reach * Engine.Gui.Scale.X;
            for (var i = 0; i < handles.Length; i++)
            {
                if (!(OnScreen(handles[i]) is Vector2 at)) continue;
                var distance = Vector2.Distance(at, new Vector2(mouseX, mouseY));
                if (distance >= nearest) continue;
                nearest = distance;
                best = i;
            }
            return best;
        }

        // True when the click is for an area.
        public bool Click(int mouseX, int mouseY)
        {
            Held = false;
            Live = null;
            (StartX, StartY) = (mouseX, mouseY);
            if (Drawing)
            {
                PlaneZ = Camera.Position.Z;
                if (GroundUnder(mouseX, mouseY) is Vector3 at)
                {
                    Held = true;
                    Anchor = new Vector2(at.X, at.Y);
                    PlaneZ = at.Z;
                }
                return true;
            }
            if (Shown == null || !(HandleAt(mouseX, mouseY) is int handle)) return false;
            Held = true;
            Handle = handle;
            From = Shown.Value;
            var spot = Handles()[handle];
            PlaneZ = spot.Z;
            var ground = GroundUnder(mouseX, mouseY) ?? spot;
            Grab = new Vector2(spot.X - ground.X, spot.Y - ground.Y);
            // The handle in the middle hangs in the air, so the ground behind it can be far away. That is
            // fine: only how far the mouse goes counts. A corner lies on the ground, unless a hill hides it.
            if (handle != Middle && Grab.Length() > From.Size.Length()) Grab = Vector2.Zero;
            return true;
        }

        public void UpdateDrag(int mouseX, int mouseY)
        {
            if (!Held) return;
            if (Live == null)
            {
                var (dx, dy) = (mouseX - StartX, mouseY - StartY);
                if (dx * dx + dy * dy < DragThresholdPixels * DragThresholdPixels) return;
            }
            if (!(GroundUnder(mouseX, mouseY) is Vector3 ground)) return;
            var at = new Vector2(ground.X, ground.Y);
            if (Drawing)
            {
                Live = new Box(Anchor, at);
                return;
            }
            at += Grab;
            if (Handle == Middle)
            {
                var move = at - (From.Min + From.Max) / 2;
                Live = new Box(From.Min + move, From.Max + move);
                return;
            }
            var opposite = new Vector2(Handle == 0 || Handle == 3 ? From.Max.X : From.Min.X, Handle < 2 ? From.Max.Y : From.Min.Y);
            Live = new Box(opposite, at);
        }

        // The ground where the mouse points. Over the sky, the height of where the drag began.
        Vector3? GroundUnder(int mouseX, int mouseY)
        {
            var (eye, way) = Engine.MouseRay(mouseX, mouseY);
            var hit = Collider?.FindIntersection(eye, way);
            if (hit != null) return Surface(eye, hit.Value.Item2);
            if (Math.Abs(way.Z) < 1e-4f) return null;
            var t = (PlaneZ - eye.Z) / way.Z;
            return t > 0 && t < 10000 ? eye + way * t : (Vector3?)null;
        }

        // Where the way down to a place under water goes in.
        public Vector3 Surface(Vector3 above, Vector3 below)
        {
            below += Vector3.Normalize(above - below) * 0.5f;
            if (InWater == null || !InWater(below) || InWater(above)) return below;
            for (var i = 0; i < 16; i++)
            {
                var half = (above + below) / 2;
                if (InWater(half)) below = half;
                else above = half;
            }
            return above;
        }

        public void StopDrag()
        {
            var box = Live;
            var (drew, held) = (Drawing, Held);
            Held = false;
            Live = null;
            // Too small to be meant: a click, or a slip.
            if (!held || box == null || box.Value.Size.X < Smallest || box.Value.Size.Y < Smallest) return;
            Drawing = false;
            if (drew) OnDrawn?.Invoke(box.Value);
            else OnChanged?.Invoke(box.Value, Handle == Middle);
        }

        // Escape: first the drag, then the drawing. False when there was nothing to stop.
        public bool Cancel()
        {
            if (!Held && !Drawing) return false;
            if (!Held) Drawing = false;
            Held = false;
            Live = null;
            return true;
        }

        public void ClickGround(int mouseX, int mouseY)
        {
            var (eye, way) = Engine.MouseRay(mouseX, mouseY);
            var hit = Collider?.FindIntersection(eye, way);
            if (hit != null) OnGroundClicked?.Invoke(hit.Value.Item2);
        }
    }
}

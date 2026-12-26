using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenTK.Input;
using static VisualEQ.Engine.Globals;
using Vector3 = System.Numerics.Vector3;

namespace VisualEQ.Engine
{
    // Picks and drags the props of the scene. A drag keeps the height: a door is part of a wall, so
    // the ground under the mouse says nothing about where it belongs. The mouse wheel changes it.
    public class PropEditor
    {
        const int DragThresholdPixels = 8;

        // Looking flatter than this along the ground, a small move of the mouse would send the
        // prop across the zone. Then it only goes sideways.
        const float FlatView = 0.3f;

        readonly EngineCore Engine;

        public bool EditModeEnabled;

        // Whether this prop may be dragged at all.
        public Func<Prop, bool> CanMove;

        public event Action<Prop> OnClicked;                            // null: a click on nothing
        public event Action<Prop> OnDragStarted;
        public event Action<Prop, Vector3, Vector3> OnDragCompleted;    // from, to

        Prop Held;
        bool Dragging;
        int StartX, StartY;
        Vector3 From, Grab, Normal;
        float Lift;

        public PropEditor(EngineCore engine) => Engine = engine;

        public bool IsDragging => Dragging;

        // The prop under the mouse and how far away it is. Walls hide it, like they do on screen.
        public (Prop Prop, float Distance)? Pick(int mouseX, int mouseY)
        {
            if (!Engine.PropsShown || Engine.Props.Count == 0) return null;
            var (eye, way) = Engine.MouseRay(mouseX, mouseY);
            (Prop, float Distance)? best = null;
            foreach (var prop in Engine.Props)
                if (prop.Hit(eye, way) is float distance && (best == null || distance < best.Value.Distance))
                    best = (prop, distance);
            if (best == null) return null;

            var wall = Collider?.FindIntersection(eye, way);
            // A door may be sunk into its wall a little.
            return wall.HasValue && (wall.Value.Item2 - eye).Length() < best.Value.Distance - 3f ? null : best;
        }

        public void Click(Prop prop, int mouseX, int mouseY)
        {
            OnClicked?.Invoke(prop);
            Held = null;
            Dragging = false;
            if (prop == null || !EditModeEnabled || CanMove?.Invoke(prop) == false) return;
            Held = prop;
            StartX = mouseX;
            StartY = mouseY;
        }

        public void UpdateDrag(int mouseX, int mouseY)
        {
            if (Held == null) return;
            if (!Dragging)
            {
                var (dx, dy) = (mouseX - StartX, mouseY - StartY);
                if (dx * dx + dy * dy < DragThresholdPixels * DragThresholdPixels) return;
                OnDragStarted?.Invoke(Held);
                Dragging = true;
                From = Held.Position;
                Lift = 0;
                var (_, way) = Engine.MouseRay(mouseX, mouseY);
                var ahead = Vector3.Transform(FpsCamera.Forward, Camera.LookRotation);
                ahead.Z = 0;
                Normal = Math.Abs(way.Z) >= FlatView || ahead.LengthSquared() < 1e-6f ? Vector3.UnitZ : Vector3.Normalize(ahead);
                Grab = From - (Under(mouseX, mouseY) ?? From);
            }
            if (Under(mouseX, mouseY) is Vector3 at)
            {
                var to = at + Grab;
                Held.Position = new Vector3(to.X, to.Y, From.Z + Lift);
            }
        }

        // Where the mouse points on the plane through the prop's place.
        Vector3? Under(int mouseX, int mouseY)
        {
            var (eye, way) = Engine.MouseRay(mouseX, mouseY);
            var speed = Vector3.Dot(way, Normal);
            if (Math.Abs(speed) < 1e-4f) return null;
            var t = Vector3.Dot(From - eye, Normal) / speed;
            return t > 0 && t < 5000 ? eye + way * t : (Vector3?)null;
        }

        public void AdjustHeight(float amount)
        {
            if (!Dragging) return;
            Lift += amount * 0.25f;
            Held.Position.Z = From.Z + Lift;
        }

        public void StopDrag()
        {
            var (prop, moved) = (Held, Dragging);
            Held = null;
            Dragging = false;
            if (moved) OnDragCompleted?.Invoke(prop, From, prop.Position);
        }

        public void CancelDrag()
        {
            if (Dragging) Held.Position = From;
            Held = null;
            Dragging = false;
        }
    }
}

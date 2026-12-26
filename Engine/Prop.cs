using System;
using System.Numerics;

namespace VisualEQ.Engine
{
    // What a prop looks like. Any number of props share one, each at its own place.
    public class PropModel
    {
        public readonly Model Model;

        // Three corners for each triangle, both in the model's own space: what a click can hit.
        public readonly Vector3[] Corners;
        public readonly Vector3 Min, Max;

        public PropModel(Model model, Vector3[] corners)
        {
            Model = model;
            Corners = corners;
            Min = new Vector3(float.MaxValue);
            Max = new Vector3(float.MinValue);
            foreach (var corner in corners)
            {
                Min = Vector3.Min(Min, corner);
                Max = Vector3.Max(Max, corner);
            }
        }
    }

    // A thing of the zone that can stand anywhere, turn and move: a door.
    public class Prop
    {
        public PropModel Model;

        public Vector3 Position;
        public Quaternion Rotation = Quaternion.Identity;
        public float Scale = 1;

        // How far it is from its place while it opens. A drag moves the place.
        public Vector3 Offset;

        // Drawn as an outline by the controller, because players don't see it.
        public bool Unseen;

        public Matrix4x4 Transform =>
            Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Position + Offset);

        // Its box in its own space. Things without a model are a block of this size.
        const float Block = 1.5f;
        public Vector3 Min => Model?.Min ?? new Vector3(-Block);
        public Vector3 Max => Model?.Max ?? new Vector3(Block);
        public Vector3 Middle => Vector3.Transform((Min + Max) * 0.5f, Transform);
        public float Radius => (Max - Min).Length() * 0.5f * Scale;

        // How far along the ray it is hit, or null. `direction` has length 1.
        public float? Hit(Vector3 origin, Vector3 direction)
        {
            var toMiddle = Middle - origin;
            var along = Vector3.Dot(toMiddle, direction);
            // A thin door seen from its edge, or one far away, still needs something to click on.
            var slack = Math.Max(0.25f, along * 0.004f);
            var radius = Radius + slack;
            if (along < -radius || toMiddle.LengthSquared() - along * along > radius * radius) return null;

            if (!Matrix4x4.Invert(Transform, out var inverse)) return null;
            var from = Vector3.Transform(origin, inverse);
            var way = Vector3.TransformNormal(direction, inverse); // not normalized, so distances stay those of the scene

            // The whole box for what is only an outline.
            if (Model == null || Unseen) return HitBox(from, way, new Vector3(slack / Scale));

            float? best = null;
            for (var i = 0; i + 2 < Model.Corners.Length; i += 3)
                if (HitTriangle(from, way, Model.Corners[i], Model.Corners[i + 1], Model.Corners[i + 2]) is float t && (best == null || t < best))
                    best = t;
            if (best != null) return best;

            // Next to it: only for small things, or the gaps in a gate and the air around a bridge would count.
            return Radius < slack * 8 ? HitBox(from, way, new Vector3(slack / Scale)) : null;
        }

        float? HitBox(Vector3 from, Vector3 way, Vector3 slack)
        {
            float near = 0, far = float.MaxValue;
            bool Slab(float at, float speed, float min, float max)
            {
                if (Math.Abs(speed) < 1e-6f) return at >= min && at <= max;
                var a = (min - at) / speed;
                var b = (max - at) / speed;
                near = Math.Max(near, Math.Min(a, b));
                far = Math.Min(far, Math.Max(a, b));
                return near <= far;
            }
            var lo = Min - slack;
            var hi = Max + slack;
            return Slab(from.X, way.X, lo.X, hi.X) && Slab(from.Y, way.Y, lo.Y, hi.Y) && Slab(from.Z, way.Z, lo.Z, hi.Z) ? near : (float?)null;
        }

        // Möller-Trumbore, both sides.
        static float? HitTriangle(Vector3 from, Vector3 way, Vector3 a, Vector3 b, Vector3 c)
        {
            var ab = b - a;
            var ac = c - a;
            var p = Vector3.Cross(way, ac);
            var det = Vector3.Dot(ab, p);
            if (Math.Abs(det) < 1e-9f) return null;
            var s = (from - a) / det;
            var u = Vector3.Dot(s, p);
            if (u < 0 || u > 1) return null;
            var q = Vector3.Cross(s, ab);
            var v = Vector3.Dot(way, q);
            if (v < 0 || u + v > 1) return null;
            var t = Vector3.Dot(ac, q);
            return t > 0 ? t : (float?)null;
        }
    }
}

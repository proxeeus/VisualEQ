using System;
using System.Numerics;

namespace VisualEQ.Engine
{
    public class AnimatedMesh
    {
        public bool Enabled = true;

        public readonly Material Material;
        readonly MeshGeometry Geometry;

        // Preferred path: pre-built shared geometry, per-variant material. Used by
        // Loader.LoadCharacter so npc.Texture / npc.HelmTexture / npc.Face variants
        // of the same base model share the same VBOs / VAOs / index buffers.
        public AnimatedMesh(Material material, MeshGeometry geometry)
        {
            Material = material;
            Geometry = geometry;
        }

        public void Draw(Matrix4x4 projView, Matrix4x4 modelMat, string animation, float aniTime, bool forward)
        {
            if (!Enabled) return;
            if (forward && Material.Deferred || !forward && !Material.Deferred) return;

            if (!Geometry.Animations.TryGetValue(animation, out var aniData)) return;

            var frame = aniTime / aniData.FrameTime;
            Material.Use(projView, MaterialUse.Animated);
            Material.SetModelMatrix(modelMat);
            Material.SetInterpolation(frame - MathF.Floor(frame));
            Geometry.Draw(aniData, (int)frame % aniData.FrameCount);
            Material.Done();
        }
    }
}

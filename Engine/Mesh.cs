using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CollisionManager;
using ImageLib;
using VisualEQ.Common;
using OpenTK.Graphics.OpenGL4;
using static VisualEQ.Engine.Globals;

namespace VisualEQ.Engine
{
    public class Mesh
    {
        public Material Material;
        readonly Vao Vao;
        readonly Buffer<uint> IndexBuffer;
        readonly Buffer<float> VertexBuffer;
        public readonly List<Triangle> PhysicsMesh;
        public readonly bool IsCollidable;
        // The box around it, in the space of its model.
        public readonly Vector3 Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue);

        public Mesh(Material material, float[] vdata, uint[] indices, bool isCollidable)
        {
            Material = material;

            Vao = new Vao();
            Vao.Attach(IndexBuffer = new Buffer<uint>(indices, BufferTarget.ElementArrayBuffer));
            Vao.Attach(VertexBuffer = new Buffer<float>(vdata), (0, typeof(Vector3)), (1, typeof(Vector3)), (2, typeof(Vector2)));

            for (var i = 0; i + 7 < vdata.Length; i += 8)
            {
                var at = new Vector3(vdata[i], vdata[i + 1], vdata[i + 2]);
                Min = Vector3.Min(Min, at);
                Max = Vector3.Max(Max, at);
            }

            IsCollidable = isCollidable;

            if (IsCollidable)
                PhysicsMesh = (indices.Length / 3).Times(i =>
                {
                    i *= 3;
                    Vector3 GetPoint(int off)
                    {
                        var voff = indices[i + off] * 8;
                        return vec3(vdata[voff + 0], vdata[voff + 1], vdata[voff + 2]);
                    }
                    return new Triangle(GetPoint(0), GetPoint(1), GetPoint(2));
                }).ToList();
        }

        public void Draw(Matrix4x4 projView, Matrix4x4 modelMat, bool forward)
        {
            if (forward && Material.Deferred || !forward && !Material.Deferred) return;
            Material.Use(projView, MaterialUse.Static);
            Material.SetModelMatrix(modelMat);

            Vao.Bind(() => GL.DrawElements(PrimitiveType.Triangles, IndexBuffer.Length, DrawElementsType.UnsignedInt, IntPtr.Zero));
            Material.Done();
        }

        // Its triangles alone, with the program that is in use.
        public void DrawShape() =>
            Vao.Bind(() => GL.DrawElements(PrimitiveType.Triangles, IndexBuffer.Length, DrawElementsType.UnsignedInt, IntPtr.Zero));
    }
}

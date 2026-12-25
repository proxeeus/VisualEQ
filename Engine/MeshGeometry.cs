using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenTK.Graphics.OpenGL4;

namespace VisualEQ.Engine
{
    // Shared per-mesh GL state: index buffer + one vertex buffer and VAO per animation.
    // Instantiated once per (archive, model, pose, mesh index) and reused across every
    // AniModel variant that differs only in material (texture, helm, face).
    public class MeshGeometry
    {
        const int FloatsPerVertex = 8; // position, normal, texture coordinates

        // All frames of an animation follow each other in one buffer, and the first one is
        // repeated at the end. The VAO sees that buffer twice, the second time one frame
        // further on, so a single VAO can draw any frame blended into the next: only the base
        // vertex changes. (A VAO per frame would be hundreds of them for each humanoid.)
        public class Animation
        {
            public readonly int FrameCount;
            public readonly float FrameTime; // seconds

            readonly int VerticesPerFrame;
            readonly Buffer<float> Vertices;
            readonly Vao Vao = new Vao();

            internal Animation(Buffer<uint> indices, IReadOnlyList<IReadOnlyList<float>> frames, float frameTime)
            {
                FrameCount = frames.Count;
                FrameTime = frameTime;
                VerticesPerFrame = frames[0].Count / FloatsPerVertex;

                var moves = FrameCount > 1;
                Vertices = new Buffer<float>((moves ? frames.Concat(new[] { frames[0] }) : frames).SelectMany(x => x).ToArray());
                Vao.Attach(indices);
                Vao.Attach(Vertices, (0, typeof(Vector3)), (1, typeof(Vector3)), (2, typeof(Vector2)));
                Vao.AttachAt(Vertices, moves ? VerticesPerFrame * FloatsPerVertex * sizeof(float) : 0,
                    (3, typeof(Vector3)), (4, typeof(Vector3)), (5, typeof(Vector2)));
            }

            internal void Draw(int frame, int indexCount) => Vao.Bind(() =>
                GL.DrawElementsBaseVertex(PrimitiveType.Triangles, indexCount, DrawElementsType.UnsignedInt, IntPtr.Zero, frame * VerticesPerFrame));

            internal void Destroy()
            {
                Vao.Destroy();
                Vertices.Destroy();
            }
        }

        readonly Buffer<uint> IndexBuffer;
        public readonly IReadOnlyDictionary<string, Animation> Animations;

        public MeshGeometry(uint[] indices, IEnumerable<(string Name, float FrameTime, IReadOnlyList<IReadOnlyList<float>> Frames)> animations)
        {
            IndexBuffer = new Buffer<uint>(indices, BufferTarget.ElementArrayBuffer);
            Animations = animations.ToDictionary(x => x.Name, x => new Animation(IndexBuffer, x.Frames, x.FrameTime));
        }

        public void Draw(Animation animation, int frame) => animation.Draw(frame, IndexBuffer.Length);

        // Releases every GL object owned by this geometry. Must run on the GL thread —
        // Buffer/Vao.Destroy() call GL.DeleteBuffer / DeleteVertexArray directly.
        public void Destroy()
        {
            IndexBuffer.Destroy();
            foreach (var animation in Animations.Values)
                animation.Destroy();
        }
    }
}

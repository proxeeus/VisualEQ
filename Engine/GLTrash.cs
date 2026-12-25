using System.Collections.Concurrent;
using OpenTK.Graphics.OpenGL4;

namespace VisualEQ.Engine
{
    // OpenGL objects whose wrapper was garbage collected. Finalizers run on their own thread, which
    // has no OpenGL context: a GL.Delete* there crashes the app on macOS and does nothing elsewhere.
    // So a finalizer only puts the id in here, and the render loop deletes it on the GL thread.
    static class GLTrash
    {
        internal enum Kind { Buffer, VertexArray, Texture }

        // Dropping a zone frees thousands at once: spread over a few frames, it doesn't show.
        const int MaxPerFrame = 1000;

        static readonly ConcurrentQueue<(Kind Kind, int Id)> Waiting = new ConcurrentQueue<(Kind, int)>();

        // From any thread.
        internal static void Add(Kind kind, int id)
        {
            if (id != 0) Waiting.Enqueue((kind, id));
        }

        // On the GL thread, once per frame.
        internal static void Empty()
        {
            for (var i = 0; i < MaxPerFrame && Waiting.TryDequeue(out var item); i++)
                switch (item.Kind)
                {
                    case Kind.Buffer: GL.DeleteBuffer(item.Id); break;
                    case Kind.VertexArray: Vao.Delete(item.Id); break;
                    case Kind.Texture: GL.DeleteTexture(item.Id); break;
                }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;
using OpenTK.Graphics.OpenGL4;

namespace VisualEQ.Engine
{
    // Renders path grid waypoints for the selected spawn: the way from waypoint to waypoint
    // in `number` order plus a small crosshair at each waypoint. Same dynamic VBO pattern
    // as SpawnMarkers — kept as a separate class so its style (color, width) evolves
    // independently from the state markers.
    public class PathGridRenderer
    {
        const int MaxLines = 32768;       // the way around every corner, for grids of 2000 waypoints
        const int FloatsPerVertex = 7;   // 3 pos + 4 color

        readonly Vao _vao;
        readonly Buffer<float> _buffer;
        readonly Program _program;
        int _lineCount;
        int _onTop;                       // so many of them, the first ones, show through walls

        public PathGridRenderer()
        {
            _buffer = new Buffer<float>(
                new float[MaxLines * 2 * FloatsPerVertex],
                BufferTarget.ArrayBuffer,
                BufferUsageHint.DynamicDraw);

            _vao = new Vao();
            _vao.Attach(_buffer, (0, typeof(Vector3)), (1, typeof(Vector4)));

            // OpenGL drivers draw lines one pixel wide whatever GL.LineWidth says, so the geometry shader
            // makes a strip of each: thinner with distance, within limits, and with a dark edge that
            // sets it off from bright and dark ground alike.
            _program = new Program(@"
#version 410
precision highp float;
layout (location = 0) in vec3 aPosition;
layout (location = 1) in vec4 aColor;
uniform mat4 uProjectionViewMat;
out vec4 vColor;

void main() {
    vColor = aColor;
    gl_Position = uProjectionViewMat * vec4(aPosition, 1);
}
", @"
#version 410
precision highp float;
in vec4 gColor;
noperspective in float gSide;
layout (location = 0) out vec4 color;

void main() {
    color = vec4(gColor.rgb * (1.0 - smoothstep(0.55, 0.75, abs(gSide)) * 0.9), gColor.a);
}
", @"
#version 410
precision highp float;
layout (lines) in;
layout (triangle_strip, max_vertices = 4) out;
in vec4 vColor[];
uniform vec2 uScreen;       // in pixels
uniform float uScale;
out vec4 gColor;
noperspective out float gSide;

const float Near = 0.1;

float halfWidth(float distance) {
    float unit = uScreen.y / 1080.0 * uScale;
    return clamp(250.0 / distance, 2.0, 4.0) * unit;
}

void corner(vec4 p, vec2 offset, float side, vec4 color) {
    gColor = color;
    gSide = side;
    gl_Position = vec4(p.xy + offset / uScreen * 2.0 * p.w, p.zw);
    EmitVertex();
}

void main() {
    vec4 a = gl_in[0].gl_Position, b = gl_in[1].gl_Position;
    if (a.w < Near && b.w < Near) return;
    if (a.w < Near) a = mix(a, b, (Near - a.w) / (b.w - a.w));
    if (b.w < Near) b = mix(b, a, (Near - b.w) / (a.w - b.w));

    vec2 along = (b.xy / b.w - a.xy / a.w) * uScreen;
    along = dot(along, along) > 1e-6 ? normalize(along) : vec2(1, 0);
    vec2 across = vec2(-along.y, along.x);
    float wa = halfWidth(a.w), wb = halfWidth(b.w);
    // A little longer at both ends, so there are no gaps in the corners.
    corner(a, (across - along) * wa, 1, vColor[0]);
    corner(a, (-across - along) * wa, -1, vColor[0]);
    corner(b, (across + along) * wb, 1, vColor[1]);
    corner(b, (-across + along) * wb, -1, vColor[1]);
    EndPrimitive();
}
");
        }

        public void SetLines(IReadOnlyList<(Vector3 A, Vector3 B, Vector4 Color)> lines,
            IReadOnlyList<(Vector3 A, Vector3 B, Vector4 Color)> onTop = null)
        {
            _onTop = Math.Min(onTop?.Count ?? 0, MaxLines);
            var count = Math.Min(_onTop + lines.Count, MaxLines);
            var data = new float[count * 2 * FloatsPerVertex];
            for (int i = 0; i < count; i++)
            {
                var (a, b, c) = i < _onTop ? onTop[i] : lines[i - _onTop];
                int o = i * 2 * FloatsPerVertex;
                data[o + 0] = a.X; data[o + 1] = a.Y; data[o + 2] = a.Z;
                data[o + 3] = c.X; data[o + 4] = c.Y; data[o + 5] = c.Z; data[o + 6] = c.W;
                data[o + 7] = b.X; data[o + 8] = b.Y; data[o + 9] = b.Z;
                data[o + 10] = c.X; data[o + 11] = c.Y; data[o + 12] = c.Z; data[o + 13] = c.W;
            }
            _lineCount = count;
            if (count > 0) _buffer.Update(data);
        }

        public void Draw(Matrix4x4 projView, Vector2 screen)
        {
            if (_lineCount == 0) return;

            _program.Use();
            _program.SetUniform("uProjectionViewMat", projView);
            _program.SetUniform("uScreen", screen);
            _program.SetUniform("uScale", 1f);

            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha);
            _vao.Bind(() =>
            {
                GL.DrawArrays(PrimitiveType.Lines, _onTop * 2, (_lineCount - _onTop) * 2);
                if (_onTop == 0) return;
                _program.SetUniform("uScale", 1.6f);
                GL.Disable(EnableCap.DepthTest);
                GL.DrawArrays(PrimitiveType.Lines, 0, _onTop * 2);
                GL.Enable(EnableCap.DepthTest);
            });

            GL.Disable(EnableCap.Blend);
        }
    }
}

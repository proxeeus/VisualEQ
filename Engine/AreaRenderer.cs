using System;
using System.Collections.Generic;
using System.Numerics;
using OpenTK.Graphics.OpenGL4;

namespace VisualEQ.Engine
{
    // What is known about the ground of an area, square by square. The first square is at `Corner`; columns
    // go along the scene's Y and rows along its X, because the database has the two swapped.
    public sealed class GroundMap
    {
        public Vector2 Corner;
        public float Square;
        public int Columns, Rows;
        public byte[] Colors;       // 4 for each square: whether it's green, whether it's red, and 2 not used
        public float[] Heights;     // of the ground that is meant, where a place has several storeys
        public float HeightStep;    // how far apart the heights were taken, which can be more than a square
    }

    public struct Box
    {
        public Vector2 Min, Max;
        public Box(Vector2 a, Vector2 b) { Min = Vector2.Min(a, b); Max = Vector2.Max(a, b); }
        public Vector2 Size => Max - Min;
        public bool Contains(Vector2 p) => p.X >= Min.X && p.Y >= Min.Y && p.X <= Max.X && p.Y <= Max.Y;
    }

    // Paints areas onto the ground: draws the zone's own triangles once more, over themselves, and only
    // colors what is inside. So an area follows every bump, and moving it costs nothing.
    public class AreaRenderer
    {
        public const int MaxOthers = 128;

        readonly Program _program;
        int _colors, _heights;
        GroundMap _uploaded;

        public AreaRenderer()
        {
            _program = new Program(@"
#version 410
precision highp float;
layout (location = 0) in vec3 aPosition;
uniform mat4 uProjectionViewMat;
out vec3 vPosition;

void main() {
    vPosition = aPosition;
    gl_Position = uProjectionViewMat * vec4(aPosition, 1);
}
", @"
#version 410
precision highp float;
in vec3 vPosition;
layout (location = 0) out vec4 color;

uniform int uHasBox;
uniform int uWater;                 // only the edge, on what lies level
uniform vec4 uBox;                  // min and max
uniform vec4 uOthers[" + MaxOthers + @"];
uniform int uOtherCount;
uniform int uHasMap;
uniform vec3 uMapAt;                // corner, size of a square
uniform float uHeightStep;
uniform sampler2D uColors, uHeights;

const vec4 Plain = vec4(0.35, 0.62, 1.0, 0.30);
const vec4 Green = vec4(0.25, 0.90, 0.35, 0.34);
const vec4 Red = vec4(1.0, 0.20, 0.15, 0.50);
const float Border = 3.0;           // pixels

// Distance to the nearest edge in pixels, below 0 outside.
float inside(vec4 box, vec2 pixel) {
    vec2 d = min(vPosition.xy - box.xy, box.zw - vPosition.xy) / pixel;
    return min(d.x, d.y);
}

void main() {
    vec3 across = dFdx(vPosition), up = dFdy(vPosition);
    vec2 pixel = max(abs(across.xy) + abs(up.xy), vec2(1e-5));
    // Walls and ceilings stay as they are.
    if (normalize(cross(across, up)).z < 0.2) discard;

    vec4 result = vec4(0);
    float d = uHasBox == 1 ? inside(uBox, pixel) : -1.0;
    if (uWater == 1) {
        if (d < 0.0 || d >= Border || normalize(cross(across, up)).z < 0.95) discard;
        color = vec4(1.0, 1.0, 1.0, 0.95);
        return;
    }
    if (d >= 0.0) {
        bool meant = true;
        result = Plain;
        if (uHasMap == 1) {
            vec2 count = vec2(textureSize(uColors, 0));
            vec2 at = (vPosition.yx - uMapAt.yx) / uMapAt.z;
            if (at.x >= 0.0 && at.y >= 0.0 && at.x < count.x && at.y < count.y) {
                // The floor above and the cellar below aren't meant.
                ivec2 base = ivec2(floor(at - 0.5));
                float off = 1e9;
                for (int i = 0; i < 4; ++i) {
                    ivec2 square = clamp(base + ivec2(i & 1, i >> 1), ivec2(0), ivec2(count) - 1);
                    off = min(off, abs(texelFetch(uHeights, square, 0).x - vPosition.z));
                }
                meant = off < 8.0 + 1.2 * uHeightStep;
                vec2 what = texture(uColors, at / count).xy;
                result = what.y > 0.5 ? Red : what.x > 0.5 ? Green : vec4(0);
            }
        }
        if (!meant) result = vec4(0);
        else if (d < Border) result = vec4(1.0, 1.0, 1.0, 0.95);
    }
    if (result.a == 0.0)
        for (int i = 0; i < uOtherCount; ++i) {
            float o = inside(uOthers[i], pixel);
            if (o < 0.0) continue;
            if (o < Border - 1.0) { result = vec4(0.62, 0.8, 1.0, 0.9); break; }
            result = vec4(Plain.rgb, 0.16);
        }
    if (result.a == 0.0) discard;
    color = result;
}
");
        }

        public void Draw(Matrix4x4 projView, IReadOnlyList<Model> zone, Box? box, GroundMap map, IReadOnlyList<Box> others)
        {
            var count = Math.Min(others.Count, MaxOthers);
            if (box == null && count == 0) return;
            if (box == null) map = null;
            if (map != null && !ReferenceEquals(map, _uploaded)) Upload(map);

            var lowest = box?.Min ?? others[0].Min;
            var highest = box?.Max ?? others[0].Max;
            var corners = new float[Math.Max(1, count) * 4];
            for (var i = 0; i < count; i++)
            {
                (corners[i * 4], corners[i * 4 + 1], corners[i * 4 + 2], corners[i * 4 + 3]) = (others[i].Min.X, others[i].Min.Y, others[i].Max.X, others[i].Max.Y);
                lowest = Vector2.Min(lowest, others[i].Min);
                highest = Vector2.Max(highest, others[i].Max);
            }

            _program.Use();
            _program.SetUniform("uProjectionViewMat", projView);
            _program.SetUniform("uHasBox", box == null ? 0 : 1);
            var b = box ?? default;
            GL.Uniform4(_program.GetUniform("uBox"), b.Min.X, b.Min.Y, b.Max.X, b.Max.Y);
            _program.SetUniform("uOtherCount", count);
            GL.Uniform4(_program.GetUniform("uOthers"), Math.Max(1, count), corners);
            _program.SetUniform("uHasMap", map == null ? 0 : 1);
            _program.SetUniform("uMapAt", map == null ? Vector3.One : new Vector3(map.Corner, map.Square));
            _program.SetUniform("uHeightStep", map?.HeightStep ?? 1f);
            _program.SetTexture("uColors", 0, _colors);
            _program.SetTexture("uHeights", 1, _heights);

            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(false);
            GL.Enable(EnableCap.CullFace);
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(-1f, -2f);
            // The ground, and then the edge of the box on water, which nothing can stand on.
            for (var water = 0; water <= (box == null ? 0 : 1); water++)
            {
                _program.SetUniform("uWater", water);
                foreach (var model in zone)
                    if (model.IsFixed && !model.IsFoliage)
                        foreach (var mesh in model.Meshes)
                            if (mesh.IsCollidable == (water == 0) && mesh.Max.X >= lowest.X && mesh.Max.Y >= lowest.Y && mesh.Min.X <= highest.X && mesh.Min.Y <= highest.Y)
                                mesh.DrawShape();
            }
            GL.Disable(EnableCap.PolygonOffsetFill);
            GL.Disable(EnableCap.CullFace);
            GL.DepthMask(true);
            GL.DepthFunc(DepthFunction.Less);
            GL.Disable(EnableCap.Blend);
            GL.ActiveTexture(TextureUnit.Texture0);
        }

        void Upload(GroundMap map)
        {
            if (_colors == 0) (_colors, _heights) = (NewTexture(All.Linear), NewTexture(All.Nearest));
            GL.BindTexture(TextureTarget.Texture2D, _colors);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, map.Columns, map.Rows, 0, PixelFormat.Rgba, PixelType.UnsignedByte, map.Colors);
            GL.BindTexture(TextureTarget.Texture2D, _heights);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R32f, map.Columns, map.Rows, 0, PixelFormat.Red, PixelType.Float, map.Heights);
            _uploaded = map;
        }

        static int NewTexture(All filter)
        {
            var id = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, id);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)filter);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)filter);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)All.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)All.ClampToEdge);
            return id;
        }
    }
}

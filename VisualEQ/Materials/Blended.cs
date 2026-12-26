using System.Numerics;
using VisualEQ.Engine;
using OpenTK.Graphics.OpenGL4;

namespace VisualEQ.Materials
{
    // Ghosts, wings, water and air elementals: the part of a character you can see through. Lit like the
    // other characters, from one side only: the client draws no back faces on them either, and an
    // added picture would count twice.
    public class BlendedMaterial : Material
    {
        public override bool Deferred => false;

        protected override string FragmentShader => @"
#version 410
precision highp float;
in vec2 vTexCoord;
out vec4 color;
uniform sampler2D uTex;
uniform float uOpacity;
void main() {
	color = vec4(texture(uTex, vTexCoord).rgb, uOpacity);
}
		";

        readonly Texture Texture;
        readonly bool Added;
        readonly float Opacity;

        // added: the picture is added to what is behind it, so black is invisible.
        public BlendedMaterial(Texture texture, bool added, float opacity)
        {
            Texture = texture;
            Added = added;
            Opacity = opacity;
        }

        public override void Use(Matrix4x4 projView, MaterialUse use)
        {
            var program = GetProgram(use);
            program.Use();
            program.SetUniform("uTex", 0);
            program.SetUniform("uOpacity", Opacity);
            program.SetUniform("uProjectionViewMat", projView);
            program.SetUniform("uModelMat", Matrix4x4.Identity);
            GL.ActiveTexture(TextureUnit.Texture0);
            Texture.Use();
            GL.Enable(EnableCap.CullFace);
            if (Added) GL.BlendFunc(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.One);
        }

        // Back to what EngineCore sets for the forward pass.
        public override void Done()
        {
            GL.Disable(EnableCap.CullFace);
            if (Added) GL.BlendFunc(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha);
        }

        public override string ToString() => $"Blended({Texture}, {(Added ? "added" : "mixed")}, {Opacity})";
    }
}

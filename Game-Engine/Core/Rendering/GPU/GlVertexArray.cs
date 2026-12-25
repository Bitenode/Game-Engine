using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Vertex-array helpers. Binding array 0 is illegal on the Xbox ANGLE context and the next draw can AV,
/// so <see cref="Unbind"/> leaves the last VAO bound there. Desktop still unbinds to keep compositor state clean.
/// </summary>
public static class GlVertexArray
{
    public static void Unbind(GL gl)
    {
#if !XBOX_UWP
        gl.BindVertexArray(0);
#endif
    }
}

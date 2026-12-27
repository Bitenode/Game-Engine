#nullable enable
using System;
using System.Runtime.CompilerServices;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// The planet clouds' value-noise lattice as a small tiling 3D texture. One filtered fetch replaces the eight
/// hashes the shader computed per noise sample. The cells use the same hash but repeat every 64 cells, so the cloud character matches while individual shapes can differ.
/// </summary>
internal static class CloudNoiseTexture
{
    public const int Size = 64;

    sealed class Holder { public uint Id; public GL Gl = null!; }

    static readonly ConditionalWeakTable<ResourceCache, Holder> s_textures = new();

    /// <summary>The lattice value at a cell, equal to <c>hash31</c> in the shader that used to compute it.</summary>
    public static float Lattice(int x, int y, int z)
    {
        float px = Fract(x * 0.1031f), py = Fract(y * 0.1030f), pz = Fract(z * 0.0973f);
        float d = px * (py + 33.33f) + py * (px + 33.33f) + pz * (pz + 33.33f);
        px += d; py += d; pz += d;
        return Fract((px + py) * pz);
    }

    static float Fract(float v) => v - MathF.Floor(v);

    /// <summary>Texels in upload order (x fastest). Texel i holds cell i, or i - Size for the upper half, so cells around the origin match.</summary>
    public static byte[] BuildTexels()
    {
        var data = new byte[Size * Size * Size];
        int at = 0;
        for (int z = 0; z < Size; z++)
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    data[at++] = (byte)MathF.Round(Lattice(Signed(x), Signed(y), Signed(z)) * 255f);
        return data;
    }

    static int Signed(int i) => i < Size / 2 ? i : i - Size;

    public static unsafe void Bind(GL gl, ResourceCache cache, TextureUnit unit)
    {
        gl.ActiveTexture(unit);
        if (s_textures.TryGetValue(cache, out var holder))
        {
            gl.BindTexture(TextureTarget.Texture3D, holder.Id);
            return;
        }
        uint id = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture3D, id);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = BuildTexels())
            gl.TexImage3D(TextureTarget.Texture3D, 0, InternalFormat.R8, Size, Size, Size, 0, PixelFormat.Red, PixelType.UnsignedByte, p);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.Repeat);
        gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMaxLevel, 0);
        s_textures.Add(cache, new Holder { Id = id, Gl = gl });
    }

    /// <summary>Delete the texture made for <paramref name="cache"/> (its context must be current).</summary>
    public static void ReleaseFor(ResourceCache cache)
    {
        if (!s_textures.TryGetValue(cache, out var holder)) return;
        s_textures.Remove(cache);
        try { holder.Gl.DeleteTexture(holder.Id); } catch { }
    }
}
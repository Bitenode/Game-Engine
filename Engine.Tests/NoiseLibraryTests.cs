using System;
using Game_Engine.Core.Noise;
using Xunit;

namespace Engine.Tests;

public sealed class NoiseLibraryTests
{
    [Fact]
    public void ValuePerlinWhite_AreDeterministicAndInRange()
    {
        var value = new ValueNoise(17);
        var perlin = new PerlinNoise(17);
        var white = new WhiteNoise(17);

        float v = value.Noise3D(1.25f, -3.5f, 8.1f);
        float p = perlin.Noise3D(1.25f, -3.5f, 8.1f);
        float w = white.Sample3D(1.25f, -3.5f, 8.1f);

        Assert.Equal(v, new ValueNoise(17).Noise3D(1.25f, -3.5f, 8.1f));
        Assert.Equal(p, new PerlinNoise(17).Noise3D(1.25f, -3.5f, 8.1f));
        Assert.Equal(w, new WhiteNoise(17).Sample3D(1.25f, -3.5f, 8.1f));
        Assert.NotEqual(v, new ValueNoise(18).Noise3D(1.25f, -3.5f, 8.1f));

        Assert.InRange(v, -1.01f, 1.01f);
        Assert.InRange(p, -1.25f, 1.25f);
        Assert.InRange(w, -1f, 1f);
        Assert.InRange(white.Sample01_2D(-0.2f, 4.8f), 0f, 1f);
    }

    [Fact]
    public void WhiteNoise_IsConstantInsideACell()
    {
        var white = new WhiteNoise(3);
        Assert.Equal(white.Sample2D(2.01f, 5.9f), white.Sample2D(2.99f, 5.01f));
        Assert.NotEqual(white.Sample2D(2.01f, 5.9f), white.Sample2D(3.01f, 5.9f));
    }

    [Fact]
    public void PeriodicNoise_RepeatsAcrossThePeriod()
    {
        var noise = new PeriodicNoise(9);
        float a = noise.Noise2D(0.35f, 1.7f, 8, 8);
        float b = noise.Noise2D(8.35f, 9.7f, 8, 8);
        Assert.Equal(a, b, 5);
        Assert.Equal(
            noise.Noise3D(0.2f, 0.4f, 0.6f, 4, 5, 6),
            noise.Noise3D(4.2f, 5.4f, 6.6f, 4, 5, 6),
            5);
    }

    [Fact]
    public void CurlNoise_IsDeterministicAndFinite()
    {
        var curl = new CurlNoise(11);
        var a = curl.Sample2D(0.4f, 1.1f);
        var b = new CurlNoise(11).Sample2D(0.4f, 1.1f);
        Assert.Equal(a, b);
        Assert.True(float.IsFinite(a.X) && float.IsFinite(a.Y));

        var c = curl.Sample3D(0.4f, 1.1f, -2.2f);
        Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z));
        Assert.True((c.X * c.X + c.Y * c.Y + c.Z * c.Z) > 0f);
    }

    [Fact]
    public void NoiseHash_UnitAndSignedStayInRange()
    {
        uint h = NoiseHash.Hash3(4, -7, 12, 99);
        Assert.Equal(h, NoiseHash.Hash3(4, -7, 12, 99));
        Assert.InRange(NoiseHash.ToUnitFloat(h), 0f, 1f);
        Assert.InRange(NoiseHash.ToSignedFloat(h), -1f, 1f);
    }
}

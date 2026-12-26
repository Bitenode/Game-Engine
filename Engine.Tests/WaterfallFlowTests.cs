using Game_Engine.Core.Planet;
using System.Numerics;
using Xunit;

namespace Engine.Tests;

public sealed class WaterfallFlowTests
{
    const float Radius = 1000f;

    [Fact]
    public void Fall_ContinuesPastALedgeAndStreamWaterToTheFoot()
    {
        // A cliff with a short shelf half-way down. Stream water sits on the shelf,
        // which used to end the fall before the water reached the foot.
        float Crust(Vector3 dir)
        {
            float along = Along(dir);
            return Radius + CliffHeight(along);
        }

        float Water(Vector3 dir, float crust, bool afterFall)
        {
            if (!afterFall)
                return 0f;
            float along = Along(dir);
            // Highland stream water on the shelf and again on the gentle foot.
            if (along is > 46f and < 58f || along > 104f)
                return crust + 0.8f;
            return 0f;
        }

        var start = DirAt(8f);
        var settings = new PlanetWaterfallGeometry.Settings
        {
            SeaRadius = 0f,
            MaxLength = 240f,
            DryTail = 26f,
            MaxTail = 60f
        };
        // Short tail limits used to cut the sheet on the shelf. The face itself
        // still has to be followed to the foot before those limits apply.
        var path = PlanetWaterfallGeometry.Trace(Crust, Water, start, settings);
        Assert.NotNull(path);
        Assert.True(path!.HasFall(settings), $"drop {path.FallDrop:F1} peak {path.PeakSlope:F2}");

        float endAlong = Along(path.Nodes[^1].Dir);
        float endHeight = path.Nodes[^1].Radius - Radius;
        Assert.True(endAlong > 100f, $"fall stopped at {endAlong:F1} m along the slope");
        Assert.True(endHeight < 12f, $"fall stopped {endHeight:F1} m above the foot");
        Assert.Equal(PlanetWaterfallGeometry.EndKind.Water, path.End);
        Assert.True(path.TotalDrop > 70f, $"total drop was {path.TotalDrop:F1} m");
    }

    [Fact]
    public void Outlet_KeepsRunningDownhillAfterTheFall()
    {
        float Crust(Vector3 dir) => Radius + CliffHeight(Along(dir));

        var settings = new PlanetWaterfallGeometry.Settings { SeaRadius = 0f };
        var path = PlanetWaterfallGeometry.Trace(Crust, water: null, DirAt(8f), settings);
        Assert.NotNull(path);

        float endAlong = Along(path!.Nodes[^1].Dir);
        // The slope keeps falling past the cliff foot. The outlet should follow it
        // instead of soaking away a short way below the plunge.
        Assert.True(endAlong > 115f, $"outlet stopped at {endAlong:F1} m");
        for (int i = 1; i < path.Nodes.Count; i++)
        {
            float rise = path.Nodes[i].Radius - path.Nodes[i - 1].Radius;
            Assert.True(rise < 0.35f, $"outlet climbed {rise:F2} m at node {i}");
        }
    }

    [Fact]
    public void HighlandChannel_StaysWhenItDescendsAcrossSmallRelief()
    {
        // A channel that runs with the slope and loses height stays.
        // One that rounds the drop and climbs is rejected even if the far end is lower.
        var downhill = new Vector3(0f, 0f, -1f);
        Assert.True(PlanetWaterSampler.ChannelRunsDownhill(new Vector3(0.1f, 0f, -1f), downhill, 0.28f));
        Assert.False(PlanetWaterSampler.ChannelRunsDownhill(new Vector3(1f, 0f, 0.15f), downhill, 0.28f));
        Assert.True(PlanetWaterSampler.ChannelDescends(40f, 34f, 0.28f, 18f));
        Assert.False(PlanetWaterSampler.ChannelDescends(40f, 39.9f, 0.28f, 18f));
        Assert.False(PlanetWaterSampler.ChannelDescends(40f, 43f, 0.28f, 18f));
    }

    static float CliffHeight(float along)
    {
        if (along < 20f)
            return 90f - along * 0.05f;
        if (along < 48f)
            return 89f - (along - 20f) * 2.2f; // steep face
        if (along < 56f)
            return 27.4f - (along - 48f) * 0.08f; // shelf
        if (along < 100f)
            return 26.8f - (along - 56f) * 0.45f; // still descending
        return 7f - (along - 100f) * 0.04f;
    }

    static float Along(Vector3 dir)
    {
        dir = Vector3.Normalize(dir);
        return MathF.Atan2(dir.X, dir.Y) * Radius;
    }

    static Vector3 DirAt(float along)
    {
        float a = along / Radius;
        return Vector3.Normalize(new Vector3(MathF.Sin(a), MathF.Cos(a), 0f));
    }
}

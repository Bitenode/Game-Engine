using Game_Engine.Core.Rendering;
using Game_Engine.Core.Rendering.GPU;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class XboxRenderingTests
{
    [Theory]
    [InlineData(1920, 1080, 1f)]
    [InlineData(1280, 720, 1f)]
    [InlineData(2560, 1440, 0.75f)]
    [InlineData(3840, 2160, 0.5f)]
    [InlineData(3840, 1080, 0.5f)]
    public void InternalRenderScale_CapsAt1080pWhenPanelIsLarger(int panelW, int panelH, float expected)
    {
        Assert.Equal(expected, XboxRenderingRuntime.InternalRenderScale(panelW, panelH), 3);
    }

    [Fact]
    public void ClampLocalShadowBudget_LimitsAtlasSpotsAndDropsPointShadows()
    {
        var q = ProjectQualitySettings.CreatePreset(QualityLevel.High);
        q.ShadowResolutionCap = 2048;
        q.MaxShadowedSpotLights = 4;
        q.MaxShadowedPointLights = 2;
        var raw = LocalShadowPlanner.ResolveBudget(q, limitedUniforms: true);
        Assert.True(raw.AtlasSize > 1024);

        var xbox = XboxRenderingRuntime.ClampLocalShadowBudget(raw);
        Assert.True(xbox.Enabled);
        Assert.InRange(xbox.AtlasSize, ShadowAtlasPacker.CellsPerSide, 1024);
        Assert.Equal(1, xbox.MaxSpot);
        Assert.Equal(0, xbox.MaxPoint);
    }

    [Fact]
    public void XboxPlatformDefaults_WriteGrassAndFogOverlayMotion()
    {
        var xbox = ProjectQualitySettings.CreatePlatformDefaults(QualityPlatform.Xbox);
        Assert.True(xbox.TaaOnPlanets && xbox.TaaForwardPath);
        Assert.True(xbox.MotionVectorOverlays);
        Assert.True(xbox.AllowVolumetricFog && xbox.AllowTaa);
    }

    [Fact]
    public void OverlayMotionWanted_FollowsQualityFlagOnDesktop()
    {
        var prev = ProjectQualitySettings.Current;
        try
        {
            var q = ProjectQualitySettings.CreatePreset(QualityLevel.Medium);
            q.MotionVectorOverlays = false;
            ProjectQualitySettings.SetCurrent(q);
            Assert.False(GameRenderPipeline.OverlayMotionWanted);
            q.MotionVectorOverlays = true;
            ProjectQualitySettings.SetCurrent(q);
            Assert.True(GameRenderPipeline.OverlayMotionWanted);
        }
        finally
        {
            ProjectQualitySettings.SetCurrent(prev);
        }
    }

    [Fact]
    public void ClampLocalShadowBudget_LeavesDisabledBudgetAlone()
    {
        var none = XboxRenderingRuntime.ClampLocalShadowBudget(default);
        Assert.False(none.Enabled);
    }

    [Theory]
    [InlineData(960, 540, 0.6f, 1f)]
    [InlineData(1280, 720, 0.6f, 1f)]
    [InlineData(1920, 1080, 0.6f, 720f / 1080f)]
    [InlineData(3840, 2160, 0.6f, 0.6f)]
    public void DynamicResolutionMinScale_KeepsLowPanelsAtInternalCap(int panelW, int panelH, float authored, float expected)
    {
        Assert.Equal(expected, XboxRenderingRuntime.DynamicResolutionMinScale(panelW, panelH, authored), 3);
    }

    [Fact]
    public void ApplyDynamicResolutionPolicy_OverridesProjectFloorAndSixtyHertzBudget()
    {
        float min = 0.6f, max = 1f, budget = 1000f / 60f;
        XboxRenderingRuntime.ApplyDynamicResolutionPolicy(960, 540, ref min, ref max, ref budget);
        Assert.Equal(1f, min, 3);
        Assert.Equal(1f, max, 3);
        Assert.Equal(XboxRenderingRuntime.DynamicResolutionBudgetFloorMs, budget, 3);

        min = 0.6f; max = 1f; budget = 40f;
        XboxRenderingRuntime.ApplyDynamicResolutionPolicy(1920, 1080, ref min, ref max, ref budget);
        Assert.Equal(720f / 1080f, min, 3);
        Assert.Equal(1f, max, 3);
        Assert.Equal(40f, budget, 3);
    }

    [Fact]
    public void DynamicResolutionBudgetMs_RaisesSixtyHertzToThirty()
    {
        Assert.Equal(1000f / 30f, XboxRenderingRuntime.DynamicResolutionBudgetMs(1000f / 60f), 3);
        Assert.Equal(1000f / 30f, XboxRenderingRuntime.DynamicResolutionBudgetMs(0f), 3);
        Assert.Equal(40f, XboxRenderingRuntime.DynamicResolutionBudgetMs(40f), 3);
    }

    [Theory]
    [InlineData(1000f, 1000f, 220f, true)]
    [InlineData(1100f, 1000f, 220f, true)]
    [InlineData(1220f, 1000f, 220f, true)]
    [InlineData(1100f, 1000f, 50f, false)]
    [InlineData(5000f, 1000f, 220f, false)]
    public void CameraInsidePlanetSkyShell_TreatsSurfaceAsInside(
        float camDist, float groundRadius, float shellHeight, bool expected)
    {
        Assert.Equal(expected, XboxRenderingRuntime.CameraInsidePlanetSkyShell(camDist, groundRadius, shellHeight));
    }

    [Fact]
    public void PlanetSkyShellDrawBothSides_StaysOffOutsideXboxPlayerBuild()
    {
        Assert.False(XboxRenderingRuntime.PlanetSkyShellDrawBothSides(cameraInsideShell: true));
        Assert.False(XboxRenderingRuntime.PlanetSkyShellDrawBothSides(cameraInsideShell: false));
    }
}

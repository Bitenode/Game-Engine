namespace Game_Engine.Core.Component
{
    /// <summary>
    /// How <see cref="Terrain"/> / <see cref="PlanetTerrain"/> surfaces are drawn while the deferred renderer is active.
    /// <see cref="Auto"/> writes the G-buffer in the Linear color space and keeps the legacy forward look in Gamma.
    /// </summary>
    public enum TerrainRenderPath
    {
        Auto,
        /// <summary>Lit by the terrain shader after deferred lighting (no SSAO, SSR or deferred local lights).</summary>
        Forward,
        /// <summary>Written to the G-buffer and lit by the deferred lighting pass.</summary>
        Deferred
    }

    public static class TerrainRenderPaths
    {
        /// <summary>
        /// Path actually used for a surface. <paramref name="deferredAvailable"/> is false when the frame is not
        /// rendered deferred or the terrain G-buffer shader is unavailable; the result is then always Forward.
        /// </summary>
        public static TerrainRenderPath Resolve(TerrainRenderPath requested, bool linearColorSpace, bool deferredAvailable)
        {
            if (!deferredAvailable) return TerrainRenderPath.Forward;
            return requested switch
            {
                TerrainRenderPath.Forward => TerrainRenderPath.Forward,
                TerrainRenderPath.Deferred => TerrainRenderPath.Deferred,
                _ => linearColorSpace ? TerrainRenderPath.Deferred : TerrainRenderPath.Forward,
            };
        }

        /// <summary><see cref="Resolve"/> against the active project color space.</summary>
        public static bool DrawsDeferred(TerrainRenderPath requested, bool deferredAvailable)
            => Resolve(requested, Rendering.ProjectQualitySettings.LinearActive, deferredAvailable) == TerrainRenderPath.Deferred;

        /// <summary>
        /// Planet crust: Auto prefers the G-buffer while deferred is active. Xbox treats Auto as Deferred
        /// even in Gamma so SSAO/SSR/TAA see the crust; desktop Gamma Auto stays forward.
        /// </summary>
        public static bool PlanetDrawsDeferred(TerrainRenderPath requested, bool deferredAvailable)
        {
            bool linear = Rendering.ProjectQualitySettings.LinearActive;
#if XBOX_UWP
            if (deferredAvailable && requested != TerrainRenderPath.Forward)
                linear = true;
#endif
            return Resolve(requested, linear, deferredAvailable) == TerrainRenderPath.Deferred;
        }
    }
}

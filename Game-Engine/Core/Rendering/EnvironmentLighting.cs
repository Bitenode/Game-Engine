#nullable enable
using System;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Game_Engine.Core.Component;
using Game_Engine.Core.Rendering.GPU;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Image-based environment lighting: GGX-prefiltered cubemaps (reflection probes and the automatic sky probe),
/// L2 SH diffuse ambient bound to <c>Common/AmbientSH.glsl</c>, and the sky probe used for reflections where no
/// <see cref="ReflectionProbe"/> is captured. Everything is opt-in through Linear color space (Auto settings) or
/// explicit <see cref="Skybox.EnvironmentLighting"/> / <see cref="ReflectionProbe.Filtering"/> choices.
/// </summary>
public static class EnvironmentLighting
{
    public const string FilterFragPath = "PostProcess/IblFilter.frag.glsl";

    /// <summary>RGBM range of the SH readback target (linear radiance above this is clipped).</summary>
    public const float RgbmRange = 64f;
    public const int ShWidth = 32, ShHeight = 16;

    /// <summary>The GGX chain stops at 4×4 faces so the roughest level is still filtered across faces.</summary>
    public const int MinFilteredFaceLog2 = 2;

    const EnableCap TextureCubeMapSeamless = (EnableCap)0x884F;

    // ── Pure helpers (unit tested) ──

    /// <summary>Last mip level of a GGX chain for <paramref name="faceSize"/>.</summary>
    public static int GgxMaxMip(int faceSize)
        => Math.Max(0, (int)MathF.Floor(MathF.Log2(Math.Max(1, faceSize))) - MinFilteredFaceLog2);

    /// <summary>URP's perceptual roughness → mip remap: r(1.7 − 0.7r) · maxMip. Mirrors <c>EnvRoughnessToLod</c>.</summary>
    public static float RoughnessToMip(float roughness, int maxMip)
    {
        float r = Math.Clamp(roughness, 0f, 1f);
        return r * (1.7f - 0.7f * r) * Math.Max(0, maxMip);
    }

    /// <summary>Inverse of <see cref="RoughnessToMip"/>: roughness stored at <paramref name="level"/>.</summary>
    public static float MipToRoughness(int level, int maxMip)
    {
        if (maxMip <= 0) return 0f;
        float t = Math.Clamp(level / (float)maxMip, 0f, 1f);
        return Math.Clamp((1.7f - MathF.Sqrt(MathF.Max(0f, 2.89f - 2.8f * t))) / 1.4f, 0f, 1f);
    }

    /// <summary>Van der Corput radical inverse in base 2. Mirrors <c>RadicalInverseVdC</c> in <c>IblFilter.frag</c>.</summary>
    public static float RadicalInverse(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10f;
    }

    public static SN.Vector2 Hammersley(int i, int n) => new(i / (float)n, RadicalInverse((uint)i));

    /// <summary>GGX half vector in tangent space (z = normal) for alpha = roughness². Mirrors <c>ImportanceSampleGGX</c>.</summary>
    public static SN.Vector3 ImportanceSampleGgx(SN.Vector2 xi, float alpha)
    {
        float a2 = alpha * alpha;
        float phi = 2f * MathF.PI * xi.X;
        float cosTheta = MathF.Sqrt((1f - xi.Y) / (1f + (a2 - 1f) * xi.Y));
        float sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
        return new SN.Vector3(MathF.Cos(phi) * sinTheta, MathF.Sin(phi) * sinTheta, cosTheta);
    }

    /// <summary>Decode an RGBM texel written by <c>IblFilter.frag</c> (mode 1).</summary>
    public static SN.Vector3 DecodeRgbm(byte r, byte g, byte b, byte m, float range)
    {
        float s = m / 255f * range / 255f;
        return new SN.Vector3(r * s, g * s, b * s);
    }

    /// <summary>Irradiance/π SH9 from an RGBM equirect readback (row 0 = zenith).</summary>
    public static SH9 ProjectRgbmEquirect(ReadOnlySpan<byte> rgba, int width, int height, float range)
    {
        var rgb = new float[width * height * 3];
        for (int i = 0; i < width * height; i++)
        {
            var c = DecodeRgbm(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3], range);
            rgb[i * 3] = c.X;
            rgb[i * 3 + 1] = c.Y;
            rgb[i * 3 + 2] = c.Z;
        }
        return SH9.ProjectEquirect(rgb, width, height).ToIrradianceOverPi();
    }

    /// <summary>Sky probe + SH ambient active for the active skybox in the current color space.</summary>
    public static bool AmbientEnabled => Skybox.SkyProbeEnabled(Skybox.Active, ProjectQualitySettings.LinearActive);

    // ── Per-context GPU state ──

    sealed class ContextState
    {
        public GPUTexture? Scratch;
        public int ScratchSize;
        public bool ScratchHdr;
        public uint Fbo;
        public GPUTexture? ShTarget;
        public uint ShFbo;
        public byte[] ShPixels = new byte[ShWidth * ShHeight * 4];
        public bool SeamlessDone;

        public GPUTexture? SkyCube;
        public int SkyMaxMip;
        public bool SkyHdrUnsupported;
        public SH9 SkySH;
        public bool SkyValid;
        public long SkyHash;
        public int FramesSinceSkyCapture = int.MaxValue / 2;
    }

    static readonly ConditionalWeakTable<GL, ContextState> s_states = new();

    static ShaderProgram? FilterShader(GL gl)
    {
        if (!ShaderLibrary.TryGet(gl, out var lib) || lib == null) return null;
        return lib.GetBuiltin(ShaderSources.Paths.FullscreenVert, FilterFragPath, throwOnInitialError: false);
    }

    static bool IsES(GL gl) => GlobalUniforms.ForContext(gl).IsES;

    /// <summary>Desktop GL filters cubemaps across faces only with <c>GL_TEXTURE_CUBE_MAP_SEAMLESS</c> (always on in GLES 3.0).</summary>
    public static void EnsureSeamless(GL gl)
    {
        var st = s_states.GetOrCreateValue(gl);
        if (st.SeamlessDone) return;
        st.SeamlessDone = true;
        if (!IsES(gl)) gl.Enable(TextureCubeMapSeamless);
    }

    /// <summary>Capture-size scratch cubemap (same format as the destination) the scene/sky is rendered into before filtering.</summary>
    public static GPUTexture GetScratchCube(GL gl, int size, bool hdr)
    {
        var st = s_states.GetOrCreateValue(gl);
        if (st.Scratch == null || st.ScratchSize != size || st.ScratchHdr != hdr)
        {
            st.Scratch?.Dispose();
            st.Scratch = new GPUTexture(gl);
            if (hdr) st.Scratch.CreateCubemapRgba16f(size);
            else st.Scratch.CreateCubemapRgba8(size);
            st.ScratchSize = size;
            st.ScratchHdr = hdr;
        }
        return st.Scratch;
    }

    /// <summary>True when the IBL filter shader is available on <paramref name="gl"/>.</summary>
    public static bool FilterAvailable(GL gl) => FilterShader(gl) != null;

    /// <summary>
    /// GGX-prefilter <paramref name="source"/> (level 0 rendered, any size) into every level 0..<paramref name="maxMip"/>
    /// of <paramref name="target"/> and project its SH. Changes the framebuffer, viewport and program; callers restore.
    /// </summary>
    public static bool FilterInto(GL gl, FullscreenQuad quad, GPUTexture source, GPUTexture target, out int maxMip, out SH9 sh)
    {
        maxMip = 0;
        sh = default;
        var shader = FilterShader(gl);
        if (shader == null) return false;
        var st = s_states.GetOrCreateValue(gl);
        EnsureSeamless(gl);

        int srcSize = Math.Max(1, source.Width);
        int srcMaxLod = (int)MathF.Floor(MathF.Log2(srcSize));
        gl.BindTexture(TextureTarget.TextureCubeMap, source.Handle);
        gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMaxLevel, 1000);
        gl.GenerateMipmap(TextureTarget.TextureCubeMap);

        int size = Math.Max(1, target.Width);
        maxMip = GgxMaxMip(size);
        gl.BindTexture(TextureTarget.TextureCubeMap, target.Handle);
        gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureBaseLevel, 0);
        gl.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMaxLevel, maxMip);
        gl.BindTexture(TextureTarget.TextureCubeMap, 0);

        if (st.Fbo == 0) st.Fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, st.Fbo);
        unsafe
        {
            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            gl.DrawBuffers(1, &color0);
        }
        var saved = FilterState.Begin(gl);

        shader.Use();
        source.BindCubemap(TextureUnit.Texture0);
        shader.SetTexture("uSource", 0);
        shader.SetInt("uMode", 0);
        shader.SetFloat("uSourceSize", srcSize);
        shader.SetFloat("uSourceMaxLod", srcMaxLod);

        bool ok = true;
        for (int level = 0; level <= maxMip && ok; level++)
        {
            int faceSize = Math.Max(1, size >> level);
            gl.Viewport(0, 0, (uint)faceSize, (uint)faceSize);
            shader.SetVector2("uTargetSize", faceSize, faceSize);
            shader.SetFloat("uRoughness", MipToRoughness(level, maxMip));
            for (int face = 0; face < 6; face++)
            {
                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.TextureCubeMapPositiveX + face, target.Handle, level);
                if (level == 0 && face == 0 && gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
                {
                    ok = false;
                    break;
                }
                shader.SetInt("uFace", face);
                quad.Draw();
            }
        }
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.TextureCubeMapPositiveX, 0, 0);

        if (ok) ok = ProjectSH(gl, quad, shader, st, source, srcSize, srcMaxLod, out sh);

        saved.End(gl);
        return ok;
    }

    readonly struct FilterState
    {
        readonly bool _depth, _blend, _cull;

        FilterState(bool depth, bool blend, bool cull)
        {
            _depth = depth;
            _blend = blend;
            _cull = cull;
        }

        public static FilterState Begin(GL gl)
        {
            var s = new FilterState(gl.IsEnabled(EnableCap.DepthTest), gl.IsEnabled(EnableCap.Blend), gl.IsEnabled(EnableCap.CullFace));
            gl.Disable(EnableCap.DepthTest);
            gl.Disable(EnableCap.Blend);
            gl.Disable(EnableCap.CullFace);
            gl.DepthMask(false);
            gl.ColorMask(true, true, true, true);
            return s;
        }

        public void End(GL gl)
        {
            gl.DepthMask(true);
            if (_depth) gl.Enable(EnableCap.DepthTest);
            if (_blend) gl.Enable(EnableCap.Blend);
            if (_cull) gl.Enable(EnableCap.CullFace);
        }
    }

    /// <summary>SH of a cubemap with a full mip chain (used for box-filtered probes). Callers restore framebuffer state.</summary>
    public static bool ComputeSH(GL gl, FullscreenQuad quad, GPUTexture cube, out SH9 sh)
    {
        sh = default;
        var shader = FilterShader(gl);
        if (shader == null) return false;
        var st = s_states.GetOrCreateValue(gl);
        int srcSize = Math.Max(1, cube.Width);
        EnsureSeamless(gl);
        var saved = FilterState.Begin(gl);
        shader.Use();
        cube.BindCubemap(TextureUnit.Texture0);
        shader.SetTexture("uSource", 0);
        bool ok = ProjectSH(gl, quad, shader, st, cube, srcSize, (int)MathF.Floor(MathF.Log2(srcSize)), out sh);
        saved.End(gl);
        return ok;
    }

    static unsafe bool ProjectSH(GL gl, FullscreenQuad quad, ShaderProgram shader, ContextState st,
        GPUTexture source, int srcSize, int srcMaxLod, out SH9 sh)
    {
        sh = default;
        if (st.ShTarget == null)
        {
            st.ShTarget = new GPUTexture(gl);
            st.ShTarget.CreateColor(ShWidth, ShHeight);
            st.ShFbo = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, st.ShFbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, st.ShTarget.Handle, 0);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, st.ShFbo);
        DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
        gl.DrawBuffers(1, &color0);
        if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete) return false;

        gl.Viewport(0, 0, ShWidth, ShHeight);
        shader.Use();
        source.BindCubemap(TextureUnit.Texture0);
        shader.SetInt("uMode", 1);
        shader.SetFloat("uSourceSize", srcSize);
        shader.SetFloat("uSourceMaxLod", srcMaxLod);
        shader.SetVector2("uTargetSize", ShWidth, ShHeight);
        shader.SetFloat("uRgbmRange", RgbmRange);
        quad.Draw();

        gl.ReadBuffer(ReadBufferMode.ColorAttachment0);
        gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* p = st.ShPixels)
            gl.ReadPixels(0, 0, ShWidth, ShHeight, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        sh = ProjectRgbmEquirect(st.ShPixels, ShWidth, ShHeight, RgbmRange);
        return sh.IsFinite();
    }

    // ── Sky probe ──

    /// <summary>Face size of the automatic sky probe.</summary>
    public static int SkyProbeSize(bool isES) => isES ? 64 : 128;

    /// <summary>Frames a changed sky waits before it is re-captured (animated skies don't refilter every frame).</summary>
    public const int SkyRecaptureInterval = 20;

    /// <summary>
    /// Re-capture the sky probe when the sky changed (and sky-probe lighting is enabled). Renders the sky into a cubemap,
    /// GGX-filters it and projects the SH ambient. Restores framebuffer, viewport and the <c>FrameGlobals</c> UBO.
    /// </summary>
    public static unsafe void UpdateSkyProbe(GL gl, ViewRenderResources res, Color skyTop, Color skyBot, SN.Vector3? sunDir,
        Texture2D? skyTex, float skyMix, float skyYaw, SN.Vector3? planetSkyUp)
    {
        if (res.Sky == null || res.FsQuad == null || res.Cache == null) return;
        if (!AmbientEnabled) return;
        var st = s_states.GetOrCreateValue(gl);
        st.FramesSinceSkyCapture++;

        long hash = SkyHash(gl, skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
        if (st.SkyValid && hash == st.SkyHash) return;
        if (st.SkyValid && st.FramesSinceSkyCapture < SkyRecaptureInterval) return;
        if (!FilterAvailable(gl)) return;

        bool isES = IsES(gl);
        int size = SkyProbeSize(isES);
        bool hdr = !st.SkyHdrUnsupported;

        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prevFb);
        Span<int> prevViewport = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, prevViewport);
        var globals = GlobalUniforms.ForContext(gl);
        var savedFrame = globals.FrameData;

        try
        {
            if (st.SkyCube == null || st.SkyCube.Width != size)
                st.SkyCube = AllocCube(gl, st.SkyCube, size, hdr);

            var scratch = GetScratchCube(gl, size, hdr);
            if (st.Fbo == 0) st.Fbo = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, st.Fbo);
            DrawBufferMode color0 = DrawBufferMode.ColorAttachment0;
            gl.DrawBuffers(1, &color0);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.TextureCubeMapPositiveX, scratch.Handle, 0);
            if (hdr && gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
            {
                st.SkyHdrUnsupported = true;
                hdr = false;
                st.SkyCube = AllocCube(gl, st.SkyCube, size, hdr);
                scratch = GetScratchCube(gl, size, hdr);
            }

            var faceProj = SN.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * 0.5f, 1f, 0.1f, 10f);
            gl.Viewport(0, 0, (uint)size, (uint)size);
            for (int face = 0; face < 6; face++)
            {
                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.TextureCubeMapPositiveX + face, scratch.Handle, 0);
                var faceView = SN.Matrix4x4.CreateLookAt(SN.Vector3.Zero, CubeFaceDirs[face], CubeFaceUps[face]);
                Sky.RenderGPU(gl, res.Sky, res.FsQuad, res.Cache, faceView, faceProj,
                    skyTop, skyBot, sunDir, skyTex, skyMix, skyYaw, planetSkyUp);
            }

            if (FilterInto(gl, res.FsQuad, scratch, st.SkyCube, out int maxMip, out var sh))
            {
                st.SkyMaxMip = maxMip;
                st.SkySH = sh;
                st.SkyValid = true;
            }
            st.SkyHash = hash;
            st.FramesSinceSkyCapture = 0;
        }
        finally
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFb);
            GPUFramebuffer.DrawColorTo(gl, (uint)prevFb);
            gl.Viewport(prevViewport[0], prevViewport[1], (uint)Math.Max(1, prevViewport[2]), (uint)Math.Max(1, prevViewport[3]));
            globals.RestoreFrame(in savedFrame);
        }
    }

    static GPUTexture AllocCube(GL gl, GPUTexture? old, int size, bool hdr)
    {
        old?.Dispose();
        var t = new GPUTexture(gl);
        if (hdr) t.CreateCubemapRgba16f(size);
        else t.CreateCubemapRgba8(size);
        return t;
    }

    /// <summary>GL cubemap face view directions and up vectors (+X, −X, +Y, −Y, +Z, −Z), as used by probe capture.</summary>
    public static readonly SN.Vector3[] CubeFaceDirs =
    {
        SN.Vector3.UnitX, -SN.Vector3.UnitX, SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ,
    };

    public static readonly SN.Vector3[] CubeFaceUps =
    {
        -SN.Vector3.UnitY, -SN.Vector3.UnitY, SN.Vector3.UnitZ, -SN.Vector3.UnitZ, -SN.Vector3.UnitY, -SN.Vector3.UnitY,
    };

    static long SkyHash(GL gl, Color top, Color bot, SN.Vector3? sunDir, Texture2D? tex, float mix, float yaw, SN.Vector3? planetUp)
    {
        var hc = new HashCode();
        hc.Add(top);
        hc.Add(bot);
        hc.Add(sunDir.HasValue ? Quantize(sunDir.Value) : default);
        hc.Add(tex != null ? RuntimeHelpers.GetHashCode(tex) : 0);
        hc.Add(MathF.Round(mix * 1000f));
        hc.Add(MathF.Round(yaw * 10f));
        hc.Add(planetUp.HasValue ? Quantize(planetUp.Value) : default);
        hc.Add(ProjectQualitySettings.LinearActive);
        var sb = Skybox.Active;
        if (sb != null)
        {
            hc.Add(sb.Mode);
            hc.Add(sb.HdriPath);
            hc.Add(sb.HdriExposure);
            hc.Add(Sky.HdriVersion(gl));
            if (sb.Mode == SkyMode.Physical)
            {
                hc.Add(sb.SunIntensity);
                hc.Add(sb.SunSize);
                hc.Add(sb.RayleighScale);
                hc.Add(sb.MieScale);
                hc.Add(sb.MieAnisotropy);
                hc.Add(sb.GroundColor);
                hc.Add(Quantize(Sky.PhysicalSunDirection(sunDir)));
            }
        }
        return hc.ToHashCode();
    }

    static SN.Vector3 Quantize(SN.Vector3 v) => new(MathF.Round(v.X * 512f), MathF.Round(v.Y * 512f), MathF.Round(v.Z * 512f));

    /// <summary>The automatic sky probe on <paramref name="gl"/>, when sky-probe lighting is enabled and captured.</summary>
    public static bool TryGetSkyProbe(GL gl, out GPUTexture? cube, out int maxMip, out float intensity)
    {
        cube = null;
        maxMip = 0;
        intensity = 0f;
        if (!AmbientEnabled || !s_states.TryGetValue(gl, out var st) || !st.SkyValid || st.SkyCube == null) return false;
        cube = st.SkyCube;
        maxMip = st.SkyMaxMip;
        intensity = Math.Clamp(Skybox.Active?.ReflectionIntensity ?? 1f, 0f, 3f);
        return intensity > 0.001f;
    }

    // ── Ambient binding ──

    [ThreadStatic] static SN.Vector4[]? s_shScratch;

    /// <summary>
    /// Set <c>uAmbientSH</c> / <c>uHasAmbientSH</c> on <paramref name="shader"/> for a draw near <paramref name="worldPos"/>:
    /// captured reflection-probe SH (blended like the specular probes) faded to the sky-probe SH outside probe boxes.
    /// <c>uHasAmbientSH</c> is 0 when the legacy hemisphere ambient is in effect (Gamma projects by default).
    /// </summary>
    public static void BindAmbient(GL gl, ShaderProgram shader, SN.Vector3 worldPos, bool allowProbes = true)
    {
        if (shader.GetUniformLocation("uHasAmbientSH") < 0) return;
        if (!TryResolveAmbient(gl, worldPos, allowProbes, out var sh))
        {
            shader.SetInt("uHasAmbientSH", 0);
            return;
        }
        float scale = Math.Clamp(Skybox.Active?.AmbientIntensity ?? 1f, 0f, 16f);
        var arr = s_shScratch ??= new SN.Vector4[SH9.Count];
        sh.Scaled(scale).CopyTo(arr);
        shader.SetVector4Array("uAmbientSH", arr);
        shader.SetInt("uHasAmbientSH", 1);
    }

    /// <summary>Ambient SH at <paramref name="worldPos"/>, or false when the legacy ambient applies.</summary>
    public static bool TryResolveAmbient(GL gl, SN.Vector3 worldPos, bool allowProbes, out SH9 sh)
    {
        sh = default;
        if (!AmbientEnabled) return false;
        bool hasSky = s_states.TryGetValue(gl, out var st) && st.SkyValid;
        var skySH = hasSky ? st!.SkySH : default;

        if (allowProbes)
        {
            var p0 = ReflectionProbe.GetBestTwoForPosition(worldPos, gl, out var p1);
            var s0 = p0?.GetState(gl);
            if (p0 != null && s0 is { HasAmbientSH: true })
            {
                p0.GetWorldBox(out var min0, out var max0, out _);
                float w0 = ReflectionProbe.Influence(worldPos, min0, max0, p0.BlendDistance);
                var probeSH = s0.AmbientSH;
                float w = w0;
                var s1 = p1?.GetState(gl);
                if (p1 != null && s1 is { HasAmbientSH: true })
                {
                    p1.GetWorldBox(out var min1, out var max1, out _);
                    float w1 = ReflectionProbe.Influence(worldPos, min1, max1, p1.BlendDistance);
                    probeSH = SH9.Lerp(probeSH, s1.AmbientSH, ReflectionProbe.BlendWeight(w0, w1));
                    w = MathF.Max(w0, w1);
                }
                sh = hasSky ? SH9.Lerp(skySH, probeSH, w) : probeSH;
                return true;
            }
        }
        if (!hasSky) return false;
        sh = skySH;
        return true;
    }
}

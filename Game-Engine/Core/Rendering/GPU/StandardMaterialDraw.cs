#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>Which specialized Standard / G-buffer program a material needs.</summary>
public enum StandardMaterialKind : byte
{
    Untextured = 0,
    AlbedoOnly = 1,
    FullMaps = 2,
}

/// <summary>Draw path that consumes Standard-style material state.</summary>
public enum StandardDrawPass : byte
{
    Forward = 0,
    GBuffer = 1,
    ForwardVelocity = 2,
}

/// <summary>
/// GL-free material classification, variant keys, texture-revision hashing, and bind-skip decisions
/// for the Standard / G-buffer draw path.
/// </summary>
public static class StandardMaterialMath
{
    public const string KeywordUntextured = "MAT_UNTEXTURED";
    public const string KeywordAlbedo = "MAT_ALBEDO";
    public const string KeywordMaps = "MAT_MAPS";

    public static readonly ShaderVariantKey UntexturedVariant = ShaderVariantKey.Of((KeywordUntextured, null));
    public static readonly ShaderVariantKey AlbedoVariant = ShaderVariantKey.Of((KeywordAlbedo, null));
    public static readonly ShaderVariantKey MapsVariant = ShaderVariantKey.Of((KeywordMaps, null));
    public static readonly ShaderVariantKey MotionVectorsVariant = ShaderVariantKey.Of(("MOTION_VECTORS", null));

    public static StandardMaterialKind Classify(Material? mat)
    {
        Inspect(mat, out bool albedo, out bool extra);
        if (extra) return StandardMaterialKind.FullMaps;
        if (albedo) return StandardMaterialKind.AlbedoOnly;
        return StandardMaterialKind.Untextured;
    }

    public static ShaderVariantKey VariantKey(StandardMaterialKind kind, bool motionVectors, bool shadowFilter = false)
    {
        var mat = kind switch
        {
            StandardMaterialKind.Untextured => UntexturedVariant,
            StandardMaterialKind.AlbedoOnly => AlbedoVariant,
            _ => MapsVariant,
        };
        if (motionVectors)
            mat = ShaderKeywordSet.Of("MOTION_VECTORS").ToVariantKey(mat);
        if (!shadowFilter) return mat;
        return ShadowSampling.WithFilter(mat);
    }

    public static void Inspect(Material? mat, out bool hasAlbedo, out bool hasExtraMaps)
    {
        hasAlbedo = false;
        hasExtraMaps = false;
        var textures = mat?.Textures;
        if (textures == null || textures.Count == 0) return;
        for (int i = 0; i < textures.Count; i++)
        {
            var slot = textures[i];
            if (slot is RuntimeTexSlot rts && rts.Texture != null)
            {
                ClassifyUsage(rts.Usage, ref hasAlbedo, ref hasExtraMaps);
            }
            else if (slot is MaterialTexture mtex && mtex.Texture != null)
            {
                switch (mtex.Usage)
                {
                    case MaterialTexture.TexUsage.Albedo:
                        hasAlbedo = true;
                        break;
                    case MaterialTexture.TexUsage.Normal:
                    case MaterialTexture.TexUsage.Specular:
                    case MaterialTexture.TexUsage.Metallic:
                    case MaterialTexture.TexUsage.Roughness:
                    case MaterialTexture.TexUsage.AmbientOcclusion:
                    case MaterialTexture.TexUsage.Emissive:
                    case MaterialTexture.TexUsage.Opacity:
                        hasExtraMaps = true;
                        break;
                }
            }
            if (hasAlbedo && hasExtraMaps) return;
        }
    }

    static void ClassifyUsage(string? usage, ref bool hasAlbedo, ref bool hasExtraMaps)
    {
        var u = usage?.ToLowerInvariant() ?? "";
        if (u.Contains("normal") || u.Contains("bump")
            || u.Contains("specular") || u.Contains("spec")
            || u.Contains("metallic") || u.Contains("metalness")
            || u.Contains("rough")
            || u.Contains("occlusion") || u.Contains("ao")
            || u.Contains("emissive") || u.Contains("emission")
            || u.Contains("opacity") || u.Contains("transparency") || u == "mask")
        {
            hasExtraMaps = true;
            return;
        }
        if (u.Contains("albedo") || u == "" || u.Contains("base") || u.Contains("diff"))
            hasAlbedo = true;
    }

    /// <summary>Stable hash of the material's bound textures and their <see cref="Texture2D.Revision"/> values.</summary>
    public static int TextureRevisionHash(Material? mat)
    {
        var textures = mat?.Textures;
        if (textures == null || textures.Count == 0) return 0;
        unchecked
        {
            int h = textures.Count * 397;
            for (int i = 0; i < textures.Count; i++)
            {
                Texture2D? tex = textures[i] switch
                {
                    RuntimeTexSlot rts => rts.Texture,
                    MaterialTexture mtex => mtex.Texture,
                    _ => null,
                };
                h = h * 31 + (tex == null ? 0 : RuntimeHelpers.GetHashCode(tex));
                h = h * 31 + (tex?.Revision ?? 0);
            }
            return h;
        }
    }

    /// <summary>
    /// Skip rebinding when the same material and texture revisions were bound earlier in this pass.
    /// Never skips the first bind of a pass.
    /// </summary>
    public static bool ShouldSkipTextureBind(
        bool passHasBound,
        Material? lastMat,
        int lastRevisionHash,
        Material? mat,
        int revisionHash)
        => passHasBound
           && ReferenceEquals(lastMat, mat)
           && lastRevisionHash == revisionHash;
}

/// <summary>Stable integer uniform locations for the Standard / G-buffer hot path.</summary>
public sealed class StandardDrawLocations
{
    static readonly ConditionalWeakTable<ShaderProgram, StandardDrawLocations> s_byProgram = new();

    public readonly int Model, NormalMatrix, Instanced, HasBones;
    public readonly int IsVegetation, WindStrength, Rain, Wetness, Snow, Cloudiness, SunIntensity;
    public readonly int FwdLightMode, PrevModel, PrevWindTime;
    public readonly int HdrOutput, DebugViewMode, ShadowBias, SunDir;
    public readonly int AlbedoTex, NormalMap, SpecularTex, MetallicTex, RoughnessTex, AOTex, EmissiveTex, OpacityTex;
    public readonly bool HasMaterialBlock;

    StandardDrawLocations(ShaderProgram shader)
    {
        Model = shader.GetUniformLocation("uModel");
        NormalMatrix = shader.GetUniformLocation("uNormalMatrix");
        Instanced = shader.GetUniformLocation("uInstanced");
        HasBones = shader.GetUniformLocation("uHasBones");
        IsVegetation = shader.GetUniformLocation("uIsVegetation");
        WindStrength = shader.GetUniformLocation("uWindStrength");
        Rain = shader.GetUniformLocation("uRain");
        Wetness = shader.GetUniformLocation("uWetness");
        Snow = shader.GetUniformLocation("uSnow");
        Cloudiness = shader.GetUniformLocation("uCloudiness");
        SunIntensity = shader.GetUniformLocation("uSunIntensity");
        FwdLightMode = shader.GetUniformLocation("uFwdLightMode");
        PrevModel = shader.GetUniformLocation("uPrevModel");
        PrevWindTime = shader.GetUniformLocation("uPrevWindTime");
        HdrOutput = shader.GetUniformLocation("uHdrOutput");
        DebugViewMode = shader.GetUniformLocation("uDebugViewMode");
        ShadowBias = shader.GetUniformLocation("uShadowBias");
        SunDir = shader.GetUniformLocation("uSunDir");
        AlbedoTex = shader.GetUniformLocation("uAlbedoTex");
        NormalMap = shader.GetUniformLocation("uNormalMap");
        SpecularTex = shader.GetUniformLocation("uSpecularTex");
        MetallicTex = shader.GetUniformLocation("uMetallicTex");
        RoughnessTex = shader.GetUniformLocation("uRoughnessTex");
        AOTex = shader.GetUniformLocation("uAOTex");
        EmissiveTex = shader.GetUniformLocation("uEmissiveTex");
        OpacityTex = shader.GetUniformLocation("uOpacityTex");
        HasMaterialBlock = shader.HasMaterialUniformBlock;
    }

    public static StandardDrawLocations For(ShaderProgram shader)
        => s_byProgram.GetValue(shader, s => new StandardDrawLocations(s));
}

/// <summary>
/// Per-thread material texture bind cache and program selection for Standard / G-buffer draws.
/// </summary>
public static class StandardMaterialDraw
{
    [ThreadStatic] static int s_passSerial;
    [ThreadStatic] static int s_boundSerial;
    [ThreadStatic] static Material? s_lastMat;
    [ThreadStatic] static int s_lastRevision;
    [ThreadStatic] static ShaderProgram? s_samplerProgram;
    [ThreadStatic] static TextureBindResult s_lastBind;

    public static void BeginPass()
    {
        s_passSerial++;
        s_boundSerial = 0;
        s_lastMat = null;
        s_lastRevision = 0;
        s_samplerProgram = null;
    }

    public static void InvalidateBind()
    {
        s_boundSerial = 0;
        s_lastMat = null;
        s_lastRevision = 0;
    }

    public static ShaderProgram SelectProgram(
        GL gl,
        ShaderProgram fallback,
        Material? mat,
        StandardDrawPass pass,
        bool motionVectors)
    {
        if (!ShaderLibrary.TryGet(gl, out var lib) || lib == null)
            return fallback;

        var kind = StandardMaterialMath.Classify(mat);
        bool mv = motionVectors || pass == StandardDrawPass.ForwardVelocity;
        bool shadowFilter = pass == StandardDrawPass.Forward;
        var variant = StandardMaterialMath.VariantKey(kind, mv, shadowFilter);
        string vert = pass == StandardDrawPass.GBuffer
            ? ShaderSources.Paths.GBufferVert
            : ShaderSources.Paths.StandardVert;
        string frag = pass switch
        {
            StandardDrawPass.GBuffer => ShaderSources.Paths.GBufferFrag,
            StandardDrawPass.ForwardVelocity => ShaderSources.Paths.ForwardVelocityFrag,
            _ => ShaderSources.Paths.StandardFrag,
        };

        try
        {
            var prog = lib.GetBuiltin(vert, frag, variant, throwOnInitialError: false);
            return prog ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public static void BindSamplerUnits(ShaderProgram shader)
    {
        if (ReferenceEquals(s_samplerProgram, shader)) return;
        s_samplerProgram = shader;
        var loc = StandardDrawLocations.For(shader);
        shader.SetTexture(loc.AlbedoTex, 0);
        shader.SetTexture(loc.NormalMap, 1);
        shader.SetTexture(loc.SpecularTex, 2);
        shader.SetTexture(loc.MetallicTex, 3);
        shader.SetTexture(loc.RoughnessTex, 4);
        shader.SetTexture(loc.AOTex, 5);
        shader.SetTexture(loc.EmissiveTex, 6);
        shader.SetTexture(loc.OpacityTex, 11);
    }

    public static bool TrySkipTextureBind(Material? mat, out TextureBindResult bound)
    {
        int hash = StandardMaterialMath.TextureRevisionHash(mat);
        bool skip = StandardMaterialMath.ShouldSkipTextureBind(
            s_boundSerial == s_passSerial, s_lastMat, s_lastRevision, mat, hash);
        bound = skip ? s_lastBind : default;
        return skip;
    }

    public static void RememberTextureBind(Material? mat, in TextureBindResult bound)
    {
        s_boundSerial = s_passSerial;
        s_lastMat = mat;
        s_lastRevision = StandardMaterialMath.TextureRevisionHash(mat);
        s_lastBind = bound;
    }

    public static void Upload(GL gl, ShaderProgram shader, in MaterialUboData data)
    {
        if (shader.HasMaterialUniformBlock)
        {
            MaterialUniforms.ForContext(gl).Upload(in data);
            return;
        }

        // Fallback for programs that still declare the old named uniforms (custom / preview).
        shader.SetVector4("uBaseColor", data.BaseColor.X, data.BaseColor.Y, data.BaseColor.Z, data.BaseColor.W);
        shader.SetFloat("uRoughness", data.Pbr.X);
        shader.SetFloat("uMetallic", data.Pbr.Y);
        shader.SetFloat("uAlphaCutoff", data.Pbr.Z);
        shader.SetFloat("uLumaClip", data.Pbr.W);
        shader.SetInt("uTransparent", data.Flags0.X != 0f ? 1 : 0);
        shader.SetInt("uDoubleSided", data.Flags0.Y != 0f ? 1 : 0);
        shader.SetInt("uHasAlbedoTex", data.Flags0.Z != 0f ? 1 : 0);
        shader.SetInt("uHasOpacityTex", data.Flags0.W != 0f ? 1 : 0);
        shader.SetInt("uHasNormalMap", data.Flags1.X != 0f ? 1 : 0);
        shader.SetFloat("uNormalStrength", data.Flags1.Y);
        shader.SetInt("uHasSpecularTex", data.Flags1.Z != 0f ? 1 : 0);
        shader.SetInt("uHasMetallicTex", data.Flags1.W != 0f ? 1 : 0);
        shader.SetInt("uHasRoughnessTex", data.Flags2.X != 0f ? 1 : 0);
        shader.SetInt("uHasAOTex", data.Flags2.Y != 0f ? 1 : 0);
        shader.SetInt("uHasEmissiveTex", data.Flags2.Z != 0f ? 1 : 0);
        shader.SetInt("uNoReceiveShadows", data.Flags2.W != 0f ? 1 : 0);
        shader.SetVector3("uEmissiveColor", new SN.Vector3(data.Emissive.X, data.Emissive.Y, data.Emissive.Z));
        shader.SetFloat("uEmissiveIntensity", data.Emissive.W);
    }

    public struct TextureBindResult
    {
        public bool HasAlbedo, HasNormal, HasSpec, HasMetal, HasRough, HasAO, HasEmissive, HasOpacity;
    }

    /// <summary>Bind Standard material maps to units 0–6 and 11. Returns which slots were filled.</summary>
    public static TextureBindResult BindTextures(Material? mat, ResourceCache cache)
    {
        var result = default(TextureBindResult);
        const int opacityTexUnit = 11;
        if (mat?.Textures != null && mat.Textures.Count > 0)
        {
            for (int i = 0; i < mat.Textures.Count; i++)
            {
                var slot = mat.Textures[i];
                if (slot is RuntimeTexSlot rts && rts.Texture != null)
                {
                    var usage = rts.Usage?.ToLowerInvariant() ?? "";
                    if (!result.HasAlbedo && (usage.Contains("albedo") || usage == "" || usage.Contains("base") || usage.Contains("diff")))
                    { cache.GetColorTexture(rts.Texture).Bind(TextureUnit.Texture0); result.HasAlbedo = true; }
                    else if (!result.HasNormal && (usage.Contains("normal") || usage.Contains("bump")))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture1); result.HasNormal = true; }
                    else if (!result.HasSpec && usage.Contains("specular"))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture2); result.HasSpec = true; }
                    else if (!result.HasMetal && (usage.Contains("metallic") || usage.Contains("metalness")))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture3); result.HasMetal = true; }
                    else if (!result.HasRough && usage.Contains("rough"))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture4); result.HasRough = true; }
                    else if (!result.HasAO && (usage.Contains("occlusion") || usage.Contains("ao")))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture5); result.HasAO = true; }
                    else if (!result.HasEmissive && (usage.Contains("emissive") || usage.Contains("emission")))
                    { cache.GetColorTexture(rts.Texture).Bind(TextureUnit.Texture6); result.HasEmissive = true; }
                    else if (!result.HasOpacity && (usage.Contains("opacity") || usage.Contains("transparency") || usage == "mask"))
                    { cache.GetTexture(rts.Texture).Bind(TextureUnit.Texture0 + opacityTexUnit); result.HasOpacity = true; }
                }
                else if (slot is MaterialTexture mtex && mtex.Texture != null)
                {
                    switch (mtex.Usage)
                    {
                        case MaterialTexture.TexUsage.Albedo when !result.HasAlbedo:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture0); result.HasAlbedo = true; break;
                        case MaterialTexture.TexUsage.Normal when !result.HasNormal:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture1); result.HasNormal = true; break;
                        case MaterialTexture.TexUsage.Specular when !result.HasSpec:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture2); result.HasSpec = true; break;
                        case MaterialTexture.TexUsage.Metallic when !result.HasMetal:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture3); result.HasMetal = true; break;
                        case MaterialTexture.TexUsage.Roughness when !result.HasRough:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture4); result.HasRough = true; break;
                        case MaterialTexture.TexUsage.AmbientOcclusion when !result.HasAO:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture5); result.HasAO = true; break;
                        case MaterialTexture.TexUsage.Emissive when !result.HasEmissive:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture6); result.HasEmissive = true; break;
                        case MaterialTexture.TexUsage.Opacity when !result.HasOpacity:
                            cache.GetTexture(mtex.Texture, mtex).Bind(TextureUnit.Texture0 + opacityTexUnit); result.HasOpacity = true; break;
                    }
                }
            }
        }

        if (!result.HasAlbedo)
            cache.GetWhiteTexture().Bind(TextureUnit.Texture0);
        if (!result.HasOpacity)
            cache.GetWhiteTexture().Bind(TextureUnit.Texture0 + opacityTexUnit);
        return result;
    }

    public static MaterialUboData Pack(
        float r, float g, float b, float a,
        float roughness, float metallic, float alphaCutoff, float lumaClip,
        bool transparent, bool doubleSided,
        bool hasAlbedo, bool hasOpacity, bool hasNormal, float normalStrength,
        bool hasSpec, bool hasMetal, bool hasRough, bool hasAO, bool hasEmissive,
        bool noReceiveShadows,
        float emR, float emG, float emB, float emIntensity)
    {
        return new MaterialUboData
        {
            BaseColor = new SN.Vector4(r, g, b, a),
            Pbr = new SN.Vector4(roughness, metallic, alphaCutoff, lumaClip),
            Flags0 = new SN.Vector4(transparent ? 1f : 0f, doubleSided ? 1f : 0f, hasAlbedo ? 1f : 0f, hasOpacity ? 1f : 0f),
            Flags1 = new SN.Vector4(hasNormal ? 1f : 0f, normalStrength, hasSpec ? 1f : 0f, hasMetal ? 1f : 0f),
            Flags2 = new SN.Vector4(hasRough ? 1f : 0f, hasAO ? 1f : 0f, hasEmissive ? 1f : 0f, noReceiveShadows ? 1f : 0f),
            Emissive = new SN.Vector4(emR, emG, emB, emIntensity),
        };
    }
}

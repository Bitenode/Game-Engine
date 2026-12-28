#nullable enable
using System;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Rendering.GPU;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.Temporal;

/// <summary>
/// Per-view previous-frame transforms for motion vectors: each renderer's last model matrix and skinned bone
/// palette. A renderer seen in the previous frame gets that frame's transform as "previous"; anything else
/// (first frame, re-enabled, teleported view) reuses the current transform, i.e. camera-only motion.
/// </summary>
public sealed class MotionVectorStore
{
    /// <summary>Store of the view rendering on this thread (set by <c>ViewRenderResources.RefreshIfDirty</c>).</summary>
    [ThreadStatic] static MotionVectorStore? s_active;
    public static MotionVectorStore? Active { get => s_active; set => s_active = value; }

    sealed class Entry
    {
        public int Frame = int.MinValue;
        public SN.Matrix4x4 Prev, Curr;
        public SN.Matrix4x4[]? PrevBones, CurrBones;
        public int BoneFrame = int.MinValue;
        public int BoneCount;
    }

    readonly ConditionalWeakTable<object, Entry> _entries = new();
    int _frame;

    /// <summary>Frame counter of this view (advanced once per G-buffer pass).</summary>
    public int Frame => _frame;

    /// <summary>True while the G-buffer pass of this frame records transforms.</summary>
    public bool Recording { get; private set; }

    /// <summary><c>WindSystem.Time</c> of the previous frame (vegetation sway history).</summary>
    public float PreviousWindTime { get; private set; }
    float _windTime = float.NaN;

    /// <summary><c>Time.time</c> of the previous frame (planet cloud drift).</summary>
    public float PreviousCloudTime { get; private set; }
    float _cloudTime = float.NaN;

    sealed class ScalarHist
    {
        public int Frame = int.MinValue;
        public float Prev, Curr;
    }

    readonly ConditionalWeakTable<object, ScalarHist> _scalars = new();

    public void BeginFrame(float windTime, float cloudTime = float.NaN)
    {
        _frame++;
        PreviousWindTime = float.IsNaN(_windTime) ? windTime : _windTime;
        _windTime = windTime;
        if (float.IsNaN(cloudTime)) cloudTime = windTime;
        PreviousCloudTime = float.IsNaN(_cloudTime) ? cloudTime : _cloudTime;
        _cloudTime = cloudTime;
        Recording = true;
    }

    /// <summary>
    /// Previous-frame scalar animation clock (planet <c>WaterAnimTime</c>, water <c>AnimTime</c>).
    /// First sighting and skipped frames reuse <paramref name="current"/>.
    /// </summary>
    public float PreviousScalar(object key, float current)
    {
        var e = _scalars.GetValue(key, static _ => new ScalarHist());
        if (e.Frame == _frame) return e.Prev;
        e.Prev = e.Frame == _frame - 1 ? e.Curr : current;
        e.Curr = current;
        e.Frame = _frame;
        return e.Prev;
    }

    public void EndFrame() => Recording = false;

    /// <summary>Previous-frame model matrix of <paramref name="key"/> and records <paramref name="world"/> as this frame's.</summary>
    public SN.Matrix4x4 PreviousModel(object key, in SN.Matrix4x4 world)
    {
        var e = _entries.GetValue(key, static _ => new Entry());
        if (e.Frame == _frame) return e.Prev;
        e.Prev = e.Frame == _frame - 1 ? e.Curr : world;
        e.Curr = world;
        e.Frame = _frame;
        return e.Prev;
    }

    /// <summary>True when <paramref name="key"/> was drawn last frame with a different model matrix (it must not be instanced).</summary>
    public bool Moved(object key, in SN.Matrix4x4 world)
    {
        if (!_entries.TryGetValue(key, out var e)) return false;
        if (e.Frame == _frame) return !MatrixNearlyEqual(e.Prev, e.Curr);
        return e.Frame == _frame - 1 && !MatrixNearlyEqual(e.Curr, world);
    }

    /// <summary>
    /// Previous-frame bone palette for a skinned renderer (copied, so the animator may overwrite its arrays).
    /// Returns the current palette when there is no usable history.
    /// </summary>
    public ReadOnlySpan<SN.Matrix4x4> PreviousBones(object key, ReadOnlySpan<SN.Matrix4x4> current)
    {
        var e = _entries.GetValue(key, static _ => new Entry());
        int n = current.Length;
        if (e.BoneFrame == _frame && e.PrevBones != null)
            return e.PrevBones.AsSpan(0, Math.Min(e.BoneCount, n));

        bool haveHistory = e.BoneFrame == _frame - 1 && e.CurrBones != null && e.BoneCount == n;
        if (e.PrevBones == null || e.PrevBones.Length < n) e.PrevBones = new SN.Matrix4x4[n];
        if (haveHistory)
            e.CurrBones.AsSpan(0, n).CopyTo(e.PrevBones);
        else
            current.CopyTo(e.PrevBones);
        if (e.CurrBones == null || e.CurrBones.Length < n) e.CurrBones = new SN.Matrix4x4[n];
        current.CopyTo(e.CurrBones);
        e.BoneCount = n;
        e.BoneFrame = _frame;
        return e.PrevBones.AsSpan(0, n);
    }

    public static bool MatrixNearlyEqual(in SN.Matrix4x4 a, in SN.Matrix4x4 b, float eps = 1e-5f)
    {
        return MathF.Abs(a.M11 - b.M11) <= eps && MathF.Abs(a.M12 - b.M12) <= eps && MathF.Abs(a.M13 - b.M13) <= eps
            && MathF.Abs(a.M21 - b.M21) <= eps && MathF.Abs(a.M22 - b.M22) <= eps && MathF.Abs(a.M23 - b.M23) <= eps
            && MathF.Abs(a.M31 - b.M31) <= eps && MathF.Abs(a.M32 - b.M32) <= eps && MathF.Abs(a.M33 - b.M33) <= eps
            && MathF.Abs(a.M41 - b.M41) <= eps && MathF.Abs(a.M42 - b.M42) <= eps && MathF.Abs(a.M43 - b.M43) <= eps;
    }

    // ── GL binding for the G-buffer (MOTION_VECTORS) program ──

    static readonly ConditionalWeakTable<ShaderProgram, object> s_blockBound = new();
    static readonly object s_boxedTrue = true;

    /// <summary>
    /// Sets <c>uPrevModel</c> (and, for skinned draws, the previous bone palette) on a G-buffer draw.
    /// Without an active recording store the current transform is used, i.e. camera-only motion.
    /// </summary>
    public static SN.Matrix4x4 PreviousModelOrCurrent(object key, in SN.Matrix4x4 world)
    {
        var store = s_active;
        return store != null && store.Recording ? store.PreviousModel(key, world) : world;
    }

    public static void BindPrevious(GlobalUniforms globals, ShaderProgram shader, object key, in SN.Matrix4x4 world,
        ReadOnlySpan<SN.Matrix4x4> currentBones)
    {
        var store = s_active;
        bool rec = store != null && store.Recording;
        var prev = rec ? store!.PreviousModel(key, world) : world;
        if (!shader.HasObjectUniformBlock)
            shader.SetMatrix4("uPrevModel", prev);
        if (currentBones.IsEmpty) return;
        if (!s_blockBound.TryGetValue(shader, out _))
        {
            s_blockBound.AddOrUpdate(shader, s_boxedTrue);
            globals.BindPrevBoneBlock(shader.Handle);
        }
        globals.UpdatePrevBones(rec ? store!.PreviousBones(key, currentBones) : currentBones);
    }
}

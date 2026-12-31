using Game_Engine.Core;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// Local position / rotation (Euler degrees: pitch X, yaw Y, roll Z) / scale, plus a cached world matrix.
/// <see cref="Position"/>, <see cref="Rotation"/> and <see cref="Scale"/> are LOCAL (relative to the parent);
/// use <see cref="WorldPosition"/>, <see cref="WorldRotation"/>, <see cref="TransformPoint"/> etc. for world space.
/// Matrices use System.Numerics row-vector order: world = local * parentWorld.
/// </summary>
public sealed class Transform : Behavior
{
    Vector3 _position = new Vector3();
    Vector3 _rotation = new Vector3();
    Vector3 _scale = new Vector3(1, 1, 1);
    SN.Quaternion? _explicitRotation;
    SN.Matrix4x4? _explicitRotationMatrix;

    SN.Matrix4x4 _local = SN.Matrix4x4.Identity;
    SN.Matrix4x4 _world = SN.Matrix4x4.Identity;
    volatile bool _localDirty = true;
    volatile bool _worldDirty = true;

    [Persist] public Vector3 Position { get => _position; set => SetVec(ref _position, value); }
    [Persist] public Vector3 Rotation
    {
        get => _rotation;
        set
        {
            if (_explicitRotation.HasValue)
            {
                _explicitRotation = null;
                _explicitRotationMatrix = null;
                MarkLocalDirty();
            }
            SetVec(ref _rotation, value);
        }
    }
    [Persist] public Vector3 Scale { get => _scale; set => SetVec(ref _scale, value); }

    public Transform() { Hook(_position); Hook(_rotation); Hook(_scale); }

    void SetVec(ref Vector3 field, Vector3 value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        value ??= new Vector3();
        var old = field;
        if (!Set(ref field, value, name)) return;
        if (old != null) old.PropertyChanged -= OnVecChanged;
        Hook(value);
        MarkLocalDirty();
    }

    /// <summary>
    /// Planet standing cannot be stored as yaw/pitch/roll without losing the radial up axis.
    /// When set, this quaternion is used for the world matrix instead of Euler.
    /// </summary>
    public SN.Quaternion GetRotationQuaternion()
    {
        if (_explicitRotation.HasValue)
            return _explicitRotation.Value;
        return SN.Quaternion.CreateFromYawPitchRoll(
            TransformUtil.Deg2Rad(_rotation.Y),
            TransformUtil.Deg2Rad(_rotation.X),
            TransformUtil.Deg2Rad(_rotation.Z));
    }

    public bool TryGetExplicitRotationMatrix(out SN.Matrix4x4 matrix)
    {
        if (_explicitRotationMatrix.HasValue)
        {
            matrix = _explicitRotationMatrix.Value;
            return true;
        }
        matrix = default;
        return false;
    }

    public void SetExplicitRotationMatrix(in SN.Matrix4x4 matrix)
    {
        _explicitRotationMatrix = matrix;
        _explicitRotation = SN.Quaternion.CreateFromRotationMatrix(matrix);
        MarkLocalDirty();
    }

    public void SetRotationQuaternion(SN.Quaternion q)
    {
        _explicitRotation = q.LengthSquared() < 1e-12f
            ? SN.Quaternion.Identity
            : SN.Quaternion.Normalize(q);
        _explicitRotationMatrix = SN.Matrix4x4.CreateFromQuaternion(_explicitRotation.Value);
        MarkLocalDirty();
    }

    void Hook(Vector3 v)
    {
        v.PropertyChanged -= OnVecChanged;
        v.PropertyChanged += OnVecChanged;
        if (!SceneService.PlayMode)
            SceneService.NotifyChanged();
    }

    void OnVecChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Ignore edits to a vector this transform no longer owns (handler left on a shared instance).
        if (!ReferenceEquals(s, _position) && !ReferenceEquals(s, _rotation) && !ReferenceEquals(s, _scale))
            return;
        MarkLocalDirty();
        // Inspector live-edits fire per-component; do not drop planet standing.
        Raise(nameof(Position));
        Raise(nameof(Rotation));
        Raise(nameof(Scale));
        if (!SceneService.PlayMode)
            SceneService.NotifyChanged();
    }

    // Transform is always enabled and cannot be removed.
    public new bool Enabled
    {
        get => true;
        set { /* ignore */ }
    }

    // ── Cached matrices ───────────────────────────────────────────────────

    void MarkLocalDirty()
    {
        _localDirty = true;
        InvalidateWorld();
    }

    /// <summary>
    /// Invariant: a dirty transform has only dirty descendants, so marking can stop at the first dirty node.
    /// Called on local edits and on reparenting.
    /// </summary>
    internal void InvalidateWorld()
    {
        if (_worldDirty) return;
        _worldDirty = true;
        var go = gameObject;
        if (go == null) return;
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            children[i].Transform.InvalidateWorld();
    }

    /// <summary>Local S * R * T matrix (cached).</summary>
    public SN.Matrix4x4 LocalMatrix
    {
        get
        {
            if (_localDirty)
            {
                var s = SN.Matrix4x4.CreateScale((float)_scale.X, (float)_scale.Y, (float)_scale.Z);
                var r = _explicitRotationMatrix ?? SN.Matrix4x4.CreateFromQuaternion(GetRotationQuaternion());
                var m = s * r;
                m.M41 = (float)_position.X;
                m.M42 = (float)_position.Y;
                m.M43 = (float)_position.Z;
                _local = m;
                _localDirty = false;
            }
            return _local;
        }
    }

    /// <summary>World matrix: local * parent world (cached, invalidated by local edits and reparenting).</summary>
    public SN.Matrix4x4 LocalToWorldMatrix
    {
        get
        {
            if (_worldDirty)
            {
                var local = LocalMatrix;
                var parent = gameObject?.Parent;
                var world = parent != null ? local * parent.Transform.LocalToWorldMatrix : local;
                _world = world;
                _worldDirty = false;
            }
            return _world;
        }
    }

    public SN.Matrix4x4 WorldToLocalMatrix
        => SN.Matrix4x4.Invert(LocalToWorldMatrix, out var inv) ? inv : SN.Matrix4x4.Identity;

    SN.Matrix4x4 ParentWorld => gameObject?.Parent?.Transform.LocalToWorldMatrix ?? SN.Matrix4x4.Identity;

    // ── Local helpers (System.Numerics) ───────────────────────────────────

    [HideInInspector]
    public SN.Vector3 LocalPosition
    {
        get => new((float)_position.X, (float)_position.Y, (float)_position.Z);
        set => Position = new Vector3(value.X, value.Y, value.Z);
    }

    /// <summary>Local rotation as a quaternion. Setting it writes Euler <see cref="Rotation"/> so it persists.</summary>
    [HideInInspector]
    public SN.Quaternion LocalRotation
    {
        get => GetRotationQuaternion();
        set
        {
            var e = TransformUtil.EulerDegreesFromQuaternion(value);
            Rotation = new Vector3(e.X, e.Y, e.Z);
        }
    }

    [HideInInspector]
    public SN.Vector3 LocalScale
    {
        get => new((float)_scale.X, (float)_scale.Y, (float)_scale.Z);
        set => Scale = new Vector3(value.X, value.Y, value.Z);
    }

    // ── World space ───────────────────────────────────────────────────────

    [HideInInspector]
    public SN.Vector3 WorldPosition
    {
        get => LocalToWorldMatrix.Translation;
        set
        {
            var parent = gameObject?.Parent;
            if (parent == null) { LocalPosition = value; return; }
            LocalPosition = parent.Transform.InverseTransformPoint(value);
        }
    }

    /// <summary>World rotation (product of local rotations up the chain; parent scale is ignored).</summary>
    [HideInInspector]
    public SN.Quaternion WorldRotation
    {
        get
        {
            var q = GetRotationQuaternion();
            for (var p = gameObject?.Parent; p != null; p = p.Parent)
                q = SN.Quaternion.Concatenate(q, p.Transform.GetRotationQuaternion());
            return SN.Quaternion.Normalize(q);
        }
        set
        {
            var parent = gameObject?.Parent;
            var q = SN.Quaternion.Normalize(value);
            if (parent != null)
                q = SN.Quaternion.Concatenate(q, SN.Quaternion.Inverse(parent.Transform.WorldRotation));
            LocalRotation = q;
        }
    }

    /// <summary>Approximate world scale (length of each world-matrix basis row).</summary>
    public SN.Vector3 LossyScale
    {
        get
        {
            var m = LocalToWorldMatrix;
            return new SN.Vector3(
                new SN.Vector3(m.M11, m.M12, m.M13).Length(),
                new SN.Vector3(m.M21, m.M22, m.M23).Length(),
                new SN.Vector3(m.M31, m.M32, m.M33).Length());
        }
    }

    /// <summary>World forward (local -Z; cameras look down -Z).</summary>
    public SN.Vector3 Forward => TransformDirection(-SN.Vector3.UnitZ);
    public SN.Vector3 Back => -Forward;
    public SN.Vector3 Right => TransformDirection(SN.Vector3.UnitX);
    public SN.Vector3 Up => TransformDirection(SN.Vector3.UnitY);

    /// <summary>Local point → world point (includes scale).</summary>
    public SN.Vector3 TransformPoint(SN.Vector3 localPoint) => SN.Vector3.Transform(localPoint, LocalToWorldMatrix);

    /// <summary>World point → local point.</summary>
    public SN.Vector3 InverseTransformPoint(SN.Vector3 worldPoint) => SN.Vector3.Transform(worldPoint, WorldToLocalMatrix);

    /// <summary>Local direction → world direction (rotation only, unit length preserved).</summary>
    public SN.Vector3 TransformDirection(SN.Vector3 localDir) => SN.Vector3.Transform(localDir, WorldRotation);

    public SN.Vector3 InverseTransformDirection(SN.Vector3 worldDir)
        => SN.Vector3.Transform(worldDir, SN.Quaternion.Inverse(WorldRotation));

    /// <summary>Local vector → world vector (rotation and scale, no translation).</summary>
    public SN.Vector3 TransformVector(SN.Vector3 localVector) => SN.Vector3.TransformNormal(localVector, LocalToWorldMatrix);

    public SN.Vector3 InverseTransformVector(SN.Vector3 worldVector) => SN.Vector3.TransformNormal(worldVector, WorldToLocalMatrix);

    /// <summary>Rotate so <see cref="Forward"/> (-Z) points at <paramref name="worldTarget"/>.</summary>
    public void LookAt(SN.Vector3 worldTarget) => LookAt(worldTarget, SN.Vector3.UnitY);

    public void LookAt(SN.Vector3 worldTarget, SN.Vector3 worldUp)
    {
        var dir = worldTarget - WorldPosition;
        if (dir.LengthSquared() < 1e-12f) return;
        WorldRotation = TransformUtil.LookRotation(dir, worldUp);
    }

    public void LookAt(Transform target) => LookAt(target.WorldPosition, SN.Vector3.UnitY);

    public void Translate(SN.Vector3 delta, bool worldSpace = false)
    {
        if (worldSpace) WorldPosition += delta;
        else WorldPosition += TransformDirection(delta);
    }

    /// <summary>Rotate by Euler degrees, in local space by default.</summary>
    public void Rotate(SN.Vector3 eulerDegrees, bool worldSpace = false)
    {
        var d = SN.Quaternion.CreateFromYawPitchRoll(
            TransformUtil.Deg2Rad(eulerDegrees.Y), TransformUtil.Deg2Rad(eulerDegrees.X), TransformUtil.Deg2Rad(eulerDegrees.Z));
        if (worldSpace) WorldRotation = SN.Quaternion.Concatenate(WorldRotation, d);
        else LocalRotation = SN.Quaternion.Concatenate(d, LocalRotation);
    }

    public void RotateAround(SN.Vector3 worldPoint, SN.Vector3 worldAxis, float degrees)
    {
        if (worldAxis.LengthSquared() < 1e-12f) return;
        var q = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.Normalize(worldAxis), TransformUtil.Deg2Rad(degrees));
        WorldPosition = worldPoint + SN.Vector3.Transform(WorldPosition - worldPoint, q);
        WorldRotation = SN.Quaternion.Concatenate(WorldRotation, q);
    }

    /// <summary>Set world position and rotation together.</summary>
    public void SetPositionAndRotation(SN.Vector3 worldPosition, SN.Quaternion worldRotation)
    {
        WorldRotation = worldRotation;
        WorldPosition = worldPosition;
    }

    public GameObject? Parent => gameObject?.Parent;
    public GameObject? Root
    {
        get
        {
            var go = gameObject;
            while (go?.Parent != null) go = go.Parent;
            return go;
        }
    }
}

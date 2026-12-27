#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Unity-style mesh LOD for static meshes. Add to the same GameObject as <see cref="MeshFilter"/> + <see cref="MeshRenderer"/>.
    /// LOD0 is closest to the camera; assign lower-detail meshes to Lod1–3 and distance thresholds in world units.
    /// If Lod0 is null, the mesh currently on <see cref="MeshFilter"/> when this first runs is treated Lod0.
    /// </summary>
    [ComponentCategory("Rendering")]
    public sealed class MeshLodGroup : Behavior
    {
        [Persist, HideInInspector] public Mesh? Lod0 { get; set; }
        [Persist, HideInInspector] public Mesh? Lod1 { get; set; }
        [Persist, HideInInspector] public Mesh? Lod2 { get; set; }
        [Persist, HideInInspector] public Mesh? Lod3 { get; set; }

        /// <summary>World-distance at which Lod1 is used (must be &gt; 0). Ignored if Lod1 is null.</summary>
        [Persist, HideInInspector] public float Lod1Distance { get; set; } = 20f;

        /// <summary>World-distance at which Lod2 is used. Ignored if Lod2 is null or threshold ≤ 0.</summary>
        [Persist, HideInInspector] public float Lod2Distance { get; set; } = 45f;

        /// <summary>World-distance at which Lod3 is used. Ignored if Lod3 is null or threshold ≤ 0.</summary>
        [Persist, HideInInspector] public float Lod3Distance { get; set; } = 90f;

        /// <summary>
        /// Fractional hysteresis deadband around LOD distance thresholds (e.g. 0.1 = ±10%).
        /// Switching to a coarser LOD requires <c>dist &gt;= threshold * (1 + Hysteresis)</c>,
        /// while switching back to a finer LOD requires <c>dist &lt; threshold * (1 - Hysteresis)</c>.
        /// Values &lt;= 0 disable hysteresis.
        /// </summary>
        [Persist] public float Hysteresis { get; set; } = 0.1f;

        /// <summary>0 = Lod0 (or base mesh), 1–3 = explicit LOD slot used last frame.</summary>
        [HideInInspector]
        public int CurrentLodLevel { get; private set; }

        private Mesh? _capturedBaseMesh;
        private Mesh? _lastAssigned;
        private bool _hasInitializedLod;

        /// <summary>
        /// Select mesh by distance from <paramref name="cameraPos"/> and assign to <see cref="MeshFilter"/>.
        /// Called from Scene/Game view each LOD tick (same scheduling as tree LOD).
        /// </summary>
        public void UpdateLOD(SN.Vector3 cameraPos)
        {
            if (gameObject == null) return;

            MeshFilter? mf = null;
            var behaviors = gameObject.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                if (behaviors[i] is MeshFilter f && f.Enabled) { mf = f; break; }
            if (mf == null) return;

            if (_capturedBaseMesh == null && mf.Mesh != null)
                _capturedBaseMesh = mf.Mesh;

            var worldMat = SceneGraphUtil.AccumulateWorld(gameObject);
            var objPos = new SN.Vector3(worldMat.M41, worldMat.M42, worldMat.M43);
            float dist = Game_Engine.Core.Rendering.ProjectQualitySettings.Current.LodDistance(SN.Vector3.Distance(cameraPos, objPos));

            Mesh? pick = PickMesh(dist, out int level);
            CurrentLodLevel = level;
            _hasInitializedLod = true;

            if (pick == null) return;
            if (!ReferenceEquals(_lastAssigned, pick))
            {
                mf.Mesh = pick;
                _lastAssigned = pick;
            }
        }

        Mesh? PickMesh(float dist, out int level)
        {
            float h = _hasInitializedLod ? Math.Clamp(Hysteresis, 0f, 0.95f) : 0f;

            if (Lod3Distance > 0f && Lod3 != null)
            {
                float thresh3 = Lod3Distance * (CurrentLodLevel >= 3 ? (1f - h) : (1f + h));
                if (dist >= thresh3)
                {
                    level = 3;
                    return Lod3;
                }
            }
            if (Lod2Distance > 0f && Lod2 != null)
            {
                float thresh2 = Lod2Distance * (CurrentLodLevel >= 2 ? (1f - h) : (1f + h));
                if (dist >= thresh2)
                {
                    level = 2;
                    return Lod2;
                }
            }
            if (Lod1Distance > 0f && Lod1 != null)
            {
                float thresh1 = Lod1Distance * (CurrentLodLevel >= 1 ? (1f - h) : (1f + h));
                if (dist >= thresh1)
                {
                    level = 1;
                    return Lod1;
                }
            }
            if (Lod0 != null)
            {
                level = 0;
                return Lod0;
            }
            level = 0;
            return _capturedBaseMesh;
        }
    }
}

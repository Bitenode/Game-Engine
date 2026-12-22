#nullable enable
using SN = System.Numerics;
using CoreVec3 = Game_Engine.Core.Vector3;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Connects two NavMesh locations that are not joined by walkable triangles (jumps, drops, ladders, gaps).
    /// The endpoints are local points on this GameObject; each snaps to the nearest NavMesh triangle
    /// (within max(1, agent height)) when paths are searched. Agents traverse the link in a straight line.
    /// </summary>
    [ComponentCategory("Navigation")]
    public sealed class OffMeshLink : Behavior
    {
        [Persist] public CoreVec3 StartPoint { get; set; } = new CoreVec3(0, 0, 0);
        [Persist] public CoreVec3 EndPoint { get; set; } = new CoreVec3(0, 0, 2);
        [Persist] public bool Bidirectional { get; set; } = true;
        /// <summary>Traversal cost; values &lt;= 0 use the straight-line distance between the endpoints.</summary>
        [Persist] public float CostOverride { get; set; } = -1f;
        [Persist] public bool Activated { get; set; } = true;

        SN.Matrix4x4 _lastWorld;
        SN.Vector3 _lastStart, _lastEnd;
        bool _lastBidirectional, _lastActivated;
        float _lastCost;
        bool _hasSignature;

        public SN.Vector3 WorldStart => Transform.TransformPoint(ToSN(StartPoint));
        public SN.Vector3 WorldEnd => Transform.TransformPoint(ToSN(EndPoint));

        static SN.Vector3 ToSN(CoreVec3? v) => v == null ? SN.Vector3.Zero : new((float)v.X, (float)v.Y, (float)v.Z);

        public override void OnEnable()
        {
            base.OnEnable();
            _hasSignature = false;
            NavMesh.RegisterOffMeshLink(this);
        }

        public override void OnDisable()
        {
            NavMesh.UnregisterOffMeshLink(this);
            base.OnDisable();
        }

        /// <summary>Returns true when placement or settings changed since the last call.</summary>
        internal bool RefreshSignature()
        {
            var world = SceneGraphUtil.AccumulateWorld(gameObject);
            var s = ToSN(StartPoint);
            var e = ToSN(EndPoint);
            if (_hasSignature && world == _lastWorld && s == _lastStart && e == _lastEnd
                && Bidirectional == _lastBidirectional && Activated == _lastActivated && CostOverride == _lastCost)
                return false;
            _hasSignature = true;
            _lastWorld = world;
            _lastStart = s;
            _lastEnd = e;
            _lastBidirectional = Bidirectional;
            _lastActivated = Activated;
            _lastCost = CostOverride;
            return true;
        }
    }
}

#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Network transform — syncs position/rotation/scale with interpolation.
    /// Optional <see cref="EnableClientPrediction"/> reconciles authoritative server state against local prediction.
    /// </summary>
    [ComponentCategory("Networking")]
    [Require(typeof(NetworkIdentity))]
    public sealed class NetworkTransform : Behavior
    {
        [Persist] public float InterpolationSpeed { get; set; } = 15f;
        [Persist] public float PositionThreshold { get; set; } = 0.01f;
        [Persist] public float RotationThreshold { get; set; } = 0.5f;
        [Persist] public float SyncRate { get; set; } = 20f;
        [Persist] public bool SyncPosition { get; set; } = true;
        [Persist] public bool SyncRotation { get; set; } = true;
        [Persist] public bool SyncScale { get; set; } = false;

        /// <summary>
        /// When true on the owning client, server snapshots are reconciled instead of ignored:
        /// small errors blend toward the server pose; large errors snap.
        /// </summary>
        [Persist] public bool EnableClientPrediction { get; set; }

        /// <summary>World-unit error above which reconcile snaps (default 2).</summary>
        [Persist] public float PredictionSnapThreshold { get; set; } = 2f;

        /// <summary>Blend rate when correcting small prediction errors.</summary>
        [Persist] public float PredictionCorrectionSpeed { get; set; } = 10f;

        private Vector3 _targetPosition;
        private Vector3 _targetRotation;
        private Vector3 _targetScale;
        private bool _hasTarget;

        private Vector3 _lastSentPosition;
        private Vector3 _lastSentRotation;
        private Vector3 _lastSentScale;
        private float _sendTimer;
        private bool _forceSend = true;

        private Vector3? _reconcilePos; // nullable reference — engine Vector3 is a class
        private Vector3? _reconcileRot;
        private Vector3? _reconcileScale;
        private bool _hasReconcile;

        /// <summary>Last pose included in a delta snapshot (for format v3).</summary>
        internal Vector3 LastSerializedPosition => _lastSentPosition;
        internal Vector3 LastSerializedRotation => _lastSentRotation;
        internal Vector3 LastSerializedScale => _lastSentScale;

        public override void Start()
        {
            _targetPosition = Transform.Position;
            _targetRotation = Transform.Rotation;
            _targetScale = Transform.Scale;
            _lastSentPosition = Transform.Position;
            _lastSentRotation = Transform.Rotation;
            _lastSentScale = Transform.Scale;
        }

        public override void Update()
        {
            var identity = GetComponent<NetworkIdentity>();
            if (identity == null) return;

            if (identity.HasAuthority)
            {
                _sendTimer += Time.deltaTime;
                ApplyPredictionCorrection();
            }
            else if (_hasTarget)
            {
                float t = Math.Clamp(InterpolationSpeed * Time.deltaTime, 0f, 1f);

                if (SyncPosition)
                    Transform.Position = LerpVector3(Transform.Position, _targetPosition, t);

                if (SyncRotation)
                    Transform.Rotation = LerpRotation(Transform.Rotation, _targetRotation, t);

                if (SyncScale)
                    Transform.Scale = LerpVector3(Transform.Scale, _targetScale, t);
            }
        }

        void ApplyPredictionCorrection()
        {
            if (!EnableClientPrediction || !_hasReconcile || _reconcilePos == null) return;
            float t = Math.Clamp(PredictionCorrectionSpeed * Time.deltaTime, 0f, 1f);
            if (SyncPosition)
                Transform.Position = LerpVector3(Transform.Position, _reconcilePos, t);
            if (SyncRotation && _reconcileRot != null)
                Transform.Rotation = LerpRotation(Transform.Rotation, _reconcileRot, t);
            if (SyncScale && _reconcileScale != null)
                Transform.Scale = LerpVector3(Transform.Scale, _reconcileScale, t);

            if (Dist(Transform.Position, _reconcilePos) < PositionThreshold * 2)
            {
                _reconcilePos = null;
                _reconcileRot = null;
                _reconcileScale = null;
                _hasReconcile = false;
            }
        }

        /// <summary>Server broadcast calls this: true when the transform moved past thresholds and the send interval elapsed.</summary>
        internal bool ConsumeShouldSend()
        {
            float interval = SyncRate > 0.1f ? 1f / SyncRate : 0.05f;
            if (!_forceSend && _sendTimer < interval) return false;

            var pos = Transform.Position;
            var rot = Transform.Rotation;
            double dp = Dist(pos, _lastSentPosition);
            double dr = Math.Abs(DeltaAngle(rot.X, _lastSentRotation.X))
                + Math.Abs(DeltaAngle(rot.Y, _lastSentRotation.Y))
                + Math.Abs(DeltaAngle(rot.Z, _lastSentRotation.Z));

            bool dirty = _forceSend
                || (SyncPosition && dp >= PositionThreshold)
                || (SyncRotation && dr >= RotationThreshold);

            if (!dirty) return false;

            _forceSend = false;
            _sendTimer = 0f;
            _lastSentPosition = pos;
            _lastSentRotation = rot;
            _lastSentScale = Transform.Scale;
            return true;
        }

        /// <summary>Flags for delta format v3: bit0 pos, bit1 rot, bit2 scale.</summary>
        internal byte ComputeDeltaFlags()
        {
            byte flags = 0;
            var pos = Transform.Position;
            var rot = Transform.Rotation;
            var scale = Transform.Scale;
            if (!SyncPosition || Dist(pos, _lastSentPosition) >= PositionThreshold || _forceSend)
                flags |= 1;
            if (!SyncRotation || Math.Abs(DeltaAngle(rot.X, _lastSentRotation.X))
                + Math.Abs(DeltaAngle(rot.Y, _lastSentRotation.Y))
                + Math.Abs(DeltaAngle(rot.Z, _lastSentRotation.Z)) >= RotationThreshold || _forceSend)
                flags |= 2;
            if (SyncScale && (Dist(scale, _lastSentScale) >= PositionThreshold || _forceSend))
                flags |= 4;
            if (!SyncScale) { /* scale not synced */ }
            else if ((flags & 4) == 0 && _forceSend) flags |= 4;
            // Always send something on force
            if (_forceSend) flags = (byte)(1 | 2 | (SyncScale ? 4 : 0));
            if (flags == 0 && SyncPosition) flags = 1;
            return flags;
        }

        internal void MarkSerialized(Vector3 pos, Vector3 rot, Vector3 scale)
        {
            _lastSentPosition = pos;
            _lastSentRotation = rot;
            _lastSentScale = scale;
            _forceSend = false;
            _sendTimer = 0f;
        }

        static double Dist(Vector3 a, Vector3 b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        static double DeltaAngle(double a, double b)
        {
            double d = ((b - a + 540) % 360) - 180;
            return d;
        }

        internal void SetTargetState(Vector3 position, Vector3 rotation, Vector3 scale)
        {
            _targetPosition = position;
            _targetRotation = rotation;
            _targetScale = scale;
            _hasTarget = true;
        }

        /// <summary>Apply authoritative server pose onto a predicting local owner.</summary>
        internal void ReconcileFromServer(Vector3 position, Vector3 rotation, Vector3 scale)
        {
            if (!EnableClientPrediction) return;
            double err = Dist(Transform.Position, position);
            if (err >= PredictionSnapThreshold)
            {
                if (SyncPosition) Transform.Position = position;
                if (SyncRotation) Transform.Rotation = rotation;
                if (SyncScale) Transform.Scale = scale;
                _reconcilePos = null;
                _reconcileRot = null;
                _reconcileScale = null;
                _hasReconcile = false;
            }
            else
            {
                _reconcilePos = position;
                _reconcileRot = rotation;
                _reconcileScale = scale;
                _hasReconcile = true;
            }
        }

        private static Vector3 LerpVector3(Vector3 a, Vector3 b, float t)
        {
            return new Vector3(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t);
        }

        private static Vector3 LerpRotation(Vector3 a, Vector3 b, float t)
        {
            return new Vector3(
                LerpAngle(a.X, b.X, t),
                LerpAngle(a.Y, b.Y, t),
                LerpAngle(a.Z, b.Z, t));
        }

        private static double LerpAngle(double a, double b, float t)
        {
            double diff = ((b - a + 540) % 360) - 180;
            return a + diff * t;
        }
    }
}

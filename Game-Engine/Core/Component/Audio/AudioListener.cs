#nullable enable
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Audio listener component — represents the "ears" in the scene.
    /// Typically attached to the main camera's GameObject.
    /// Only one AudioListener should be active at a time.
    /// </summary>
    [ComponentCategory("Audio")]
    public sealed class AudioListener : Behavior
    {
        /// <summary>Master volume for this listener (0..1).</summary>
        [Persist] public float Volume { get; set; } = 1f;

        SN.Vector3 _lastPosition;
        internal void ShiftCachedWorld(SN.Vector3 delta) => _lastPosition += delta;
        bool _hasLastPosition;
        SN.Vector3 _velocity;

        /// <summary>World-space velocity estimated from frame-to-frame movement (used for Doppler).</summary>
        public SN.Vector3 Velocity => _velocity;

        public override void OnEnable()
        {
            base.OnEnable();
            _hasLastPosition = false;
            _velocity = SN.Vector3.Zero;
            AudioManager.SetListener(this);
        }

        public override void OnDisable()
        {
            AudioManager.ClearListener(this);
            base.OnDisable();
        }

        public override void Update()
        {
            var pos = GetWorldPosition();
            float dt = Time.deltaTime;
            if (!_hasLastPosition)
            {
                _lastPosition = pos;
                _hasLastPosition = true;
                return;
            }
            if (dt <= 1e-5f) return;

            var raw = (pos - _lastPosition) / dt;
            _lastPosition = pos;
            if (!float.IsFinite(raw.LengthSquared()) || raw.LengthSquared() > 500f * 500f)
                raw = SN.Vector3.Zero;
            _velocity = SN.Vector3.Lerp(_velocity, raw, 0.5f);
        }

        /// <summary>Get world position of this listener.</summary>
        public SN.Vector3 GetWorldPosition() => Transform.WorldPosition;

        /// <summary>Get world-space right direction for stereo panning.</summary>
        public SN.Vector3 GetWorldRight() => Transform.Right;

        /// <summary>Get world-space forward direction.</summary>
        public SN.Vector3 GetWorldForward() => Transform.Forward;
    }
}

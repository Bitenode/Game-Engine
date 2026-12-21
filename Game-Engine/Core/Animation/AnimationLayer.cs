#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Animation
{
    /// <summary>How a layer combines with the layers below it.</summary>
    public enum AnimationLayerBlendMode : byte
    {
        /// <summary>Replace the lower layers' pose, scaled by the layer weight.</summary>
        Override,
        /// <summary>Add the layer's motion (relative to its first frame) onto the lower layers.</summary>
        Additive
    }

    /// <summary>Per-state playback position inside a layer.</summary>
    internal struct AnimPlayhead
    {
        /// <summary>Normalized time (wrapped to [0,1) for looping motions).</summary>
        public float N;
        /// <summary>Unwrapped normalized time since the state was entered.</summary>
        public float Elapsed;
        /// <summary>Normalized time at the start of the last advance.</summary>
        public float PrevN;
        /// <summary>Loop boundaries crossed during the last advance.</summary>
        public int Wraps;
        /// <summary>True until the first advance after entering, so events at t=0 fire.</summary>
        public bool JustEntered;

        public static AnimPlayhead Enter(float normalized = 0f)
            => new() { N = normalized, Elapsed = normalized, PrevN = normalized, JustEntered = true };
    }

    /// <summary>
    /// Animator layer — its own state machine (states + transitions + current state) composited over
    /// the layers below with a weight, blend mode and optional bone mask. Layer 0 is the base layer.
    /// </summary>
    public sealed class AnimationLayer
    {
        public string Name { get; set; } = "Base Layer";

        /// <summary>Blend weight for this layer (0 = inactive, 1 = full). Ignored for the base layer.</summary>
        public float Weight { get; set; } = 1f;

        public AnimationLayerBlendMode BlendMode { get; set; } = AnimationLayerBlendMode.Override;

        /// <summary>Shorthand for <see cref="BlendMode"/> == Additive.</summary>
        public bool IsAdditive
        {
            get => BlendMode == AnimationLayerBlendMode.Additive;
            set => BlendMode = value ? AnimationLayerBlendMode.Additive : AnimationLayerBlendMode.Override;
        }

        /// <summary>Bone names this layer affects. Empty = all bones.</summary>
        public List<string> MaskBones { get; set; } = new();

        /// <summary>When true, each masked bone also includes all of its descendants (needs a skeleton).</summary>
        public bool MaskIncludeDescendants { get; set; } = true;

        /// <summary>State entered when the layer starts.</summary>
        public string DefaultStateName { get; set; } = "";

        public Dictionary<string, AnimState> States { get; } = new(StringComparer.Ordinal);
        public List<AnimTransition> Transitions { get; } = new();

        // ── Runtime playback ──
        public AnimState? CurrentState { get; internal set; }
        public AnimState? NextState { get; internal set; }
        public bool IsBlending { get; internal set; }
        /// <summary>Crossfade progress 0..1 towards <see cref="NextState"/>.</summary>
        public float BlendFactor { get; internal set; }
        internal float BlendDuration;
        internal AnimPlayhead Current;
        internal AnimPlayhead Next;

        /// <summary>Normalized time of the current state (wrapped for looping motions).</summary>
        public float NormalizedTime => Current.N;

        // Mask cache (resolved bone indices)
        internal bool[]? MaskCache;
        internal int MaskCacheBones = -1;
        internal int MaskCacheVersion = -1;
        internal int MaskVersion;

        /// <summary>Call after editing <see cref="MaskBones"/> in place.</summary>
        public void InvalidateMask() => MaskVersion++;

        public bool HasMask => MaskBones.Count > 0;

        /// <summary>Deep copy of the definition (states/transitions cloned; clips shared). Playback is not copied.</summary>
        public AnimationLayer CloneDefinition()
        {
            var l = new AnimationLayer
            {
                Name = Name,
                Weight = Weight,
                BlendMode = BlendMode,
                MaskBones = new List<string>(MaskBones),
                MaskIncludeDescendants = MaskIncludeDescendants,
                DefaultStateName = DefaultStateName
            };
            foreach (var (name, s) in States) l.States[name] = s.Clone();
            foreach (var t in Transitions) l.Transitions.Add(t.Clone());
            return l;
        }
    }
}

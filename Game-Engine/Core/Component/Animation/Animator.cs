#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Game_Engine.Core.Animation;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    // ── Interpolation ──

    /// <summary>How keyframes are interpolated between.</summary>
    public enum InterpMode : byte
    {
        Linear,
        EaseIn,
        EaseOut,
        EaseInOut,
        CubicBezier,
        Step
    }

    // ── Keyframe ──

    /// <summary>Keyframe for animation: time + value + interpolation.</summary>
    public struct AnimKeyframe
    {
        public float Time;
        public float Value;
        public InterpMode Interpolation;
        /// <summary>Incoming tangent (slope) for CubicBezier.</summary>
        public float InTangent;
        /// <summary>Outgoing tangent (slope) for CubicBezier.</summary>
        public float OutTangent;

        public AnimKeyframe(float time, float value)
        {
            Time = time; Value = value;
            Interpolation = InterpMode.Linear;
            InTangent = 0f; OutTangent = 0f;
        }

        public AnimKeyframe(float time, float value, InterpMode interp, float inTan = 0f, float outTan = 0f)
        {
            Time = time; Value = value;
            Interpolation = interp;
            InTangent = inTan; OutTangent = outTan;
        }
    }

    // ── Animation Clip ──

    /// <summary>
    /// Animation clip asset — a collection of property tracks with keyframes.
    /// Each track targets a property path (e.g., "Transform.Position.X").
    /// </summary>
    public sealed class AnimationClip
    {
        public string Name { get; set; } = "New Clip";
        public float Duration { get; set; } = 1f;
        public bool Loop { get; set; } = true;

        /// <summary>Property path -> keyframes (sorted by time).</summary>
        public Dictionary<string, List<AnimKeyframe>> Tracks { get; set; } = new();

        /// <summary>Events that fire at specific times during playback.</summary>
        public List<AnimationEvent> Events { get; set; } = new();

        /// <summary>Add an event at the specified time.</summary>
        public void AddEvent(float time, string methodName, string stringParam = "", float floatParam = 0f, int intParam = 0)
        {
            Events.Add(new AnimationEvent
            {
                Time = time,
                MethodName = methodName,
                StringParam = stringParam,
                FloatParam = floatParam,
                IntParam = intParam
            });
            Events.Sort((a, b) => a.Time.CompareTo(b.Time));
        }

        /// <summary>Remove all events at the specified time.</summary>
        public bool RemoveEvent(float time)
        {
            int removed = Events.RemoveAll(e => MathF.Abs(e.Time - time) < 0.001f);
            return removed > 0;
        }

        // ── Keyframe management ──

        /// <summary>Add or replace a keyframe on a property track.</summary>
        public void SetKey(string propertyPath, float time, float value,
                           InterpMode interp = InterpMode.Linear,
                           float inTan = 0f, float outTan = 0f)
        {
            if (!Tracks.TryGetValue(propertyPath, out var keys))
            {
                keys = new List<AnimKeyframe>();
                Tracks[propertyPath] = keys;
            }

            var kf = new AnimKeyframe(time, value, interp, inTan, outTan);

            for (int i = 0; i < keys.Count; i++)
            {
                if (MathF.Abs(keys[i].Time - time) < 0.001f)
                {
                    keys[i] = kf;
                    return;
                }
            }

            keys.Add(kf);
            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        }

        /// <summary>Remove a keyframe at the given time on a track.</summary>
        public bool RemoveKey(string propertyPath, float time)
        {
            if (!Tracks.TryGetValue(propertyPath, out var keys)) return false;
            int idx = keys.FindIndex(k => MathF.Abs(k.Time - time) < 0.001f);
            if (idx < 0) return false;
            keys.RemoveAt(idx);
            if (keys.Count == 0) Tracks.Remove(propertyPath);
            return true;
        }

        /// <summary>Get a read-only copy of keyframes for a track.</summary>
        public IReadOnlyList<AnimKeyframe>? GetKeyframes(string propertyPath)
            => Tracks.TryGetValue(propertyPath, out var keys) ? keys : null;

        /// <summary>Remove an entire property track.</summary>
        public bool RemoveTrack(string propertyPath) => Tracks.Remove(propertyPath);

        /// <summary>Get all property paths that have tracks.</summary>
        public IEnumerable<string> TrackPaths => Tracks.Keys;

        // ── Sampling ──

        /// <summary>Sample a track at the given time respecting interpolation modes.</summary>
        public float Sample(string propertyPath, float time)
        {
            if (!Tracks.TryGetValue(propertyPath, out var keys) || keys.Count == 0)
                return 0f;

            if (keys.Count == 1) return keys[0].Value;

            if (time <= keys[0].Time) return keys[0].Value;
            if (time >= keys[^1].Time) return keys[^1].Value;

            for (int i = 0; i < keys.Count - 1; i++)
            {
                var k0 = keys[i];
                var k1 = keys[i + 1];
                if (time >= k0.Time && time <= k1.Time)
                {
                    float segDur = k1.Time - k0.Time;
                    if (segDur < 1e-6f) return k0.Value;
                    float t = (time - k0.Time) / segDur;

                    return k0.Interpolation switch
                    {
                        InterpMode.Step => k0.Value,
                        InterpMode.EaseIn => Lerp(k0.Value, k1.Value, t * t),
                        InterpMode.EaseOut => Lerp(k0.Value, k1.Value, 1f - (1f - t) * (1f - t)),
                        InterpMode.EaseInOut => Lerp(k0.Value, k1.Value, SmoothStep(t)),
                        InterpMode.CubicBezier => CubicHermite(k0.Value, k0.OutTangent * segDur,
                                                                k1.Value, k1.InTangent * segDur, t),
                        _ => Lerp(k0.Value, k1.Value, t), // Linear
                    };
                }
            }

            return keys[^1].Value;
        }

        static float Lerp(float a, float b, float t) => a + (b - a) * t;
        static float SmoothStep(float t) => t * t * (3f - 2f * t);
        static float CubicHermite(float p0, float m0, float p1, float m1, float t)
        {
            float t2 = t * t, t3 = t2 * t;
            return (2f * t3 - 3f * t2 + 1f) * p0
                 + (t3 - 2f * t2 + t) * m0
                 + (-2f * t3 + 3f * t2) * p1
                 + (t3 - t2) * m1;
        }
    }

    // ── Parameters & conditions ──

    /// <summary>Type of an Animator parameter.</summary>
    public enum AnimatorParameterType : byte
    {
        Float,
        Int,
        Bool,
        /// <summary>A bool that is reset automatically when a transition consumes it.</summary>
        Trigger
    }

    /// <summary>Declared Animator parameter (name, type and default value). Values live in the Animator at runtime.</summary>
    public sealed class AnimatorParameter
    {
        public string Name { get; set; } = "";
        public AnimatorParameterType Type { get; set; } = AnimatorParameterType.Float;
        public float DefaultFloat { get; set; }
        public int DefaultInt { get; set; }
        public bool DefaultBool { get; set; }

        public AnimatorParameter Clone() => (AnimatorParameter)MemberwiseClone();
    }

    /// <summary>Comparison performed by an <see cref="AnimCondition"/>.</summary>
    public enum AnimConditionMode : byte
    {
        /// <summary>Bool parameter is true (numeric: non-zero).</summary>
        If,
        /// <summary>Bool parameter is false (numeric: zero).</summary>
        IfNot,
        /// <summary>Float/int parameter &gt; threshold.</summary>
        Greater,
        /// <summary>Float/int parameter &lt; threshold.</summary>
        Less,
        /// <summary>Int (or float) parameter == threshold.</summary>
        Equals,
        /// <summary>Int (or float) parameter != threshold.</summary>
        NotEquals,
        /// <summary>Trigger is set; it is reset when the transition fires.</summary>
        Trigger,
        /// <summary>
        /// Condition migrated from the pre-v2 single-condition transition: a bool parameter must equal
        /// <see cref="AnimCondition.LegacyBool"/> (and is reset when the transition fires); a float/int
        /// parameter must be &gt;= threshold.
        /// </summary>
        Legacy
    }

    /// <summary>One condition of a transition. All conditions of a transition must pass (AND).</summary>
    public sealed class AnimCondition
    {
        public string Parameter { get; set; } = "";
        public AnimConditionMode Mode { get; set; } = AnimConditionMode.If;
        public float Threshold { get; set; }
        /// <summary>Expected bool value for <see cref="AnimConditionMode.Legacy"/> conditions.</summary>
        public bool LegacyBool { get; set; } = true;

        public AnimCondition() { }

        public AnimCondition(string parameter, AnimConditionMode mode, float threshold = 0f)
        {
            Parameter = parameter;
            Mode = mode;
            Threshold = threshold;
        }

        public AnimCondition Clone() => (AnimCondition)MemberwiseClone();

        public override string ToString()
        {
            string th = Threshold.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            return Mode switch
            {
                AnimConditionMode.If => Parameter,
                AnimConditionMode.IfNot => "!" + Parameter,
                AnimConditionMode.Greater => $"{Parameter} > {th}",
                AnimConditionMode.Less => $"{Parameter} < {th}",
                AnimConditionMode.Equals => $"{Parameter} == {th}",
                AnimConditionMode.NotEquals => $"{Parameter} != {th}",
                AnimConditionMode.Trigger => Parameter + " (trigger)",
                _ => LegacyBool ? Parameter : "!" + Parameter,
            };
        }
    }

    // ── State Machine Types ──

    /// <summary>Animation state machine transition.</summary>
    public sealed class AnimTransition
    {
        /// <summary><see cref="FromState"/> value for transitions that can fire from any state of the layer.</summary>
        public const string AnyState = "*";

        public string FromState { get; set; } = "";
        public string ToState { get; set; } = "";

        /// <summary>
        /// Pre-v2 single condition (parameter name). Kept for source/data compatibility: it is migrated
        /// into <see cref="Conditions"/> as a <see cref="AnimConditionMode.Legacy"/> condition when the
        /// transition is added or evaluated.
        /// </summary>
        public string Condition { get; set; } = "";
        public float ConditionValue { get; set; } = 1f;
        public bool BoolCondition { get; set; } = true;

        /// <summary>Conditions that must all be true (AND) for the transition to fire.</summary>
        public List<AnimCondition> Conditions { get; set; } = new();

        public float TransitionDuration { get; set; } = 0.2f;
        public bool HasExitTime { get; set; } = false;
        public float ExitTime { get; set; } = 0.9f;

        public bool IsAnyState =>
            FromState == AnyState || string.Equals(FromState, "Any State", StringComparison.OrdinalIgnoreCase);

        /// <summary>Move the legacy single condition into <see cref="Conditions"/>. Returns true when something migrated.</summary>
        public bool MigrateLegacyCondition()
        {
            if (string.IsNullOrEmpty(Condition)) return false;
            if (Conditions.Count == 0)
            {
                Conditions.Add(new AnimCondition
                {
                    Parameter = Condition,
                    Mode = AnimConditionMode.Legacy,
                    Threshold = ConditionValue,
                    LegacyBool = BoolCondition
                });
            }
            Condition = "";
            return true;
        }

        public AnimTransition Clone()
        {
            var t = (AnimTransition)MemberwiseClone();
            t.Conditions = new List<AnimCondition>(Conditions.Count);
            foreach (var c in Conditions) t.Conditions.Add(c.Clone());
            return t;
        }

        /// <summary>Short label, e.g. "Speed > 0.1 && Grounded" or "exit@0.9".</summary>
        public string Summary()
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Condition)) parts.Add(Condition);
            foreach (var c in Conditions) parts.Add(c.ToString());
            if (HasExitTime) parts.Add($"exit@{ExitTime.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
            return string.Join(" && ", parts);
        }
    }

    /// <summary>Animation state in the state machine. Its motion is a clip (property and/or bone) or a blend tree.</summary>
    public sealed class AnimState
    {
        public string Name { get; set; } = "";
        public AnimationClip? Clip { get; set; }
        /// <summary>Optional bone animation clip (for skeletal animation).</summary>
        public BoneAnimationClip? BoneClip { get; set; }
        /// <summary>When set, the state's motion is this blend tree (Clip/BoneClip are ignored).</summary>
        public BlendTree? BlendTree { get; set; }
        public float Speed { get; set; } = 1f;
        /// <summary>Editor position for state machine graph.</summary>
        public SN.Vector2 EditorPosition { get; set; }

        public bool IsBlendTree => BlendTree != null;

        public AnimState Clone() => new()
        {
            Name = Name,
            Clip = Clip,
            BoneClip = BoneClip,
            BlendTree = BlendTree?.Clone(),
            Speed = Speed,
            EditorPosition = EditorPosition
        };
    }

    /// <summary>Animation event that fires a callback at a specific time in a clip.</summary>
    public sealed class AnimationEvent
    {
        /// <summary>Time in seconds when this event fires.</summary>
        public float Time { get; set; }
        /// <summary>Name of the method to invoke on sibling Behaviors.</summary>
        public string MethodName { get; set; } = "";
        /// <summary>Optional string parameter.</summary>
        public string StringParam { get; set; } = "";
        /// <summary>Optional float parameter.</summary>
        public float FloatParam { get; set; }
        /// <summary>Optional int parameter.</summary>
        public int IntParam { get; set; }

        public AnimationEvent Clone() => (AnimationEvent)MemberwiseClone();
    }

    /// <summary>Opaque copy of an Animator's state machine definition (used for editor undo).</summary>
    public sealed class AnimatorSnapshot
    {
        internal List<AnimationLayer> Layers = new();
        internal List<AnimatorParameter> Parameters = new();
        internal string DefaultStateName = "";
        internal bool ApplyRootMotion;
        internal string RootBoneName = "";
        internal float RootMotionScale = 1f;
        internal bool RootMotionIncludeY;
    }

    // ── Animator Component ──

    /// <summary>
    /// Animator component — drives animation playback using layered state machines.
    /// States play a clip or a blend tree; transitions fire when all their conditions pass;
    /// extra layers override/add onto the base layer (optionally masked to some bones);
    /// root motion can move the GameObject.
    /// </summary>
    [ComponentCategory("Animation")]
    public sealed class Animator : Behavior
    {
        // ── Configuration ──
        [Persist] public bool PlayOnAwake { get; set; } = true;
        [Persist] public float Speed { get; set; } = 1f;

        /// <summary>Move the GameObject by the root bone's animated translation (the pose keeps the root in place).</summary>
        [Persist] public bool ApplyRootMotion { get; set; }
        /// <summary>Root bone name. Empty = the skeleton's first root bone (or bone 0).</summary>
        [Persist] public string RootBoneName { get; set; } = "";
        /// <summary>Multiplier from bone units to GameObject units (e.g. 0.01 for centimetre rigs).</summary>
        [Persist] public float RootMotionScale { get; set; } = 1f;
        /// <summary>Also extract vertical root motion (otherwise the root keeps its animated height).</summary>
        [Persist] public bool RootMotionIncludeY { get; set; }

        // ── Persisted state machine data ──
        // These are exposed so the Animation Panel and serialization can access them.
        [Persist, HideInInspector] public List<AnimStateDTO> StateList { get; set; } = new();
        [Persist, HideInInspector] public List<AnimTransitionDTO> TransitionList { get; set; } = new();
        /// <summary>Default state of the base layer.</summary>
        [Persist, HideInInspector] public string DefaultStateName { get; set; } = "";
        /// <summary>JSON list of <see cref="AnimLayerDTO"/> (empty when there is only a default base layer).</summary>
        [Persist, HideInInspector] public string LayersJson { get; set; } = "";
        /// <summary>JSON list of <see cref="AnimParameterDTO"/>.</summary>
        [Persist, HideInInspector] public string ParametersJson { get; set; } = "";

        /// <summary>Current persisted state machine format (transition DTO version).</summary>
        public const int StateMachineFormatVersion = 2;

        // Runtime state machine (built from persisted data or API)
        private readonly List<AnimationLayer> _layers = new() { new AnimationLayer() };
        private readonly List<AnimatorParameter> _parameters = new();
        private readonly Dictionary<string, float> _floatParams = new();
        private readonly Dictionary<string, bool> _boolParams = new();
        private readonly Dictionary<string, int> _intParams = new();

        private bool _built;
        private bool _paramsSeeded;
        private bool _playing = true;
        private string? _recoverAttemptedFor;

        private Dictionary<string, AnimState> _states => _layers[0].States;
        private List<AnimTransition> _transitions => _layers[0].Transitions;

        /// <summary>Bumped when the definition is rebuilt from data or restored (editor UIs refresh on change).</summary>
        public int DefinitionVersion { get; private set; }

        /// <summary>Current animation state name (base layer).</summary>
        public string? CurrentStateName => _layers[0].CurrentState?.Name;

        /// <summary>Playback time of the base layer's current state, in seconds.</summary>
        public float StateTime
        {
            get
            {
                float d = CurrentDuration;
                return d > 1e-5f ? _layers[0].Current.N * d : 0f;
            }
            set
            {
                float d = CurrentDuration;
                var L = _layers[0];
                if (d <= 1e-5f) { L.Current.N = 0f; return; }
                float n = value / d;
                if (L.CurrentState != null && StateLoops(L.CurrentState)) n -= MathF.Floor(n);
                L.Current.N = n;
                L.Current.Elapsed = value / d;
                L.Current.PrevN = n;
            }
        }

        /// <summary>Duration of the active motion of the base layer (seconds; blend trees: weighted cycle length).</summary>
        public float CurrentDuration
        {
            get
            {
                EnsureBuilt();
                var s = _layers[0].CurrentState;
                return s != null ? StateDuration(s) : 0f;
            }
        }

        /// <summary>Normalized time of the base layer's current state (wrapped for looping motions).</summary>
        public float NormalizedTime => _layers[0].Current.N;

        /// <summary>Read-only access to the base layer's runtime states.</summary>
        public IReadOnlyDictionary<string, AnimState> States { get { EnsureBuilt(); return _states; } }
        /// <summary>Read-only access to the base layer's runtime transitions.</summary>
        public IReadOnlyList<AnimTransition> Transitions { get { EnsureBuilt(); return _transitions; } }

        /// <summary>All layers (index 0 = base layer).</summary>
        public IReadOnlyList<AnimationLayer> Layers { get { EnsureBuilt(); return _layers; } }
        public int LayerCount { get { EnsureBuilt(); return _layers.Count; } }

        /// <summary>Declared parameters (with defaults).</summary>
        public IReadOnlyList<AnimatorParameter> Parameters { get { EnsureBuilt(); return _parameters; } }

        /// <summary>The currently active clip (from the base layer's current state).</summary>
        public AnimationClip? CurrentClip
        {
            get
            {
                EnsureBuilt();
                return _layers[0].CurrentState?.Clip;
            }
        }

        /// <summary>Current bone poses (sampled each frame for skeletal animation). Null if no bone clip.</summary>
        public BonePose[]? CurrentBonePose
        {
            get => _currentBonePose;
            set
            {
                if (value == null && _currentBonePose == null) return;
                _currentBonePose = value;
                PoseVersion++;
            }
        }
        BonePose[]? _currentBonePose;

        /// <summary>
        /// Bumped whenever the pose changes. Skinned renderers re-solve bone matrices only
        /// when this moves. Call <see cref="MarkPoseChanged"/> after editing poses in place.
        /// </summary>
        public int PoseVersion { get; private set; }

        public void MarkPoseChanged() => PoseVersion++;

        /// <summary>Root motion applied to the Transform during the last <see cref="Evaluate"/> (parent space).</summary>
        public SN.Vector3 LastRootMotionDelta { get; private set; }

        // Pose buffers (reused every frame)
        BonePose[]? _finalPose, _layerPose, _tmpPose, _scratchPose, _refPose;
        float[]? _accWeights;
        readonly Dictionary<BoneAnimationClip, (int tracks, int count)> _boneCounts = new();

        // Property buffers
        readonly Dictionary<string, float> _propFinal = new();
        readonly Dictionary<string, float> _propLayer = new();
        readonly Dictionary<string, float> _propTmp = new();
        readonly Dictionary<string, float> _propRef = new();
        readonly Dictionary<string, float> _propWeights = new();

        // Root motion accumulation for the current frame (root-bone space)
        SN.Vector3 _rootDelta;

        // Skeleton lookup
        SkinnedMeshRenderer? _smr;
        int _smrRetry;

        /// <summary>Bone clip on the current base-layer state, if any.</summary>
        public BoneAnimationClip? CurrentBoneClip
        {
            get
            {
                EnsureBuilt();
                return _layers[0].CurrentState?.BoneClip;
            }
        }

        /// <summary>Rebuild runtime state machine from DTOs if not yet built (needed in editor).</summary>
        public void EnsureBuilt()
        {
            if (_built) return;
            if (StateList.Count > 0 || TransitionList.Count > 0
                || !string.IsNullOrWhiteSpace(LayersJson) || !string.IsNullOrWhiteSpace(ParametersJson))
                RebuildFromDTO();
            else
                TryRecoverStatesFromModel();
        }

        /// <summary>Mark the runtime definition as authoritative (it is what <see cref="SyncToDTO"/> writes).</summary>
        void Touch()
        {
            EnsureBuilt();
            _built = true;
        }

        AnimationLayer? LayerAt(int layer) => layer >= 0 && layer < _layers.Count ? _layers[layer] : null;

        // ── State Machine API ──

        /// <summary>Add a state with an animation clip.</summary>
        public void AddState(string name, AnimationClip clip, float speed = 1f, int layer = 0)
            => AddState(new AnimState { Name = name, Clip = clip, Speed = speed }, layer);

        /// <summary>Add a state with a bone animation clip (skeletal animation).</summary>
        public void AddState(string name, BoneAnimationClip boneClip, float speed = 1f, int layer = 0)
            => AddState(new AnimState { Name = name, BoneClip = boneClip, Speed = speed }, layer);

        /// <summary>Add a state with both property and bone animation clips.</summary>
        public void AddState(string name, AnimationClip? clip, BoneAnimationClip? boneClip, float speed = 1f, int layer = 0)
            => AddState(new AnimState { Name = name, Clip = clip, BoneClip = boneClip, Speed = speed }, layer);

        /// <summary>Add a state whose motion is a blend tree.</summary>
        public void AddBlendTreeState(string name, BlendTree tree, float speed = 1f, int layer = 0)
            => AddState(new AnimState { Name = name, BlendTree = tree, Speed = speed }, layer);

        /// <summary>Add (or replace) a state on a layer. The first state of a layer becomes its current state.</summary>
        public void AddState(AnimState state, int layer = 0)
        {
            Touch();
            var L = LayerAt(layer);
            if (L == null || string.IsNullOrEmpty(state.Name)) return;
            L.States[state.Name] = state;
            if (L.CurrentState == null || L.CurrentState.Name == state.Name)
            {
                L.CurrentState = state;
                L.Current = AnimPlayhead.Enter();
            }
        }

        /// <summary>Remove a state by name (and every transition touching it).</summary>
        public bool RemoveState(string name, int layer = 0)
        {
            Touch();
            var L = LayerAt(layer);
            if (L == null || !L.States.Remove(name)) return false;
            L.Transitions.RemoveAll(t => t.FromState == name || t.ToState == name);
            if (L.NextState?.Name == name) { L.NextState = null; L.IsBlending = false; }
            if (L.CurrentState?.Name == name)
            {
                L.CurrentState = L.States.Values.FirstOrDefault();
                L.Current = AnimPlayhead.Enter();
            }
            if (layer == 0 && DefaultStateName == name) DefaultStateName = "";
            if (L.DefaultStateName == name) L.DefaultStateName = "";
            return true;
        }

        /// <summary>Rename a state and update transitions / defaults that reference it.</summary>
        public bool RenameState(string oldName, string newName, int layer = 0)
        {
            Touch();
            var L = LayerAt(layer);
            if (L == null || string.IsNullOrWhiteSpace(newName) || L.States.ContainsKey(newName)) return false;
            if (!L.States.Remove(oldName, out var state)) return false;
            state.Name = newName;
            L.States[newName] = state;
            foreach (var t in L.Transitions)
            {
                if (t.FromState == oldName) t.FromState = newName;
                if (t.ToState == oldName) t.ToState = newName;
            }
            if (layer == 0 && DefaultStateName == oldName) DefaultStateName = newName;
            if (L.DefaultStateName == oldName) L.DefaultStateName = newName;
            return true;
        }

        /// <summary>Add a transition between states (legacy single conditions are migrated).</summary>
        public void AddTransition(AnimTransition transition, int layer = 0)
        {
            Touch();
            var L = LayerAt(layer);
            if (L == null) return;
            transition.MigrateLegacyCondition();
            L.Transitions.Add(transition);
        }

        /// <summary>Remove a specific transition (from whichever layer owns it).</summary>
        public bool RemoveTransition(AnimTransition transition)
        {
            Touch();
            foreach (var L in _layers)
                if (L.Transitions.Remove(transition)) return true;
            return false;
        }

        // ── Layer API ──

        /// <summary>Add a layer on top of the existing ones. Returns its index.</summary>
        public int AddLayer(string name, float weight = 1f, AnimationLayerBlendMode blendMode = AnimationLayerBlendMode.Override)
        {
            Touch();
            _layers.Add(new AnimationLayer { Name = string.IsNullOrWhiteSpace(name) ? $"Layer {_layers.Count}" : name, Weight = weight, BlendMode = blendMode });
            return _layers.Count - 1;
        }

        /// <summary>Remove a layer (the base layer cannot be removed).</summary>
        public bool RemoveLayer(int index)
        {
            Touch();
            if (index <= 0 || index >= _layers.Count) return false;
            _layers.RemoveAt(index);
            return true;
        }

        public int GetLayerIndex(string name)
        {
            EnsureBuilt();
            for (int i = 0; i < _layers.Count; i++)
                if (string.Equals(_layers[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public float GetLayerWeight(int layer) { EnsureBuilt(); return LayerAt(layer)?.Weight ?? 0f; }

        public void SetLayerWeight(int layer, float weight)
        {
            EnsureBuilt();
            var L = LayerAt(layer);
            if (L != null) L.Weight = Math.Clamp(weight, 0f, 1f);
        }

        /// <summary>Set the bone mask of a layer (bone names; empty = all bones).</summary>
        public void SetLayerMask(int layer, IEnumerable<string>? boneNames, bool includeDescendants = true)
        {
            Touch();
            var L = LayerAt(layer);
            if (L == null) return;
            L.MaskBones = boneNames?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList() ?? new List<string>();
            L.MaskIncludeDescendants = includeDescendants;
            L.InvalidateMask();
        }

        public string? GetCurrentStateName(int layer) { EnsureBuilt(); return LayerAt(layer)?.CurrentState?.Name; }

        public IReadOnlyDictionary<string, AnimState>? GetLayerStates(int layer) { EnsureBuilt(); return LayerAt(layer)?.States; }

        public IReadOnlyList<AnimTransition>? GetLayerTransitions(int layer) { EnsureBuilt(); return LayerAt(layer)?.Transitions; }

        // ── Parameter API ──
        public void SetFloat(string name, float value) => _floatParams[name] = value;
        public float GetFloat(string name) => _floatParams.TryGetValue(name, out var v) ? v : 0f;
        public void SetBool(string name, bool value) => _boolParams[name] = value;
        public bool GetBool(string name) => _boolParams.TryGetValue(name, out var v) && v;
        public void SetInt(string name, int value) => _intParams[name] = value;
        public int GetInt(string name) => _intParams.TryGetValue(name, out var v) ? v : 0;
        public void SetTrigger(string name) => _boolParams[name] = true;
        public void ResetTrigger(string name) => _boolParams[name] = false;

        public IReadOnlyDictionary<string, float> FloatParams => _floatParams;
        public IReadOnlyDictionary<string, bool> BoolParams => _boolParams;
        public IReadOnlyDictionary<string, int> IntParams => _intParams;

        /// <summary>Declare a parameter (returns the existing one when the name is taken).</summary>
        public AnimatorParameter AddParameter(string name, AnimatorParameterType type)
        {
            Touch();
            var existing = GetParameter(name);
            if (existing != null) return existing;
            var p = new AnimatorParameter { Name = name, Type = type };
            _parameters.Add(p);
            SeedParameter(p, overwrite: false);
            return p;
        }

        public bool RemoveParameter(string name)
        {
            Touch();
            return _parameters.RemoveAll(p => p.Name == name) > 0;
        }

        public AnimatorParameter? GetParameter(string name)
        {
            EnsureBuilt();
            foreach (var p in _parameters)
                if (p.Name == name) return p;
            return null;
        }

        /// <summary>Reset every declared parameter to its default value.</summary>
        public void ResetParametersToDefaults()
        {
            EnsureBuilt();
            foreach (var p in _parameters) SeedParameter(p, overwrite: true);
            _paramsSeeded = true;
        }

        void SeedParameterDefaults()
        {
            foreach (var p in _parameters) SeedParameter(p, overwrite: false);
            _paramsSeeded = true;
        }

        void SeedParameter(AnimatorParameter p, bool overwrite)
        {
            if (string.IsNullOrEmpty(p.Name)) return;
            switch (p.Type)
            {
                case AnimatorParameterType.Float:
                    if (overwrite || !_floatParams.ContainsKey(p.Name)) _floatParams[p.Name] = p.DefaultFloat;
                    break;
                case AnimatorParameterType.Int:
                    if (overwrite || !_intParams.ContainsKey(p.Name)) _intParams[p.Name] = p.DefaultInt;
                    break;
                case AnimatorParameterType.Bool:
                    if (overwrite || !_boolParams.ContainsKey(p.Name)) _boolParams[p.Name] = p.DefaultBool;
                    break;
                case AnimatorParameterType.Trigger:
                    if (overwrite || !_boolParams.ContainsKey(p.Name)) _boolParams[p.Name] = false;
                    break;
            }
        }

        // ── Playback API ──

        /// <summary>Force-play a state (crossfading over <paramref name="transitionDuration"/> seconds when &gt; 0).</summary>
        public void Play(string stateName, float transitionDuration = 0f, int layer = 0)
        {
            EnsureBuilt();
            _playing = true;
            var L = LayerAt(layer);
            if (L == null || !L.States.TryGetValue(stateName, out var state)) return;

            if (transitionDuration > 0f && L.CurrentState != null)
                BeginCrossfade(L, state, transitionDuration);
            else
                EnterState(L, state);
        }

        /// <summary>Crossfade to a state over <paramref name="duration"/> seconds.</summary>
        public void CrossFade(string stateName, float duration, int layer = 0) => Play(stateName, MathF.Max(duration, 1e-4f), layer);

        static void EnterState(AnimationLayer L, AnimState state)
        {
            L.CurrentState = state;
            L.Current = AnimPlayhead.Enter();
            L.NextState = null;
            L.IsBlending = false;
            L.BlendFactor = 0f;
        }

        static void BeginCrossfade(AnimationLayer L, AnimState target, float duration)
        {
            L.NextState = target;
            L.Next = AnimPlayhead.Enter();
            L.BlendDuration = duration;
            L.BlendFactor = 0f;
            L.IsBlending = true;
        }

        void EnterDefaultState(AnimationLayer L, int index)
        {
            string def = index == 0 ? DefaultStateName : L.DefaultStateName;
            AnimState? state = null;
            if (!string.IsNullOrEmpty(def)) L.States.TryGetValue(def, out state);
            if (state == null && index == 0 && L.States.TryGetValue("Idle", out var idle))
            {
                state = idle;
                if (string.IsNullOrEmpty(DefaultStateName)) DefaultStateName = idle.Name;
            }
            state ??= L.States.Values.FirstOrDefault();
            if (state != null) EnterState(L, state);
            else { L.CurrentState = null; L.NextState = null; L.IsBlending = false; }
        }

        /// <summary>Sample the base layer's current state at a specific time (seconds) without advancing playback.
        /// Used by the Animation Panel for preview scrubbing.</summary>
        public void SampleAt(float time)
        {
            EnsureBuilt();
            var s = _layers[0].CurrentState;
            if (s == null) return;
            float d = StateDuration(s);
            float n = d > 1e-5f ? time / d : 0f;
            if (StateLoops(s)) n -= MathF.Floor(n);

            if (HasPropertyMotion(s))
            {
                SampleStateProperties(s, n, _propLayer);
                foreach (var (path, value) in _propLayer)
                    ApplyPropertyValue(path, value);
            }

            int boneCount = StateBoneCount(s);
            if (boneCount > 0)
            {
                var poses = new BonePose[boneCount];
                EnsurePoseBuffers(boneCount);
                SampleStateBones(s, n, poses, boneCount);
                CurrentBonePose = poses;
            }
        }

        /// <summary>Public wrapper for ApplyPropertyValue so the Animation Panel can
        /// drive properties during preview playback.</summary>
        public void ApplyPropertyValue_External(string path, float value) => ApplyPropertyValue(path, value);

        public override void Start()
        {
            EnsureBuilt();
            SeedParameterDefaults();
            for (int i = 0; i < _layers.Count; i++)
            {
                var L = _layers[i];
                if (L.CurrentState == null) EnterDefaultState(L, i);
                else L.Current = AnimPlayhead.Enter();
            }
            _playing = PlayOnAwake;
        }

        public override void Update()
        {
            if (!_playing) return;
            Evaluate(Time.deltaTime);
        }

        /// <summary>
        /// Advance every layer by <paramref name="deltaTime"/> seconds (scaled by <see cref="Speed"/>),
        /// evaluate transitions, fire events, apply property tracks, compose the bone pose and apply root motion.
        /// </summary>
        public void Evaluate(float deltaTime)
        {
            EnsureBuilt();
            if (!_paramsSeeded) SeedParameterDefaults();

            float dt = deltaTime * Speed;
            _rootDelta = SN.Vector3.Zero;

            for (int li = 0; li < _layers.Count; li++)
            {
                var L = _layers[li];
                if (L.CurrentState == null)
                {
                    if (L.States.Count == 0) continue;
                    EnterDefaultState(L, li);
                    if (L.CurrentState == null) continue;
                }
                AdvanceLayer(L, li == 0, dt);
            }

            ApplyPropertyLayers();
            ApplyBoneLayers();
        }

        void AdvanceLayer(AnimationLayer L, bool isBase, float dt)
        {
            bool wantRoot = isBase && ApplyRootMotion;

            if (L.IsBlending && L.NextState != null)
                L.BlendFactor += L.BlendDuration > 1e-5f ? MathF.Abs(dt) / L.BlendDuration : 1f;

            var curDelta = AdvanceState(L.CurrentState!, ref L.Current, dt, wantRoot);

            if (L.IsBlending && L.NextState != null)
            {
                var nextDelta = AdvanceState(L.NextState, ref L.Next, dt, wantRoot);
                float f = Math.Clamp(L.BlendFactor, 0f, 1f);
                if (wantRoot) _rootDelta += curDelta * (1f - f) + nextDelta * f;

                if (L.BlendFactor >= 1f)
                {
                    L.CurrentState = L.NextState;
                    L.Current = L.Next;
                    L.NextState = null;
                    L.IsBlending = false;
                    L.BlendFactor = 0f;
                }
            }
            else
            {
                if (L.IsBlending) { L.IsBlending = false; L.BlendFactor = 0f; }
                if (wantRoot) _rootDelta += curDelta;
            }

            if (!L.IsBlending) EvaluateTransitions(L);
        }

        /// <summary>Advance one state's playhead, fire its events and return its root delta (bone space).</summary>
        SN.Vector3 AdvanceState(AnimState s, ref AnimPlayhead ph, float dt, bool wantRoot)
        {
            float d = StateDuration(s);
            bool loop = StateLoops(s);
            bool entered = ph.JustEntered;
            ph.JustEntered = false;
            ph.PrevN = ph.N;
            ph.Wraps = 0;

            if (d > 1e-5f)
            {
                float dn = dt * s.Speed / d;
                float n = ph.N + dn;
                ph.Elapsed += dn;
                if (loop && (n >= 1f || n < 0f))
                {
                    int w = (int)MathF.Floor(n);
                    n -= w;
                    ph.Wraps = w;
                }
                ph.N = n;
            }

            FireStateEvents(s, ph, entered, loop, d);
            return wantRoot ? StateRootDelta(s, ph, loop) : SN.Vector3.Zero;
        }

        // ── Motion queries ──

        float[] TreeWeights(BlendTree tree)
            => tree.WeightsScratch(GetNumeric(tree.ParameterX), tree.Is2D ? GetNumeric(tree.ParameterY) : 0f);

        /// <summary>Cycle length (seconds) of a state's motion at speed 1.</summary>
        public float StateDuration(AnimState s)
        {
            if (s.BlendTree != null) return s.BlendTree.Children.Count > 0 ? s.BlendTree.GetDuration(TreeWeights(s.BlendTree)) : 0f;
            if (s.Clip != null && s.Clip.Duration > 0f) return s.Clip.Duration;
            if (s.BoneClip != null && s.BoneClip.Duration > 0f) return s.BoneClip.Duration;
            return 0f;
        }

        static bool StateLoops(AnimState s)
        {
            if (s.BlendTree != null) return s.BlendTree.Loops;
            if (s.Clip != null) return s.Clip.Loop;
            if (s.BoneClip != null) return s.BoneClip.Loop;
            return true;
        }

        static bool HasPropertyMotion(AnimState? s)
        {
            if (s == null) return false;
            if (s.BlendTree != null)
            {
                foreach (var c in s.BlendTree.Children)
                    if (c.PropertyClip != null && c.PropertyClip.Tracks.Count > 0) return true;
                return false;
            }
            return s.Clip != null && s.Clip.Tracks.Count > 0;
        }

        int TrackBoneCount(BoneAnimationClip clip)
        {
            if (_boneCounts.TryGetValue(clip, out var cached) && cached.tracks == clip.Tracks.Count)
                return cached.count;
            int boneCount = 0;
            foreach (var track in clip.Tracks)
                if (track.BoneIndex >= boneCount) boneCount = track.BoneIndex + 1;
            _boneCounts[clip] = (clip.Tracks.Count, boneCount);
            return boneCount;
        }

        int StateBoneCount(AnimState? s)
        {
            if (s == null) return 0;
            if (s.BlendTree != null)
            {
                int max = 0;
                foreach (var c in s.BlendTree.Children)
                    if (c.Clip != null) max = Math.Max(max, TrackBoneCount(c.Clip));
                return max;
            }
            return s.BoneClip != null ? TrackBoneCount(s.BoneClip) : 0;
        }

        static float ClipSeconds(float n, float duration, bool loop)
            => (loop ? n - MathF.Floor(n) : Math.Clamp(n, 0f, 1f)) * duration;

        // ── Events ──

        void FireStateEvents(AnimState s, in AnimPlayhead ph, bool entered, bool loop, float duration)
        {
            if (gameObject == null) return;
            if (s.BlendTree != null)
            {
                var w = TreeWeights(s.BlendTree);
                int dom = BlendTree.Dominant(w, s.BlendTree.Children.Count);
                if (dom < 0) return;
                var child = s.BlendTree.Children[dom];
                float cd = child.Duration;
                if (child.PropertyClip != null) FireEvents(child.PropertyClip.Events, ph, entered, child.Loop, cd);
                if (child.Clip != null) FireEvents(child.Clip.Events, ph, entered, child.Loop, cd);
                return;
            }
            if (s.Clip != null) FireEvents(s.Clip.Events, ph, entered, loop, duration);
            if (s.BoneClip != null) FireEvents(s.BoneClip.Events, ph, entered, loop, duration);
        }

        /// <summary>Fire events whose time was crossed during the playhead's last advance.</summary>
        void FireEvents(List<AnimationEvent> events, in AnimPlayhead ph, bool entered, bool loop, float cycleSeconds)
        {
            if (events.Count == 0 || cycleSeconds <= 0f || ph.Wraps < 0) return;

            float prev = entered ? -1f : ph.PrevN * cycleSeconds;
            if (!loop)
            {
                float lo = entered ? -1f : MathF.Min(ph.PrevN, 1f) * cycleSeconds;
                float hi = MathF.Min(ph.N, 1f) * cycleSeconds;
                if (hi > lo) FireRange(events, lo, hi);
                return;
            }

            float cur = ph.N * cycleSeconds;
            if (ph.Wraps == 0)
            {
                if (cur > prev) FireRange(events, prev, cur);
                return;
            }

            FireRange(events, prev, cycleSeconds);
            for (int k = 1; k < Math.Min(ph.Wraps, 3); k++)
                FireRange(events, -1f, cycleSeconds);
            FireRange(events, -1f, cur);
        }

        void FireRange(List<AnimationEvent> events, float exclusiveFrom, float inclusiveTo)
        {
            for (int i = 0; i < events.Count; i++)
            {
                var evt = events[i];
                if (evt.Time > exclusiveFrom && evt.Time <= inclusiveTo)
                    InvokeEvent(evt);
            }
        }

        static readonly Dictionary<(Type, string), MethodInfo[]> s_eventMethods = new();

        static MethodInfo[] EventMethods(Type type, string name)
        {
            lock (s_eventMethods)
            {
                if (s_eventMethods.TryGetValue((type, name), out var cached)) return cached;
                var list = new List<MethodInfo>();
                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name != name || m.IsGenericMethodDefinition) continue;
                        var ps = m.GetParameters();
                        if (ps.Length > 1) continue;
                        if (ps.Length == 1)
                        {
                            var pt = ps[0].ParameterType;
                            if (pt != typeof(string) && pt != typeof(float) && pt != typeof(int)
                                && pt != typeof(double) && pt != typeof(bool) && pt != typeof(AnimationEvent))
                                continue;
                        }
                        list.Add(m);
                    }
                }
                var arr = list.ToArray();
                s_eventMethods[(type, name)] = arr;
                return arr;
            }
        }

        static int EventMethodScore(MethodInfo m, AnimationEvent evt)
        {
            var ps = m.GetParameters();
            if (ps.Length == 0) return 1;
            var pt = ps[0].ParameterType;
            if (pt == typeof(AnimationEvent)) return 5;
            if (pt == typeof(string)) return string.IsNullOrEmpty(evt.StringParam) ? 2 : 6;
            if (pt == typeof(float) || pt == typeof(double)) return evt.FloatParam != 0f ? 6 : 2;
            if (pt == typeof(int) || pt == typeof(bool)) return evt.IntParam != 0 ? 6 : 2;
            return 0;
        }

        /// <summary>Invoke an animation event on all enabled sibling Behaviors via reflection.</summary>
        private void InvokeEvent(AnimationEvent evt)
        {
            if (string.IsNullOrEmpty(evt.MethodName) || gameObject == null) return;

            var behaviors = gameObject.Behaviors;
            for (int bi = 0; bi < behaviors.Count; bi++)
            {
                var behavior = behaviors[bi];
                if (behavior == this || !behavior.Enabled) continue;

                var type = behavior.GetType();
                var methods = EventMethods(type, evt.MethodName);
                if (methods.Length == 0) continue;

                MethodInfo method = methods[0];
                int best = EventMethodScore(method, evt);
                for (int i = 1; i < methods.Length; i++)
                {
                    int sc = EventMethodScore(methods[i], evt);
                    if (sc > best) { best = sc; method = methods[i]; }
                }

                try
                {
                    var parameters = method.GetParameters();
                    if (parameters.Length == 0)
                        method.Invoke(behavior, null);
                    else
                    {
                        var pt = parameters[0].ParameterType;
                        object arg = pt == typeof(string) ? evt.StringParam
                            : pt == typeof(float) ? evt.FloatParam
                            : pt == typeof(double) ? (double)evt.FloatParam
                            : pt == typeof(int) ? evt.IntParam
                            : pt == typeof(bool) ? evt.IntParam != 0
                            : evt;
                        method.Invoke(behavior, new[] { arg });
                    }
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    LogWarning($"AnimEvent '{evt.MethodName}' on {type.Name}: {ex.InnerException.Message}");
                }
                catch (Exception ex)
                {
                    LogWarning($"AnimEvent '{evt.MethodName}' on {type.Name}: {ex.Message}");
                }
            }
        }

        // ── Transitions ──

        float GetNumeric(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0f;
            if (_floatParams.TryGetValue(name, out var f)) return f;
            if (_intParams.TryGetValue(name, out var i)) return i;
            if (_boolParams.TryGetValue(name, out var b)) return b ? 1f : 0f;
            return 0f;
        }

        bool GetTruthy(string name)
        {
            if (_boolParams.TryGetValue(name, out var b)) return b;
            if (_intParams.TryGetValue(name, out var i)) return i != 0;
            if (_floatParams.TryGetValue(name, out var f)) return MathF.Abs(f) > 1e-6f;
            return false;
        }

        /// <summary>Evaluate one condition against the current parameter values.</summary>
        public bool EvaluateCondition(AnimCondition c)
        {
            var p = c.Parameter ?? "";
            switch (c.Mode)
            {
                case AnimConditionMode.If: return GetTruthy(p);
                case AnimConditionMode.IfNot: return !GetTruthy(p);
                case AnimConditionMode.Trigger: return _boolParams.TryGetValue(p, out var trig) && trig;
                case AnimConditionMode.Greater: return GetNumeric(p) > c.Threshold;
                case AnimConditionMode.Less: return GetNumeric(p) < c.Threshold;
                case AnimConditionMode.Equals:
                case AnimConditionMode.NotEquals:
                {
                    bool eq = _intParams.TryGetValue(p, out var iv)
                        ? iv == (int)MathF.Round(c.Threshold)
                        : MathF.Abs(GetNumeric(p) - c.Threshold) < 1e-4f;
                    return c.Mode == AnimConditionMode.Equals ? eq : !eq;
                }
                case AnimConditionMode.Legacy:
                    if (_boolParams.TryGetValue(p, out bool bv)) return bv == c.LegacyBool;
                    if (_floatParams.TryGetValue(p, out float fv)) return fv >= c.Threshold;
                    if (_intParams.TryGetValue(p, out int lv)) return lv >= (int)c.Threshold;
                    return false;
            }
            return false;
        }

        bool ExitTimeReached(AnimationLayer L, float exitTime)
        {
            var s = L.CurrentState;
            if (s == null) return false;
            if (StateDuration(s) <= 1e-5f) return true;
            if (StateLoops(s) && exitTime < 1f)
                return L.Current.N >= exitTime || L.Current.Wraps > 0;
            return L.Current.Elapsed >= exitTime;
        }

        bool TransitionPasses(AnimationLayer L, AnimTransition t)
        {
            if (!string.IsNullOrEmpty(t.Condition)) t.MigrateLegacyCondition();
            if (!t.HasExitTime && t.Conditions.Count == 0) return false;
            if (!L.States.ContainsKey(t.ToState)) return false;
            if (t.HasExitTime && !ExitTimeReached(L, t.ExitTime)) return false;
            for (int i = 0; i < t.Conditions.Count; i++)
                if (!EvaluateCondition(t.Conditions[i])) return false;
            return true;
        }

        private void EvaluateTransitions(AnimationLayer L)
        {
            var cur = L.CurrentState;
            if (cur == null) return;

            AnimTransition? fire = null;
            foreach (var t in L.Transitions)
            {
                if (!t.IsAnyState || t.ToState == cur.Name) continue;
                if (TransitionPasses(L, t)) { fire = t; break; }
            }
            if (fire == null)
            {
                foreach (var t in L.Transitions)
                {
                    if (t.FromState != cur.Name) continue;
                    if (TransitionPasses(L, t)) { fire = t; break; }
                }
            }
            if (fire == null) return;

            foreach (var c in fire.Conditions)
            {
                if (c.Mode == AnimConditionMode.Trigger
                    || (c.Mode == AnimConditionMode.Legacy && _boolParams.ContainsKey(c.Parameter)))
                    _boolParams[c.Parameter] = false;
            }

            var next = L.States[fire.ToState];
            if (fire.TransitionDuration > 0f)
                BeginCrossfade(L, next, fire.TransitionDuration);
            else
                EnterState(L, next);
        }

        // ── Property tracks ──

        void SampleStateProperties(AnimState s, float n, Dictionary<string, float> dst)
        {
            if (s.BlendTree != null)
            {
                s.BlendTree.SamplePropertiesInto(dst, _propWeights, n, TreeWeights(s.BlendTree));
                return;
            }
            dst.Clear();
            var clip = s.Clip;
            if (clip == null) return;
            float t = ClipSeconds(n, StateDuration(s), StateLoops(s));
            foreach (var (path, _) in clip.Tracks)
                dst[path] = clip.Sample(path, t);
        }

        void SampleLayerProperties(AnimationLayer L, Dictionary<string, float> dst)
        {
            if (L.CurrentState != null) SampleStateProperties(L.CurrentState, L.Current.N, dst);
            else dst.Clear();

            if (L.IsBlending && L.NextState != null && HasPropertyMotion(L.NextState))
            {
                SampleStateProperties(L.NextState, L.Next.N, _propTmp);
                float f = Math.Clamp(L.BlendFactor, 0f, 1f);
                foreach (var (path, nv) in _propTmp)
                    dst[path] = dst.TryGetValue(path, out var cv) ? cv + (nv - cv) * f : nv;
            }
        }

        void ApplyPropertyLayers()
        {
            bool any = false;
            for (int li = 0; li < _layers.Count && !any; li++)
            {
                var L = _layers[li];
                any = HasPropertyMotion(L.CurrentState) || (L.IsBlending && HasPropertyMotion(L.NextState));
            }
            if (!any) return;

            _propFinal.Clear();
            for (int li = 0; li < _layers.Count; li++)
            {
                var L = _layers[li];
                if (L.CurrentState == null) continue;
                float weight = li == 0 ? 1f : Math.Clamp(L.Weight, 0f, 1f);
                if (weight <= 0f) continue;
                if (!HasPropertyMotion(L.CurrentState) && !(L.IsBlending && HasPropertyMotion(L.NextState))) continue;

                SampleLayerProperties(L, _propLayer);
                if (li == 0)
                {
                    foreach (var (path, v) in _propLayer) _propFinal[path] = v;
                    continue;
                }

                if (L.BlendMode == AnimationLayerBlendMode.Additive)
                {
                    SampleStateProperties(L.CurrentState, 0f, _propRef);
                    foreach (var (path, v) in _propLayer)
                    {
                        float baseV = _propFinal.TryGetValue(path, out var bv) ? bv : ReadPropertyValue(path);
                        float refV = _propRef.TryGetValue(path, out var rv) ? rv : v;
                        _propFinal[path] = baseV + (v - refV) * weight;
                    }
                }
                else
                {
                    foreach (var (path, v) in _propLayer)
                    {
                        float baseV = _propFinal.TryGetValue(path, out var bv) ? bv : ReadPropertyValue(path);
                        _propFinal[path] = baseV + (v - baseV) * weight;
                    }
                }
            }

            foreach (var (path, value) in _propFinal)
                ApplyPropertyValue(path, value);
        }

        // ── Bone poses ──

        void EnsurePoseBuffers(int boneCount)
        {
            if (_finalPose == null || _finalPose.Length != boneCount)
            {
                _finalPose = new BonePose[boneCount];
                _layerPose = new BonePose[boneCount];
                _tmpPose = new BonePose[boneCount];
                _scratchPose = new BonePose[boneCount];
                _refPose = new BonePose[boneCount];
                _accWeights = new float[boneCount];
            }
        }

        void SampleStateBones(AnimState? s, float n, BonePose[] dst, int boneCount)
        {
            if (s == null) { Array.Clear(dst, 0, Math.Min(boneCount, dst.Length)); return; }
            if (s.BlendTree != null)
            {
                s.BlendTree.SampleBonesInto(dst, _scratchPose!, _accWeights!, boneCount, n, TreeWeights(s.BlendTree));
                // Bones no child keyed must stay "unset" so the renderer keeps the bind pose.
                for (int i = 0; i < boneCount && i < dst.Length; i++)
                    if (_accWeights![i] <= 1e-6f) dst[i] = default;
                return;
            }
            if (s.BoneClip != null)
            {
                s.BoneClip.SampleAllBonesInto(dst, boneCount, ClipSeconds(n, StateDuration(s), StateLoops(s)));
                return;
            }
            Array.Clear(dst, 0, Math.Min(boneCount, dst.Length));
        }

        void SampleLayerBones(AnimationLayer L, BonePose[] dst, int boneCount)
        {
            SampleStateBones(L.CurrentState, L.Current.N, dst, boneCount);
            if (L.IsBlending && L.NextState != null && StateBoneCount(L.NextState) > 0)
            {
                SampleStateBones(L.NextState, L.Next.N, _tmpPose!, boneCount);
                float f = Math.Clamp(L.BlendFactor, 0f, 1f);
                for (int i = 0; i < boneCount; i++)
                    dst[i] = BonePose.Lerp(dst[i], _tmpPose![i], f);
            }
        }

        void ApplyBoneLayers()
        {
            int boneCount = 0;
            for (int li = 0; li < _layers.Count; li++)
            {
                var L = _layers[li];
                boneCount = Math.Max(boneCount, StateBoneCount(L.CurrentState));
                if (L.IsBlending) boneCount = Math.Max(boneCount, StateBoneCount(L.NextState));
            }

            if (boneCount == 0)
            {
                CurrentBonePose = null;
                LastRootMotionDelta = SN.Vector3.Zero;
                return;
            }

            EnsurePoseBuffers(boneCount);
            var final = _finalPose!;
            SampleLayerBones(_layers[0], final, boneCount);

            for (int li = 1; li < _layers.Count; li++)
            {
                var L = _layers[li];
                if (L.CurrentState == null) continue;
                float weight = Math.Clamp(L.Weight, 0f, 1f);
                if (weight <= 0f) continue;
                if (StateBoneCount(L.CurrentState) == 0 && !(L.IsBlending && StateBoneCount(L.NextState) > 0)) continue;

                SampleLayerBones(L, _layerPose!, boneCount);
                var mask = ResolveMask(L, boneCount);
                if (L.BlendMode == AnimationLayerBlendMode.Additive)
                {
                    SampleStateBones(L.CurrentState, 0f, _refPose!, boneCount);
                    BonePoseBlend.Additive(final, _layerPose!, _refPose!, weight, mask, boneCount);
                }
                else
                {
                    BonePoseBlend.Override(final, _layerPose!, weight, mask, boneCount);
                }
            }

            if (ApplyRootMotion)
                ApplyRootMotionToPoseAndTransform(final, boneCount);
            else
                LastRootMotionDelta = SN.Vector3.Zero;

            CurrentBonePose = final;
        }

        bool[]? ResolveMask(AnimationLayer L, int boneCount)
        {
            if (L.MaskBones.Count == 0) return null;
            if (L.MaskCache != null && L.MaskCacheBones == boneCount && L.MaskCacheVersion == L.MaskVersion)
                return L.MaskCache;

            var mask = new bool[boneCount];
            var skel = FindSkeleton(throttled: true);
            foreach (var name in L.MaskBones)
            {
                int idx = FindBoneIndex(name, skel);
                if (idx < 0) continue;
                MarkMask(mask, idx, skel, L.MaskIncludeDescendants);
            }
            L.MaskCache = mask;
            L.MaskCacheBones = boneCount;
            L.MaskCacheVersion = L.MaskVersion;
            return mask;
        }

        static void MarkMask(bool[] mask, int idx, Skeleton? skel, bool descendants)
        {
            if (idx < 0 || idx >= mask.Length || mask[idx]) return;
            mask[idx] = true;
            if (!descendants || skel == null || idx >= skel.Bones.Length) return;
            foreach (var c in skel.Bones[idx].Children)
                MarkMask(mask, c, skel, true);
        }

        /// <summary>Bone index for a name: skeleton first, then any loaded clip's tracks. -1 when unknown.</summary>
        public int FindBoneIndex(string name, Skeleton? skeleton = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            skeleton ??= FindSkeleton(throttled: true);
            if (skeleton != null)
            {
                int i = skeleton.FindBone(name);
                if (i >= 0) return i;
                foreach (var b in skeleton.Bones)
                    if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b.Index;
            }
            foreach (var L in _layers)
                foreach (var s in L.States.Values)
                {
                    int i = BoneIndexInClip(s.BoneClip, name);
                    if (i >= 0) return i;
                    if (s.BlendTree == null) continue;
                    foreach (var c in s.BlendTree.Children)
                    {
                        i = BoneIndexInClip(c.Clip, name);
                        if (i >= 0) return i;
                    }
                }
            return -1;
        }

        static int BoneIndexInClip(BoneAnimationClip? clip, string name)
            => clip?.GetTrack(name)?.BoneIndex ?? -1;

        // ── Root motion ──

        SN.Vector3 StateRootDelta(AnimState s, in AnimPlayhead ph, bool loop)
        {
            int root = ResolveRootBoneIndex();
            if (root < 0) return SN.Vector3.Zero;
            if (s.BlendTree != null)
            {
                var w = TreeWeights(s.BlendTree);
                var sum = SN.Vector3.Zero;
                for (int i = 0; i < s.BlendTree.Children.Count && i < w.Length; i++)
                {
                    var c = s.BlendTree.Children[i];
                    if (w[i] < 1e-4f || c.Clip == null) continue;
                    sum += RootMotion.PositionDelta(c.Clip, root, ph.PrevN, ph.N, ph.Wraps, c.Loop) * w[i];
                }
                return sum;
            }
            if (s.BoneClip == null) return SN.Vector3.Zero;
            // Clip states are timed by the state duration; re-express in the bone clip's own normalized time.
            float d = StateDuration(s), bd = s.BoneClip.Duration;
            if (bd <= 0f) return SN.Vector3.Zero;
            float scale = d / bd;
            return RootMotion.PositionDelta(s.BoneClip, root, ph.PrevN * scale, ph.N * scale, ph.Wraps, loop);
        }

        /// <summary>Index of the root-motion bone in the pose array, or -1.</summary>
        public int ResolveRootBoneIndex()
        {
            if (!string.IsNullOrWhiteSpace(RootBoneName))
                return FindBoneIndex(RootBoneName);
            var skel = FindSkeleton(throttled: true);
            if (skel != null && skel.RootBoneIndices.Length > 0) return skel.RootBoneIndices[0];

            int min = int.MaxValue;
            var s = _layers[0].CurrentState;
            if (s?.BoneClip != null)
                foreach (var t in s.BoneClip.Tracks) min = Math.Min(min, t.BoneIndex);
            else if (s?.BlendTree != null)
                foreach (var c in s.BlendTree.Children)
                    if (c.Clip != null)
                        foreach (var t in c.Clip.Tracks) min = Math.Min(min, t.BoneIndex);
            return min == int.MaxValue ? 0 : min;
        }

        void ApplyRootMotionToPoseAndTransform(BonePose[] pose, int boneCount)
        {
            int root = ResolveRootBoneIndex();
            if (root < 0 || root >= boneCount)
            {
                LastRootMotionDelta = SN.Vector3.Zero;
                return;
            }

            ref var rp = ref pose[root];
            if (rp.IsSet)
            {
                float y = RootMotionIncludeY ? RootReferenceY(root) : rp.Position.Y;
                rp.Position = new SN.Vector3(0f, y, 0f);
            }

            var delta = _rootDelta;
            if (!RootMotionIncludeY) delta.Y = 0f;
            delta *= RootMotionScale;

            if (delta.LengthSquared() < 1e-14f || gameObject == null)
            {
                LastRootMotionDelta = SN.Vector3.Zero;
                return;
            }

            // Bone space → animator space through any GameObjects between the skinned mesh and the Animator.
            var smr = FindSkinnedMeshRenderer(throttled: true);
            if (smr?.gameObject != null && smr.gameObject != gameObject && IsDescendant(smr.gameObject, gameObject))
            {
                for (var go = smr.gameObject; go != null && go != gameObject; go = go.Parent)
                {
                    var t = go.Transform;
                    var sc = t.Scale;
                    delta = SN.Vector3.Transform(new SN.Vector3(delta.X * (float)sc.X, delta.Y * (float)sc.Y, delta.Z * (float)sc.Z),
                        t.GetRotationQuaternion());
                }
            }

            var tr = Transform;
            var s2 = tr.Scale;
            var parentDelta = SN.Vector3.Transform(
                new SN.Vector3(delta.X * (float)s2.X, delta.Y * (float)s2.Y, delta.Z * (float)s2.Z),
                tr.GetRotationQuaternion());
            RootMotion.Translate(tr, delta);
            LastRootMotionDelta = parentDelta;
        }

        float RootReferenceY(int root)
        {
            var s = _layers[0].CurrentState;
            BoneAnimationClip? clip = s?.BoneClip;
            if (clip == null && s?.BlendTree != null)
            {
                var w = TreeWeights(s.BlendTree);
                int dom = BlendTree.Dominant(w, s.BlendTree.Children.Count);
                if (dom >= 0) clip = s.BlendTree.Children[dom].Clip;
            }
            var track = clip?.GetTrack(root);
            return track != null && track.Keyframes.Count > 0 ? track.Keyframes[0].Position.Y : 0f;
        }

        static bool IsDescendant(GameObject child, GameObject ancestor)
        {
            for (var go = child.Parent; go != null; go = go.Parent)
                if (go == ancestor) return true;
            return false;
        }

        // ── Skeleton lookup ──

        SkinnedMeshRenderer? FindSkinnedMeshRenderer(bool throttled)
        {
            if (_smr != null && _smr.gameObject != null && _smr.Skeleton != null) return _smr;
            if (gameObject == null) return null;
            if (throttled && _smrRetry > 0) { _smrRetry--; return null; }
            _smr = SearchSkinnedMeshRenderer(gameObject);
            if (_smr == null) _smrRetry = 60;
            return _smr;
        }

        static SkinnedMeshRenderer? SearchSkinnedMeshRenderer(GameObject go)
        {
            foreach (var b in go.Behaviors)
                if (b is SkinnedMeshRenderer smr && smr.Skeleton != null) return smr;
            foreach (var child in go.Children)
            {
                var found = SearchSkinnedMeshRenderer(child);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>Skeleton of the first SkinnedMeshRenderer on this GameObject or its children.</summary>
        public Skeleton? FindSkeleton() => FindSkinnedMeshRenderer(throttled: false)?.Skeleton;

        Skeleton? FindSkeleton(bool throttled) => FindSkinnedMeshRenderer(throttled)?.Skeleton;

        /// <summary>Re-point a bone clip's track indices at this rig's skeleton (by bone name). Returns tracks remapped.</summary>
        public int RemapBoneClip(BoneAnimationClip clip)
        {
            var skel = FindSkeleton();
            if (skel == null) return 0;
            int n = 0;
            foreach (var track in clip.Tracks)
            {
                int idx = skel.FindBone(track.BoneName);
                if (idx >= 0 && idx != track.BoneIndex) { track.BoneIndex = idx; n++; }
            }
            clip.InvalidateCache();
            _boneCounts.Remove(clip);
            return n;
        }

        // ── Undo snapshots ──

        /// <summary>Copy the state machine definition (layers, states, transitions, parameters, root motion settings).</summary>
        public AnimatorSnapshot CaptureSnapshot()
        {
            EnsureBuilt();
            var snap = new AnimatorSnapshot
            {
                DefaultStateName = DefaultStateName,
                ApplyRootMotion = ApplyRootMotion,
                RootBoneName = RootBoneName,
                RootMotionScale = RootMotionScale,
                RootMotionIncludeY = RootMotionIncludeY
            };
            foreach (var L in _layers) snap.Layers.Add(L.CloneDefinition());
            foreach (var p in _parameters) snap.Parameters.Add(p.Clone());
            return snap;
        }

        /// <summary>Replace the definition with a copy of <paramref name="snapshot"/> (can be applied repeatedly).</summary>
        public void RestoreSnapshot(AnimatorSnapshot snapshot)
        {
            var currentNames = new List<string?>();
            foreach (var L in _layers) currentNames.Add(L.CurrentState?.Name);

            _layers.Clear();
            foreach (var L in snapshot.Layers) _layers.Add(L.CloneDefinition());
            if (_layers.Count == 0) _layers.Add(new AnimationLayer());
            _parameters.Clear();
            foreach (var p in snapshot.Parameters) _parameters.Add(p.Clone());
            DefaultStateName = snapshot.DefaultStateName;
            ApplyRootMotion = snapshot.ApplyRootMotion;
            RootBoneName = snapshot.RootBoneName;
            RootMotionScale = snapshot.RootMotionScale;
            RootMotionIncludeY = snapshot.RootMotionIncludeY;
            _built = true;
            _paramsSeeded = false;
            SeedParameterDefaults();

            for (int i = 0; i < _layers.Count; i++)
            {
                var L = _layers[i];
                var keep = i < currentNames.Count ? currentNames[i] : null;
                if (keep != null && L.States.TryGetValue(keep, out var st)) EnterState(L, st);
                else EnterDefaultState(L, i);
            }

            SyncToDTO();
            DefinitionVersion++;
        }

        /// <summary>Apply a sampled value to the target property path.</summary>
        private void ApplyPropertyValue(string path, float value)
        {
            var parts = path.Split('.');
            if (parts.Length < 2) return;

            // ── Transform properties ──
            if (parts[0] == "Transform" && parts.Length == 3)
            {
                var t = Transform;
                switch (parts[1])
                {
                    case "Position":
                        var p = t.Position;
                        t.Position = parts[2] switch
                        {
                            "X" => new Vector3(value, p.Y, p.Z),
                            "Y" => new Vector3(p.X, value, p.Z),
                            "Z" => new Vector3(p.X, p.Y, value),
                            _ => p
                        };
                        break;
                    case "Rotation":
                        var r = t.Rotation;
                        t.Rotation = parts[2] switch
                        {
                            "X" => new Vector3(value, r.Y, r.Z),
                            "Y" => new Vector3(r.X, value, r.Z),
                            "Z" => new Vector3(r.X, r.Y, value),
                            _ => r
                        };
                        break;
                    case "Scale":
                        var s = t.Scale;
                        t.Scale = parts[2] switch
                        {
                            "X" => new Vector3(value, s.Y, s.Z),
                            "Y" => new Vector3(s.X, value, s.Z),
                            "Z" => new Vector3(s.X, s.Y, value),
                            _ => s
                        };
                        break;
                }
                return;
            }

            // ── MeshRenderer.Color ──
            if (parts[0] == "MeshRenderer" && parts.Length >= 2)
            {
                var mr = GetComponent<MeshRenderer>();
                if (mr == null) return;

                if (parts.Length == 3 && parts[1] == "Color")
                {
                    var c = mr.Color;
                    byte bv = (byte)Math.Clamp((int)(value * 255f), 0, 255);
                    mr.Color = parts[2] switch
                    {
                        "R" => Avalonia.Media.Color.FromArgb(c.A, bv, c.G, c.B),
                        "G" => Avalonia.Media.Color.FromArgb(c.A, c.R, bv, c.B),
                        "B" => Avalonia.Media.Color.FromArgb(c.A, c.R, c.G, bv),
                        "A" => Avalonia.Media.Color.FromArgb(bv, c.R, c.G, c.B),
                        _ => c
                    };
                }
                return;
            }

            // ── Light properties ──
            if (parts[0] == "Light" && parts.Length == 2)
            {
                var light = GetComponent<Light>();
                if (light == null) return;
                switch (parts[1])
                {
                    case "Intensity": light.Intensity = value; break;
                    case "Range": light.Range = value; break;
                }
                return;
            }

            // ── Camera properties ──
            if (parts[0] == "Camera" && parts.Length == 2)
            {
                var cam = GetComponent<Camera>();
                if (cam == null) return;
                switch (parts[1])
                {
                    case "FieldOfView": cam.FieldOfView = value; break;
                }
                return;
            }

            // ── Generic reflection fallback: "ComponentType.PropertyName" ──
            if (parts.Length == 2 && gameObject != null)
            {
                foreach (var b in gameObject.Behaviors)
                {
                    if (b.GetType().Name == parts[0])
                    {
                        var prop = b.GetType().GetProperty(parts[1],
                            BindingFlags.Public | BindingFlags.Instance);
                        if (prop != null && prop.CanWrite)
                        {
                            try
                            {
                                if (prop.PropertyType == typeof(float))
                                    prop.SetValue(b, value);
                                else if (prop.PropertyType == typeof(double))
                                    prop.SetValue(b, (double)value);
                                else if (prop.PropertyType == typeof(int))
                                    prop.SetValue(b, (int)value);
                            }
                            catch { /* ignore reflection errors */ }
                        }
                        return;
                    }
                }
            }
        }

        /// <summary>Read a property value from the target. Used by record mode.</summary>
        public float ReadPropertyValue(string path)
        {
            var parts = path.Split('.');
            if (parts.Length < 2) return 0f;

            if (parts[0] == "Transform" && parts.Length == 3)
            {
                var t = Transform;
                return parts[1] switch
                {
                    "Position" => parts[2] switch { "X" => (float)t.Position.X, "Y" => (float)t.Position.Y, "Z" => (float)t.Position.Z, _ => 0f },
                    "Rotation" => parts[2] switch { "X" => (float)t.Rotation.X, "Y" => (float)t.Rotation.Y, "Z" => (float)t.Rotation.Z, _ => 0f },
                    "Scale" => parts[2] switch { "X" => (float)t.Scale.X, "Y" => (float)t.Scale.Y, "Z" => (float)t.Scale.Z, _ => 0f },
                    _ => 0f
                };
            }

            if (parts[0] == "MeshRenderer" && parts.Length == 3 && parts[1] == "Color")
            {
                var mr = GetComponent<MeshRenderer>();
                if (mr == null) return 0f;
                var c = mr.Color;
                return parts[2] switch
                {
                    "R" => c.R / 255f, "G" => c.G / 255f, "B" => c.B / 255f, "A" => c.A / 255f, _ => 0f
                };
            }

            if (parts[0] == "Light" && parts.Length == 2)
            {
                var light = GetComponent<Light>();
                if (light == null) return 0f;
                return parts[1] switch { "Intensity" => light.Intensity, "Range" => light.Range, _ => 0f };
            }

            if (parts[0] == "Camera" && parts.Length == 2)
            {
                var cam = GetComponent<Camera>();
                if (cam == null) return 0f;
                return parts[1] switch { "FieldOfView" => cam.FieldOfView, _ => 0f };
            }

            // Generic reflection
            if (parts.Length == 2 && gameObject != null)
            {
                foreach (var b in gameObject.Behaviors)
                {
                    if (b.GetType().Name == parts[0])
                    {
                        var prop = b.GetType().GetProperty(parts[1], BindingFlags.Public | BindingFlags.Instance);
                        if (prop != null && prop.CanRead)
                        {
                            try
                            {
                                var val = prop.GetValue(b);
                                if (val is float f) return f;
                                if (val is double d) return (float)d;
                                if (val is int iv) return iv;
                            }
                            catch { }
                        }
                        return 0f;
                    }
                }
            }

            return 0f;
        }

        /// <summary>Get a list of all animatable property paths on this GameObject.</summary>
        public static List<string> GetAnimatableProperties(GameObject? go)
        {
            var paths = new List<string>
            {
                "Transform.Position.X", "Transform.Position.Y", "Transform.Position.Z",
                "Transform.Rotation.X", "Transform.Rotation.Y", "Transform.Rotation.Z",
                "Transform.Scale.X", "Transform.Scale.Y", "Transform.Scale.Z"
            };

            if (go == null) return paths;

            foreach (var b in go.Behaviors)
            {
                if (b is MeshRenderer)
                {
                    paths.Add("MeshRenderer.Color.R");
                    paths.Add("MeshRenderer.Color.G");
                    paths.Add("MeshRenderer.Color.B");
                    paths.Add("MeshRenderer.Color.A");
                }
                else if (b is Light)
                {
                    paths.Add("Light.Intensity");
                    paths.Add("Light.Range");
                }
                else if (b is Camera)
                {
                    paths.Add("Camera.FieldOfView");
                }
                else if (b is not Animator)
                {
                    // Add float/double/int [Persist] properties
                    var type = b.GetType();
                    foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!prop.CanRead || !prop.CanWrite) continue;
                        if (prop.GetCustomAttribute<PersistAttribute>() == null) continue;
                        if (prop.PropertyType == typeof(float) || prop.PropertyType == typeof(double) || prop.PropertyType == typeof(int))
                            paths.Add($"{type.Name}.{prop.Name}");
                    }
                }
            }

            return paths;
        }

        // ── Serialization DTO helpers ──

        /// <summary>Persist-friendly DTO for an animation state.</summary>
        public class AnimStateDTO
        {
            public string Name { get; set; } = "";
            public string ClipPath { get; set; } = "";
            /// <summary>Path to bone animation clip (.boneanim file). Empty if none.</summary>
            public string BoneClipPath { get; set; } = "";
            public float Speed { get; set; } = 1f;
            public float EditorX { get; set; }
            public float EditorY { get; set; }
            /// <summary>Layer index (0 = base layer).</summary>
            public int Layer { get; set; }
            /// <summary>Blend tree motion; null for clip states.</summary>
            public BlendTreeDTO? BlendTree { get; set; }
        }

        /// <summary>Persist-friendly DTO for a blend tree.</summary>
        public class BlendTreeDTO
        {
            public BlendTreeType Type { get; set; } = BlendTreeType.Simple1D;
            public string ParameterX { get; set; } = "Speed";
            public string ParameterY { get; set; } = "";
            public List<BlendChildDTO> Children { get; set; } = new();
        }

        /// <summary>Persist-friendly DTO for one blend tree motion.</summary>
        public class BlendChildDTO
        {
            public string ClipPath { get; set; } = "";
            public string BoneClipPath { get; set; } = "";
            public float Threshold { get; set; }
            public float PosX { get; set; }
            public float PosY { get; set; }
            public float Speed { get; set; } = 1f;
        }

        /// <summary>Persist-friendly DTO for a transition.</summary>
        public class AnimTransitionDTO
        {
            public string FromState { get; set; } = "";
            public string ToState { get; set; } = "";
            /// <summary>Legacy (v1) single condition; v2 mirrors the first condition here for older readers.</summary>
            public string Condition { get; set; } = "";
            public float ConditionValue { get; set; } = 1f;
            public bool BoolCondition { get; set; } = true;
            public float TransitionDuration { get; set; } = 0.2f;
            public bool HasExitTime { get; set; }
            public float ExitTime { get; set; } = 0.9f;
            /// <summary>1 = legacy single condition, 2 = <see cref="Conditions"/> list.</summary>
            public int Version { get; set; } = 1;
            public int Layer { get; set; }
            public List<AnimConditionDTO>? Conditions { get; set; }
        }

        /// <summary>Persist-friendly DTO for a transition condition.</summary>
        public class AnimConditionDTO
        {
            public string Parameter { get; set; } = "";
            public AnimConditionMode Mode { get; set; } = AnimConditionMode.If;
            public float Threshold { get; set; }
            public bool LegacyBool { get; set; } = true;
        }

        /// <summary>Persist-friendly DTO for a layer (stored in <see cref="LayersJson"/>).</summary>
        public class AnimLayerDTO
        {
            public string Name { get; set; } = "";
            public float Weight { get; set; } = 1f;
            public AnimationLayerBlendMode BlendMode { get; set; }
            public List<string>? MaskBones { get; set; }
            public bool MaskIncludeDescendants { get; set; } = true;
            public string DefaultState { get; set; } = "";
        }

        /// <summary>Persist-friendly DTO for a parameter (stored in <see cref="ParametersJson"/>).</summary>
        public class AnimParameterDTO
        {
            public string Name { get; set; } = "";
            public AnimatorParameterType Type { get; set; }
            public float DefaultFloat { get; set; }
            public int DefaultInt { get; set; }
            public bool DefaultBool { get; set; }
        }

        static readonly System.Text.Json.JsonSerializerOptions s_dtoJson = new()
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        static T? ParseJson<T>(string? json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return System.Text.Json.JsonSerializer.Deserialize<T>(json, s_dtoJson); }
            catch { return null; }
        }

        static BlendTree? BlendTreeFromDTO(BlendTreeDTO? dto, string name)
        {
            if (dto == null) return null;
            var bt = new BlendTree
            {
                Name = name,
                Type = dto.Type,
                ParameterX = dto.ParameterX ?? "",
                ParameterY = dto.ParameterY ?? ""
            };
            if (dto.Children != null)
            {
                foreach (var c in dto.Children)
                {
                    bt.Children.Add(new BlendTreeChild
                    {
                        PropertyClip = AnimationClipAsset.Load(c.ClipPath),
                        Clip = string.IsNullOrWhiteSpace(c.BoneClipPath) ? null : BoneAnimationClipAsset.Load(c.BoneClipPath),
                        Threshold = c.Threshold,
                        Position = new SN.Vector2(c.PosX, c.PosY),
                        Speed = c.Speed
                    });
                }
            }
            return bt;
        }

        static BlendTreeDTO BlendTreeToDTO(BlendTree bt)
        {
            var dto = new BlendTreeDTO { Type = bt.Type, ParameterX = bt.ParameterX, ParameterY = bt.ParameterY };
            foreach (var c in bt.Children)
            {
                dto.Children.Add(new BlendChildDTO
                {
                    ClipPath = c.PropertyClip != null ? AnimationClipAsset.GetPath(c.PropertyClip) ?? "" : "",
                    BoneClipPath = c.Clip != null ? BoneAnimationClipAsset.GetPath(c.Clip) ?? "" : "",
                    Threshold = c.Threshold,
                    PosX = c.Position.X,
                    PosY = c.Position.Y,
                    Speed = c.Speed
                });
            }
            return dto;
        }

        /// <summary>Rebuild runtime state machine from persisted DTO lists.</summary>
        private void RebuildFromDTO()
        {
            _layers.Clear();
            _layers.Add(new AnimationLayer { Name = "Base Layer" });
            _parameters.Clear();

            var layerDtos = ParseJson<List<AnimLayerDTO>>(LayersJson);
            if (layerDtos != null)
            {
                for (int i = 0; i < layerDtos.Count; i++)
                {
                    var d = layerDtos[i];
                    var L = i == 0 ? _layers[0] : new AnimationLayer();
                    L.Name = string.IsNullOrWhiteSpace(d.Name) ? (i == 0 ? "Base Layer" : $"Layer {i}") : d.Name;
                    L.Weight = i == 0 ? 1f : Math.Clamp(d.Weight, 0f, 1f);
                    L.BlendMode = d.BlendMode;
                    L.MaskBones = d.MaskBones != null ? new List<string>(d.MaskBones) : new List<string>();
                    L.MaskIncludeDescendants = d.MaskIncludeDescendants;
                    L.DefaultStateName = d.DefaultState ?? "";
                    if (i > 0) _layers.Add(L);
                }
            }

            var paramDtos = ParseJson<List<AnimParameterDTO>>(ParametersJson);
            if (paramDtos != null)
            {
                foreach (var p in paramDtos)
                {
                    if (string.IsNullOrWhiteSpace(p.Name)) continue;
                    _parameters.Add(new AnimatorParameter
                    {
                        Name = p.Name,
                        Type = p.Type,
                        DefaultFloat = p.DefaultFloat,
                        DefaultInt = p.DefaultInt,
                        DefaultBool = p.DefaultBool
                    });
                }
            }

            foreach (var dto in StateList)
            {
                if (string.IsNullOrEmpty(dto.Name)) continue;
                var L = LayerForIndex(dto.Layer);

                var clip = AnimationClipAsset.Load(dto.ClipPath);
                BoneAnimationClip? boneClip = null;
                if (!string.IsNullOrWhiteSpace(dto.BoneClipPath))
                    boneClip = BoneAnimationClipAsset.Load(dto.BoneClipPath);

                L.States[dto.Name] = new AnimState
                {
                    Name = dto.Name,
                    Clip = clip,
                    BoneClip = boneClip,
                    BlendTree = BlendTreeFromDTO(dto.BlendTree, dto.Name),
                    Speed = dto.Speed,
                    EditorPosition = new SN.Vector2(dto.EditorX, dto.EditorY)
                };
            }

            foreach (var dto in TransitionList)
            {
                var L = LayerForIndex(dto.Layer);
                var t = new AnimTransition
                {
                    FromState = dto.FromState ?? "",
                    ToState = dto.ToState ?? "",
                    TransitionDuration = dto.TransitionDuration,
                    HasExitTime = dto.HasExitTime,
                    ExitTime = dto.ExitTime
                };
                if (dto.Conditions != null && (dto.Version >= 2 || dto.Conditions.Count > 0))
                {
                    foreach (var c in dto.Conditions)
                        t.Conditions.Add(new AnimCondition
                        {
                            Parameter = c.Parameter ?? "",
                            Mode = c.Mode,
                            Threshold = c.Threshold,
                            LegacyBool = c.LegacyBool
                        });
                }
                else
                {
                    // v1 data: one optional condition stored inline.
                    t.Condition = dto.Condition ?? "";
                    t.ConditionValue = dto.ConditionValue;
                    t.BoolCondition = dto.BoolCondition;
                    t.MigrateLegacyCondition();
                }
                L.Transitions.Add(t);
            }

            for (int i = 0; i < _layers.Count; i++)
                EnterDefaultState(_layers[i], i);

            _built = true;
            _paramsSeeded = false;
            SeedParameterDefaults();
            DefinitionVersion++;
        }

        AnimationLayer LayerForIndex(int index)
        {
            if (index < 0) index = 0;
            while (_layers.Count <= index)
                _layers.Add(new AnimationLayer { Name = $"Layer {_layers.Count}" });
            return _layers[index];
        }

        /// <summary>
        /// Old scenes dropped StateList on save. Rebuild Idle/Walk/Run/… from the
        /// skinned model's sibling <c>_Animations</c> folder when nothing is persisted.
        /// </summary>
        private void TryRecoverStatesFromModel()
        {
            var modelPath = FindModelPath(gameObject);
            if (string.IsNullOrWhiteSpace(modelPath)) return;
            if (modelPath == _recoverAttemptedFor) return;
            _recoverAttemptedFor = modelPath;

            var proj = ProjectService.Current;
            if (proj == null) { _recoverAttemptedFor = null; return; }

            var animDirRel = Path.ChangeExtension(modelPath, null) + "_Animations";
            var animDirAbs = Path.Combine(proj.RootPath, animDirRel);
            if (!Directory.Exists(animDirAbs)) return;

            string[] files;
            try { files = Directory.GetFiles(animDirAbs, "*.boneanim"); }
            catch { return; }
            if (files.Length == 0) return;

            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            StateList.Clear();
            foreach (var file in files)
            {
                var relPath = Path.GetRelativePath(proj.RootPath, file).Replace('\\', '/');
                var clip = BoneAnimationClipAsset.Load(relPath);
                if (clip == null) continue;
                var name = string.IsNullOrWhiteSpace(clip.Name)
                    ? Path.GetFileNameWithoutExtension(file)
                    : clip.Name;
                StateList.Add(new AnimStateDTO
                {
                    Name = name,
                    BoneClipPath = relPath,
                    Speed = 1f,
                    EditorX = StateList.Count * 200f
                });
            }

            if (StateList.Count == 0) return;
            if (string.IsNullOrEmpty(DefaultStateName))
            {
                var idle = StateList.FirstOrDefault(s =>
                    string.Equals(s.Name, "Idle", StringComparison.OrdinalIgnoreCase));
                DefaultStateName = idle?.Name ?? StateList[0].Name;
            }
            RebuildFromDTO();
        }

        static string? FindModelPath(GameObject? go)
        {
            if (go == null) return null;
            foreach (var b in go.Behaviors)
            {
                if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                    return mf.ModelPath;
            }
            foreach (var child in go.Children)
            {
                var found = FindModelPath(child);
                if (found != null) return found;
            }
            return null;
        }

        static bool IsDefaultLayerSetup(List<AnimationLayer> layers)
        {
            if (layers.Count != 1) return false;
            var b = layers[0];
            return b.Name == "Base Layer" && b.MaskBones.Count == 0 && b.BlendMode == AnimationLayerBlendMode.Override;
        }

        /// <summary>Sync runtime states/transitions/layers/parameters back to the persisted fields.</summary>
        public void SyncToDTO()
        {
            EnsureBuilt();
            if (!_built) return;

            StateList.Clear();
            TransitionList.Clear();
            for (int li = 0; li < _layers.Count; li++)
            {
                var L = _layers[li];
                foreach (var (name, state) in L.States)
                {
                    StateList.Add(new AnimStateDTO
                    {
                        Name = name,
                        ClipPath = state.Clip != null ? AnimationClipAsset.GetPath(state.Clip) ?? "" : "",
                        BoneClipPath = state.BoneClip != null ? BoneAnimationClipAsset.GetPath(state.BoneClip) ?? "" : "",
                        Speed = state.Speed,
                        EditorX = state.EditorPosition.X,
                        EditorY = state.EditorPosition.Y,
                        Layer = li,
                        BlendTree = state.BlendTree != null ? BlendTreeToDTO(state.BlendTree) : null
                    });
                }

                foreach (var t in L.Transitions)
                {
                    t.MigrateLegacyCondition();
                    var dto = new AnimTransitionDTO
                    {
                        FromState = t.FromState,
                        ToState = t.ToState,
                        TransitionDuration = t.TransitionDuration,
                        HasExitTime = t.HasExitTime,
                        ExitTime = t.ExitTime,
                        Version = StateMachineFormatVersion,
                        Layer = li,
                        Conditions = new List<AnimConditionDTO>(t.Conditions.Count)
                    };
                    foreach (var c in t.Conditions)
                        dto.Conditions.Add(new AnimConditionDTO
                        {
                            Parameter = c.Parameter,
                            Mode = c.Mode,
                            Threshold = c.Threshold,
                            LegacyBool = c.LegacyBool
                        });

                    // Mirror the first condition into the v1 fields so older readers keep a usable transition.
                    if (t.Conditions.Count > 0)
                    {
                        var c0 = t.Conditions[0];
                        dto.Condition = c0.Parameter;
                        dto.BoolCondition = c0.Mode switch
                        {
                            AnimConditionMode.IfNot => false,
                            AnimConditionMode.Legacy => c0.LegacyBool,
                            _ => true
                        };
                        dto.ConditionValue = c0.Mode is AnimConditionMode.Greater or AnimConditionMode.Less
                            or AnimConditionMode.Equals or AnimConditionMode.NotEquals or AnimConditionMode.Legacy
                            ? c0.Threshold : 1f;
                    }
                    TransitionList.Add(dto);
                }
            }

            if (IsDefaultLayerSetup(_layers))
                LayersJson = "";
            else
            {
                var layers = new List<AnimLayerDTO>(_layers.Count);
                foreach (var L in _layers)
                    layers.Add(new AnimLayerDTO
                    {
                        Name = L.Name,
                        Weight = L.Weight,
                        BlendMode = L.BlendMode,
                        MaskBones = L.MaskBones.Count > 0 ? new List<string>(L.MaskBones) : null,
                        MaskIncludeDescendants = L.MaskIncludeDescendants,
                        DefaultState = L.DefaultStateName
                    });
                LayersJson = System.Text.Json.JsonSerializer.Serialize(layers, s_dtoJson);
            }

            if (_parameters.Count == 0)
                ParametersJson = "";
            else
            {
                var ps = new List<AnimParameterDTO>(_parameters.Count);
                foreach (var p in _parameters)
                    ps.Add(new AnimParameterDTO
                    {
                        Name = p.Name,
                        Type = p.Type,
                        DefaultFloat = p.DefaultFloat,
                        DefaultInt = p.DefaultInt,
                        DefaultBool = p.DefaultBool
                    });
                ParametersJson = System.Text.Json.JsonSerializer.Serialize(ps, s_dtoJson);
            }

            if (string.IsNullOrEmpty(DefaultStateName))
                DefaultStateName = _layers[0].CurrentState?.Name ?? "";
        }
    }
}

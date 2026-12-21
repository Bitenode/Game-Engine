using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Game_Engine.Core;
using Game_Engine.Core.Animation;
using Game_Engine.Core.Component;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>Receives animation events fired by <see cref="Animator"/>.</summary>
public sealed class AnimEventProbe : Behavior
{
    public readonly List<string> Calls = new();

    public void Ping() => Calls.Add("Ping");
    public void Footstep(string foot) => Calls.Add("Footstep:" + foot);
    public void Hit(float amount) => Calls.Add("Hit:" + amount.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public void Info(AnimationEvent evt) => Calls.Add("Info:" + evt.IntParam);
}

[Collection("EngineStaticState")]
public sealed class AnimatorTests : IDisposable
{
    readonly string _tempDir;

    public AnimatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AnimatorTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Time.Reset();
        AnimationClipAsset.ClearCache();
        BoneAnimationClipAsset.ClearCache();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "AnimatorTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        Time.Reset();
        AnimationClipAsset.ClearCache();
        BoneAnimationClipAsset.ClearCache();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ── Helpers ──

    static AnimationClip PropClip(string name, float duration = 1f, bool loop = true)
        => new() { Name = name, Duration = duration, Loop = loop };

    static AnimationClip ConstClip(string name, string path, float value)
    {
        var c = PropClip(name);
        c.SetKey(path, 0f, value);
        c.SetKey(path, 1f, value);
        return c;
    }

    static BoneKeyframe Key(float t, float x, float y = 0f, float z = 0f)
        => new(t, new SN.Vector3(x, y, z), SN.Quaternion.Identity, SN.Vector3.One);

    static BoneTrack Track(string bone, int index, params BoneKeyframe[] keys)
        => new() { BoneName = bone, BoneIndex = index, Keyframes = keys.ToList() };

    static BoneAnimationClip BoneClip(string name, float duration, bool loop, params BoneTrack[] tracks)
        => new() { Name = name, Duration = duration, Loop = loop, Tracks = tracks.ToList() };

    static (GameObject go, Animator anim) NewAnimator(string name = "Actor")
    {
        var go = new GameObject(name);
        var anim = go.AddBehavior<Animator>();
        return (go, anim);
    }

    static void AssertClose(float expected, float actual, float eps = 1e-3f)
        => Assert.True(MathF.Abs(expected - actual) <= eps, $"expected {expected}, got {actual}");

    // ── Multi-condition transitions ──

    [Fact]
    public void Transition_WithMultipleConditions_RequiresAllOfThem()
    {
        var (_, anim) = NewAnimator();
        anim.AddState("Idle", PropClip("Idle"));
        anim.AddState("Run", PropClip("Run"));
        var t = new AnimTransition { FromState = "Idle", ToState = "Run", TransitionDuration = 0f, HasExitTime = false };
        t.Conditions.Add(new AnimCondition("Speed", AnimConditionMode.Greater, 0.5f));
        t.Conditions.Add(new AnimCondition("Grounded", AnimConditionMode.If));
        t.Conditions.Add(new AnimCondition("Lives", AnimConditionMode.NotEquals, 0f));
        anim.AddTransition(t);

        anim.SetFloat("Speed", 1f);
        anim.SetBool("Grounded", false);
        anim.SetInt("Lives", 3);
        anim.Evaluate(0.016f);
        Assert.Equal("Idle", anim.CurrentStateName);

        anim.SetBool("Grounded", true);
        anim.SetInt("Lives", 0);
        anim.Evaluate(0.016f);
        Assert.Equal("Idle", anim.CurrentStateName);

        anim.SetFloat("Speed", 0.5f); // Greater is strict
        anim.SetInt("Lives", 2);
        anim.Evaluate(0.016f);
        Assert.Equal("Idle", anim.CurrentStateName);

        anim.SetFloat("Speed", 0.6f);
        anim.Evaluate(0.016f);
        Assert.Equal("Run", anim.CurrentStateName);
    }

    [Fact]
    public void Transition_ExitTimeAndCondition_AreCombinedWithAnd_AndTriggerIsConsumed()
    {
        var (_, anim) = NewAnimator();
        anim.AddState("Attack", PropClip("Attack", 1f, loop: false));
        anim.AddState("Idle", PropClip("Idle"));
        var t = new AnimTransition { FromState = "Attack", ToState = "Idle", HasExitTime = true, ExitTime = 0.9f, TransitionDuration = 0f };
        t.Conditions.Add(new AnimCondition("Done", AnimConditionMode.Trigger));
        anim.AddTransition(t);

        anim.SetTrigger("Done");
        anim.Evaluate(0.5f);                       // trigger set, exit time not reached
        Assert.Equal("Attack", anim.CurrentStateName);
        Assert.True(anim.GetBool("Done"));

        anim.Evaluate(0.5f);                       // both satisfied
        Assert.Equal("Idle", anim.CurrentStateName);
        Assert.False(anim.GetBool("Done"));        // trigger consumed
    }

    [Fact]
    public void Transition_IntAndBoolModes_EvaluateCorrectly()
    {
        var (_, anim) = NewAnimator();
        anim.SetInt("Ammo", 3);
        anim.SetBool("Crouch", false);
        Assert.True(anim.EvaluateCondition(new AnimCondition("Ammo", AnimConditionMode.Equals, 3f)));
        Assert.False(anim.EvaluateCondition(new AnimCondition("Ammo", AnimConditionMode.NotEquals, 3f)));
        Assert.True(anim.EvaluateCondition(new AnimCondition("Ammo", AnimConditionMode.Greater, 2f)));
        Assert.True(anim.EvaluateCondition(new AnimCondition("Ammo", AnimConditionMode.Less, 4f)));
        Assert.False(anim.EvaluateCondition(new AnimCondition("Ammo", AnimConditionMode.Less, 3f)));
        Assert.True(anim.EvaluateCondition(new AnimCondition("Crouch", AnimConditionMode.IfNot)));
        Assert.False(anim.EvaluateCondition(new AnimCondition("Crouch", AnimConditionMode.If)));
    }

    // ── Legacy migration ──

    [Fact]
    public void LegacySingleCondition_DtoData_MigratesToConditionList()
    {
        var (_, anim) = NewAnimator();
        anim.StateList.Add(new Animator.AnimStateDTO { Name = "Idle", Speed = 1f });
        anim.StateList.Add(new Animator.AnimStateDTO { Name = "Run", Speed = 1f });
        anim.StateList.Add(new Animator.AnimStateDTO { Name = "Fast", Speed = 1f });
        // v1 transitions: one inline condition each, no Conditions list.
        anim.TransitionList.Add(new Animator.AnimTransitionDTO { FromState = "Idle", ToState = "Run", Condition = "Moving", BoolCondition = true, TransitionDuration = 0f });
        anim.TransitionList.Add(new Animator.AnimTransitionDTO { FromState = "Run", ToState = "Fast", Condition = "Speed", ConditionValue = 0.5f, TransitionDuration = 0f });
        anim.DefaultStateName = "Idle";

        anim.EnsureBuilt();

        Assert.Equal(2, anim.Transitions.Count);
        var t0 = anim.Transitions[0];
        Assert.Equal("", t0.Condition);
        var c0 = Assert.Single(t0.Conditions);
        Assert.Equal("Moving", c0.Parameter);
        Assert.Equal(AnimConditionMode.Legacy, c0.Mode);

        // Old semantics: bool == BoolCondition, float >= ConditionValue
        anim.SetBool("Moving", false);
        anim.Evaluate(0.016f);
        Assert.Equal("Idle", anim.CurrentStateName);
        anim.SetBool("Moving", true);
        anim.Evaluate(0.016f);
        Assert.Equal("Run", anim.CurrentStateName);

        anim.SetFloat("Speed", 0.49f);
        anim.Evaluate(0.016f);
        Assert.Equal("Run", anim.CurrentStateName);
        anim.SetFloat("Speed", 0.5f);
        anim.Evaluate(0.016f);
        Assert.Equal("Fast", anim.CurrentStateName);

        // Re-saving writes the v2 format and still mirrors the legacy fields.
        anim.SyncToDTO();
        var dto = anim.TransitionList.First(d => d.FromState == "Run");
        Assert.Equal(Animator.StateMachineFormatVersion, dto.Version);
        Assert.NotNull(dto.Conditions);
        Assert.Equal("Speed", Assert.Single(dto.Conditions!).Parameter);
        Assert.Equal("Speed", dto.Condition);
    }

    [Fact]
    public void LegacySingleCondition_OldSceneJson_MigratesOnLoad()
    {
        var (go, anim) = NewAnimator("Legacy");
        anim.AddState("Idle", PropClip("Idle"));
        anim.AddState("Jump", PropClip("Jump"));
        anim.AddTransition(new AnimTransition { FromState = "Idle", ToState = "Jump", TransitionDuration = 0f });
        var json = SceneSerialization.SerializeGameObjectToJson(go);

        // Turn the saved transition into a v1 (pre-upgrade) record.
        var root = JsonNode.Parse(json)!;
        var list = FindArray(root, "TransitionList");
        Assert.NotNull(list);
        var tr = (JsonObject)list![0]!;
        foreach (var key in tr.Select(kv => kv.Key).ToList())
        {
            var k = key.ToLowerInvariant();
            if (k is "conditions" or "version" or "layer") tr.Remove(key);
            else if (k == "condition") tr[key] = "JumpPressed";
            else if (k == "boolcondition") tr[key] = true;
            else if (k == "hasexittime") tr[key] = false;
        }

        var loaded = SceneSerialization.DeserializeGameObjectFromJson(root.ToJsonString());
        Assert.NotNull(loaded);
        var anim2 = loaded!.Behaviors.OfType<Animator>().Single();
        anim2.EnsureBuilt();
        var cond = Assert.Single(Assert.Single(anim2.Transitions).Conditions);
        Assert.Equal("JumpPressed", cond.Parameter);
        Assert.Equal(AnimConditionMode.Legacy, cond.Mode);

        anim2.Evaluate(0.016f);
        Assert.Equal("Idle", anim2.CurrentStateName);
        anim2.SetBool("JumpPressed", true);
        anim2.Evaluate(0.016f);
        Assert.Equal("Jump", anim2.CurrentStateName);
    }

    static JsonArray? FindArray(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value is JsonArray arr && arr.Count > 0)
                        return arr;
                    var found = FindArray(value, name);
                    if (found != null) return found;
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    var found = FindArray(item, name);
                    if (found != null) return found;
                }
                break;
            case JsonValue value when value.TryGetValue<string>(out var s) && s.Length > 1 && (s[0] == '{' || s[0] == '['):
                // Some serializers nest component payloads as JSON strings.
                try { return FindArray(JsonNode.Parse(s), name); } catch { }
                break;
        }
        return null;
    }

    // ── Blend trees ──

    static BlendTree Tree1D(params float[] thresholds)
    {
        var tree = new BlendTree { Type = BlendTreeType.Simple1D, ParameterX = "Speed" };
        foreach (var th in thresholds)
            tree.Children.Add(new BlendTreeChild { Threshold = th, Clip = BoneClip("c" + th, 1f, true) });
        return tree;
    }

    [Fact]
    public void BlendTree1D_WeightsExactAtThresholds_AndLinearBetween()
    {
        // Deliberately unsorted thresholds.
        var tree = Tree1D(3f, 0f, 1f);
        float[] W(float x) => tree.ComputeWeights(x);

        void Expect(float x, float w3, float w0, float w1)
        {
            var w = W(x);
            AssertClose(w3, w[0]); AssertClose(w0, w[1]); AssertClose(w1, w[2]);
            AssertClose(1f, w.Sum());
        }

        Expect(0f, 0f, 1f, 0f);
        Expect(1f, 0f, 0f, 1f);
        Expect(3f, 1f, 0f, 0f);
        Expect(0.25f, 0f, 0.75f, 0.25f);
        Expect(2f, 0.5f, 0f, 0.5f);
        Expect(-5f, 0f, 1f, 0f);   // clamped below
        Expect(10f, 1f, 0f, 0f);   // clamped above
    }

    [Theory]
    [InlineData(BlendTreeType.SimpleDirectional2D)]
    [InlineData(BlendTreeType.FreeformDirectional2D)]
    [InlineData(BlendTreeType.FreeformCartesian2D)]
    public void BlendTree2D_WeightsSumToOne_AndHitChildPositions(BlendTreeType type)
    {
        var positions = new[]
        {
            new SN.Vector2(0, 0), new SN.Vector2(0, 1), new SN.Vector2(1, 0),
            new SN.Vector2(0, -1), new SN.Vector2(-1, 0), new SN.Vector2(0, 2)
        };
        var tree = new BlendTree { Type = type, ParameterX = "X", ParameterY = "Y" };
        foreach (var p in positions)
            tree.Children.Add(new BlendTreeChild { Position = p, Clip = BoneClip("m", 1f, true) });

        for (float x = -2.5f; x <= 2.5f; x += 0.35f)
        for (float y = -2.5f; y <= 2.5f; y += 0.35f)
        {
            var w = tree.ComputeWeights(x, y);
            Assert.All(w, v => Assert.True(v >= -1e-5f && v <= 1f + 1e-5f, $"weight {v} out of range at ({x},{y})"));
            AssertClose(1f, w.Sum());
        }

        for (int i = 0; i < positions.Length; i++)
        {
            var w = tree.ComputeWeights(positions[i].X, positions[i].Y);
            AssertClose(1f, w[i], 0.02f);
        }
    }

    [Fact]
    public void BlendTreeState_BlendsBonePosesByParameter()
    {
        var (_, anim) = NewAnimator();
        var tree = new BlendTree { Type = BlendTreeType.Simple1D, ParameterX = "Speed" };
        tree.Children.Add(new BlendTreeChild { Threshold = 0f, Clip = BoneClip("Walk", 1f, true, Track("Hips", 0, Key(0, 0), Key(1, 0))) });
        tree.Children.Add(new BlendTreeChild { Threshold = 1f, Clip = BoneClip("Run", 1f, true, Track("Hips", 0, Key(0, 4), Key(1, 4))) });
        anim.AddBlendTreeState("Locomotion", tree);

        anim.SetFloat("Speed", 0.25f);
        anim.Evaluate(0.1f);
        Assert.NotNull(anim.CurrentBonePose);
        AssertClose(1f, anim.CurrentBonePose![0].Position.X);

        anim.SetFloat("Speed", 1f);
        anim.Evaluate(0.1f);
        AssertClose(4f, anim.CurrentBonePose![0].Position.X);
    }

    // ── Layers ──

    [Fact]
    public void OverrideLayer_WeightBlendsPropertyAndBonePoses()
    {
        var (go, anim) = NewAnimator();
        var baseClip = ConstClip("Base", "Transform.Position.X", 0f);
        var layerClip = ConstClip("Over", "Transform.Position.X", 10f);
        var baseBones = BoneClip("BaseB", 1f, true, Track("Hips", 0, Key(0, 0), Key(1, 0)), Track("Arm", 1, Key(0, 0), Key(1, 0)));
        var layerBones = BoneClip("OverB", 1f, true, Track("Hips", 0, Key(0, 8), Key(1, 8)), Track("Arm", 1, Key(0, 8), Key(1, 8)));

        anim.AddState("Base", baseClip, baseBones);
        int layer = anim.AddLayer("Upper", 0.25f, AnimationLayerBlendMode.Override);
        Assert.Equal(1, layer);
        anim.AddState("Over", layerClip, layerBones, 1f, layer);

        anim.Evaluate(0.1f);
        AssertClose(2.5f, (float)go.Transform.Position.X);
        AssertClose(2f, anim.CurrentBonePose![0].Position.X);
        AssertClose(2f, anim.CurrentBonePose![1].Position.X);

        anim.SetLayerWeight(layer, 1f);
        anim.Evaluate(0.1f);
        AssertClose(10f, (float)go.Transform.Position.X);
        AssertClose(8f, anim.CurrentBonePose![0].Position.X);

        // Mask: only "Arm" is affected by the layer.
        anim.SetLayerMask(layer, new[] { "Arm" }, includeDescendants: false);
        anim.Evaluate(0.1f);
        AssertClose(0f, anim.CurrentBonePose![0].Position.X);
        AssertClose(8f, anim.CurrentBonePose![1].Position.X);

        anim.SetLayerWeight(layer, 0f);
        anim.Evaluate(0.1f);
        AssertClose(0f, (float)go.Transform.Position.X);
        AssertClose(0f, anim.CurrentBonePose![1].Position.X);
    }

    [Fact]
    public void AdditiveLayer_AddsDeltaFromFirstFrame()
    {
        var (_, anim) = NewAnimator();
        anim.AddState("Base", BoneClip("Base", 1f, true, Track("Hips", 0, Key(0, 1), Key(1, 1))));
        int layer = anim.AddLayer("Lean", 0.5f, AnimationLayerBlendMode.Additive);
        anim.AddState("Lean", BoneClip("Lean", 1f, true, Track("Hips", 0, Key(0, 0), Key(1, 4))), 1f, layer);

        anim.Evaluate(0.5f); // layer at t=0.5 → +2 over its first frame, weight 0.5 → +1
        AssertClose(2f, anim.CurrentBonePose![0].Position.X);
    }

    [Fact]
    public void Layers_RunIndependentStateMachines()
    {
        var (_, anim) = NewAnimator();
        anim.AddState("Idle", PropClip("Idle"));
        int layer = anim.AddLayer("Upper", 1f);
        anim.AddState("ArmsDown", PropClip("ArmsDown"), 1f, layer);
        anim.AddState("Wave", PropClip("Wave"), 1f, layer);
        var t = new AnimTransition { FromState = "ArmsDown", ToState = "Wave", TransitionDuration = 0f };
        t.Conditions.Add(new AnimCondition("Waving", AnimConditionMode.If));
        anim.AddTransition(t, layer);

        anim.SetBool("Waving", true);
        anim.Evaluate(0.016f);
        Assert.Equal("Idle", anim.CurrentStateName);
        Assert.Equal("Wave", anim.GetCurrentStateName(layer));
    }

    // ── Root motion ──

    [Fact]
    public void RootMotion_AppliesRootDeltaToTransform_AndZeroesRootTranslation()
    {
        var (go, anim) = NewAnimator();
        anim.ApplyRootMotion = true;
        anim.RootBoneName = "Hips";
        var clip = BoneClip("WalkFwd", 1f, true,
            Track("Hips", 0, Key(0, 0, 0.9f, 0), Key(1, 0, 0.9f, 2)),
            Track("Spine", 1, Key(0, 0, 0.3f, 0), Key(1, 0, 0.3f, 0)));
        anim.AddState("Walk", clip);

        anim.Evaluate(0.25f);
        AssertClose(0.5f, (float)go.Transform.Position.Z);
        AssertClose(0f, (float)go.Transform.Position.Y);
        AssertClose(0.5f, anim.LastRootMotionDelta.Z);

        var hips = anim.CurrentBonePose![0];
        AssertClose(0f, hips.Position.Z);
        AssertClose(0f, hips.Position.X);
        AssertClose(0.9f, hips.Position.Y);      // height kept in the pose

        // Crossing the loop boundary must not snap back: 0.25 → 1.25 is exactly one cycle (2 units).
        anim.Evaluate(1f);
        AssertClose(2.5f, (float)go.Transform.Position.Z);

        // Rotated character: displacement follows the facing direction, magnitude preserved.
        go.Transform.Position = new Vector3(0, 0, 0);
        go.Transform.Rotation = new Vector3(0, 90, 0);
        anim.Evaluate(0.25f);
        var p = go.Transform.Position;
        AssertClose(0.5f, (float)Math.Sqrt(p.X * p.X + p.Z * p.Z));
        Assert.True(Math.Abs(p.X) > 0.4, "delta should be rotated into the X axis");

        // Disabled → transform untouched, root translation stays in the pose.
        anim.ApplyRootMotion = false;
        go.Transform.Position = new Vector3(0, 0, 0);
        anim.Evaluate(0.25f);
        AssertClose(0f, (float)go.Transform.Position.Z);
        Assert.NotEqual(0f, anim.CurrentBonePose![0].Position.Z);
    }

    // ── Events ──

    [Fact]
    public void AnimationEvents_FireAtTheirTime_OnBehaviors()
    {
        var (go, anim) = NewAnimator();
        var probe = (AnimEventProbe)go.AddBehavior(new AnimEventProbe());
        var clip = PropClip("Walk");
        clip.AddEvent(0f, "Ping");
        clip.AddEvent(0.5f, "Footstep", stringParam: "L");
        clip.AddEvent(0.75f, "Hit", floatParam: 2.5f);
        clip.AddEvent(0.8f, "Info", intParam: 7);
        anim.AddState("Walk", clip);

        anim.Evaluate(0.25f);
        Assert.Equal(new[] { "Ping" }, probe.Calls);

        anim.Evaluate(0.3f);   // t = 0.55
        Assert.Equal(new[] { "Ping", "Footstep:L" }, probe.Calls);

        anim.Evaluate(0.3f);   // t = 0.85
        Assert.Equal(new[] { "Ping", "Footstep:L", "Hit:2.5", "Info:7" }, probe.Calls);

        anim.Evaluate(0.2f);   // wraps to 0.05 → t=0 event fires again
        Assert.Equal(new[] { "Ping", "Footstep:L", "Hit:2.5", "Info:7", "Ping" }, probe.Calls);

        probe.Enabled = false;
        anim.Evaluate(0.5f);
        Assert.Equal(5, probe.Calls.Count);
    }

    [Fact]
    public void BoneClipEvents_FireAndPersistWithClip()
    {
        var (go, anim) = NewAnimator();
        var probe = (AnimEventProbe)go.AddBehavior(new AnimEventProbe());
        var clip = BoneClip("Run", 1f, true, Track("Hips", 0, Key(0, 0), Key(1, 0)));
        clip.Events.Add(new AnimationEvent { Time = 0.4f, MethodName = "Footstep", StringParam = "R" });
        BoneAnimationClipAsset.Save(clip, "Assets/Anim/run.boneanim");

        BoneAnimationClipAsset.ClearCache();
        var reloaded = BoneAnimationClipAsset.Load("Assets/Anim/run.boneanim");
        Assert.NotNull(reloaded);
        var ev = Assert.Single(reloaded!.Events);
        AssertClose(0.4f, ev.Time);
        Assert.Equal("Footstep", ev.MethodName);
        Assert.Equal("R", ev.StringParam);

        anim.AddState("Run", reloaded);
        anim.Evaluate(0.3f);
        Assert.Empty(probe.Calls);
        anim.Evaluate(0.2f);
        Assert.Equal(new[] { "Footstep:R" }, probe.Calls);
    }

    // ── Persistence round-trip ──

    [Fact]
    public void SceneRoundTrip_PreservesStatesTransitionsLayersBlendTreesAndParameters()
    {
        var idle = BoneClip("Idle", 2f, true, Track("Hips", 0, Key(0, 0), Key(2, 0)));
        var walk = BoneClip("Walk", 1f, true, Track("Hips", 0, Key(0, 0), Key(1, 1)));
        var run = BoneClip("Run", 0.5f, true, Track("Hips", 0, Key(0, 0), Key(0.5f, 1)));
        BoneAnimationClipAsset.Save(idle, "Assets/Anim/idle.boneanim");
        BoneAnimationClipAsset.Save(walk, "Assets/Anim/walk.boneanim");
        BoneAnimationClipAsset.Save(run, "Assets/Anim/run.boneanim");
        var wave = PropClip("Wave");
        wave.SetKey("Transform.Scale.Y", 0f, 1f);
        wave.SetKey("Transform.Scale.Y", 1f, 2f);
        wave.AddEvent(0.5f, "Footstep", "wave");
        AnimationClipAsset.Save(wave, "Assets/Anim/wave.anim");

        var (go, anim) = NewAnimator("Hero");
        anim.ApplyRootMotion = true;
        anim.RootBoneName = "Hips";
        anim.RootMotionScale = 2f;
        anim.AddParameter("Speed", AnimatorParameterType.Float).DefaultFloat = 0.25f;
        anim.AddParameter("Grounded", AnimatorParameterType.Bool).DefaultBool = true;
        anim.AddParameter("Jump", AnimatorParameterType.Trigger);
        anim.AddParameter("Lives", AnimatorParameterType.Int).DefaultInt = 3;

        anim.AddState("Idle", idle);
        var tree = new BlendTree { Type = BlendTreeType.Simple1D, ParameterX = "Speed" };
        tree.Children.Add(new BlendTreeChild { Clip = walk, Threshold = 0f });
        tree.Children.Add(new BlendTreeChild { Clip = run, Threshold = 1f, Speed = 1.5f });
        anim.AddBlendTreeState("Locomotion", tree);
        var dir = new BlendTree { Type = BlendTreeType.FreeformCartesian2D, ParameterX = "MoveX", ParameterY = "MoveY" };
        dir.Children.Add(new BlendTreeChild { Clip = walk, Position = new SN.Vector2(0, 1) });
        dir.Children.Add(new BlendTreeChild { Clip = run, Position = new SN.Vector2(1, 0) });
        anim.AddBlendTreeState("Strafe", dir, 0.8f);
        anim.DefaultStateName = "Idle";

        var t1 = new AnimTransition { FromState = "Idle", ToState = "Locomotion", TransitionDuration = 0.15f };
        t1.Conditions.Add(new AnimCondition("Speed", AnimConditionMode.Greater, 0.1f));
        t1.Conditions.Add(new AnimCondition("Grounded", AnimConditionMode.If));
        anim.AddTransition(t1);
        var t2 = new AnimTransition { FromState = AnimTransition.AnyState, ToState = "Idle", HasExitTime = true, ExitTime = 0.75f };
        t2.Conditions.Add(new AnimCondition("Lives", AnimConditionMode.Equals, 0f));
        anim.AddTransition(t2);

        int upper = anim.AddLayer("UpperBody", 0.6f, AnimationLayerBlendMode.Additive);
        anim.SetLayerMask(upper, new[] { "Spine", "Neck" }, includeDescendants: false);
        anim.AddState("Wave", wave, 1f, upper);
        var t3 = new AnimTransition { FromState = "Wave", ToState = "Wave", TransitionDuration = 0.2f };
        t3.Conditions.Add(new AnimCondition("Jump", AnimConditionMode.Trigger));
        anim.AddTransition(t3, upper);

        var scenePath = Path.Combine(_tempDir, "anim_roundtrip.scene");
        SceneSerialization.SaveScene(scenePath, new[] { go });

        AnimationClipAsset.ClearCache();
        BoneAnimationClipAsset.ClearCache();
        var roots = SceneSerialization.LoadScene(scenePath);
        var a = roots.Single().Behaviors.OfType<Animator>().Single();
        a.EnsureBuilt();

        Assert.True(a.ApplyRootMotion);
        Assert.Equal("Hips", a.RootBoneName);
        AssertClose(2f, a.RootMotionScale);
        Assert.Equal("Idle", a.DefaultStateName);

        // Parameters
        Assert.Equal(4, a.Parameters.Count);
        Assert.Equal(AnimatorParameterType.Float, a.GetParameter("Speed")!.Type);
        AssertClose(0.25f, a.GetParameter("Speed")!.DefaultFloat);
        Assert.True(a.GetParameter("Grounded")!.DefaultBool);
        Assert.Equal(AnimatorParameterType.Trigger, a.GetParameter("Jump")!.Type);
        Assert.Equal(3, a.GetParameter("Lives")!.DefaultInt);

        // Layers
        Assert.Equal(2, a.LayerCount);
        var L1 = a.Layers[1];
        Assert.Equal("UpperBody", L1.Name);
        AssertClose(0.6f, L1.Weight);
        Assert.Equal(AnimationLayerBlendMode.Additive, L1.BlendMode);
        Assert.Equal(new[] { "Spine", "Neck" }, L1.MaskBones);
        Assert.False(L1.MaskIncludeDescendants);

        // States + blend trees
        Assert.Equal(new[] { "Idle", "Locomotion", "Strafe" }, a.States.Keys.OrderBy(k => k).ToArray());
        Assert.Equal("Idle", a.States["Idle"].BoneClip?.Name);
        var loco = a.States["Locomotion"].BlendTree;
        Assert.NotNull(loco);
        Assert.Equal(BlendTreeType.Simple1D, loco!.Type);
        Assert.Equal("Speed", loco.ParameterX);
        Assert.Equal(2, loco.Children.Count);
        Assert.Equal("Walk", loco.Children[0].Clip?.Name);
        Assert.Equal("Run", loco.Children[1].Clip?.Name);
        AssertClose(1f, loco.Children[1].Threshold);
        AssertClose(1.5f, loco.Children[1].Speed);
        var strafe = a.States["Strafe"];
        AssertClose(0.8f, strafe.Speed);
        Assert.Equal(BlendTreeType.FreeformCartesian2D, strafe.BlendTree!.Type);
        Assert.Equal("MoveY", strafe.BlendTree.ParameterY);
        AssertClose(1f, strafe.BlendTree.Children[1].Position.X);

        var layerStates = a.GetLayerStates(upper)!;
        var waveState = Assert.Single(layerStates.Values);
        Assert.Equal("Wave", waveState.Name);
        Assert.NotNull(waveState.Clip);
        Assert.Equal(2, waveState.Clip!.Tracks["Transform.Scale.Y"].Count);
        var waveEvent = Assert.Single(waveState.Clip.Events);
        Assert.Equal("wave", waveEvent.StringParam);

        // Transitions
        Assert.Equal(2, a.Transitions.Count);
        var r1 = a.Transitions.Single(t => t.FromState == "Idle");
        AssertClose(0.15f, r1.TransitionDuration);
        Assert.False(r1.HasExitTime);
        Assert.Equal(2, r1.Conditions.Count);
        Assert.Equal(AnimConditionMode.Greater, r1.Conditions[0].Mode);
        AssertClose(0.1f, r1.Conditions[0].Threshold);
        Assert.Equal(AnimConditionMode.If, r1.Conditions[1].Mode);
        var r2 = a.Transitions.Single(t => t.IsAnyState);
        Assert.True(r2.HasExitTime);
        AssertClose(0.75f, r2.ExitTime);
        Assert.Equal(AnimConditionMode.Equals, Assert.Single(r2.Conditions).Mode);
        var r3 = Assert.Single(a.GetLayerTransitions(upper)!);
        Assert.Equal(AnimConditionMode.Trigger, Assert.Single(r3.Conditions).Mode);

        // And it runs: parameter defaults are seeded, Idle → Locomotion fires once Speed > 0.1 && Grounded.
        a.Evaluate(0.016f);
        Assert.Equal("Locomotion", a.Layers[0].NextState?.Name ?? a.CurrentStateName);
    }

    [Fact]
    public void StateMachineEdits_SnapshotRestore_RoundTrips()
    {
        var (_, anim) = NewAnimator();
        anim.AddState("A", PropClip("A"));
        var before = anim.CaptureSnapshot();

        anim.AddState("B", PropClip("B"));
        anim.AddLayer("L2", 0.3f);
        anim.AddParameter("P", AnimatorParameterType.Bool);
        var after = anim.CaptureSnapshot();

        anim.RestoreSnapshot(before);
        Assert.Single(anim.States);
        Assert.Equal(1, anim.LayerCount);
        Assert.Empty(anim.Parameters);
        Assert.Single(anim.StateList);

        anim.RestoreSnapshot(after);
        Assert.Equal(2, anim.States.Count);
        Assert.Equal(2, anim.LayerCount);
        Assert.Single(anim.Parameters);
    }
}

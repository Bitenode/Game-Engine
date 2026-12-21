using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class CoroutineAndUndoTests : IDisposable
{
    public CoroutineAndUndoTests()
    {
        SceneService.Clear();
        Time.Reset();
        CoroutineScheduler.Clear();
        UndoService.Clear();
    }

    public void Dispose()
    {
        CoroutineScheduler.Clear();
        UndoService.EndPlaySession(null);
        UndoService.Clear();
        SceneService.Clear();
        Time.Reset();
    }

    sealed class Host : Behavior
    {
        public readonly List<string> Log = new();
        public int Calls;
        public void Ping() => Calls++;
    }

    static Host MakeHost()
    {
        var go = new GameObject("Host");
        var h = new Host();
        go.AddBehavior(h);
        SceneService.Add(go);
        return h;
    }

    static void Frame(float dt)
    {
        Time.BeginUpdate(dt);
        CoroutineScheduler.TickUpdate();
        CoroutineScheduler.TickEndOfFrame();
    }

    [Fact]
    public void YieldNull_ResumesNextFrame_AndRunsFirstStepImmediately()
    {
        var h = MakeHost();
        IEnumerator Routine()
        {
            h.Log.Add("a");
            yield return null;
            h.Log.Add("b");
            yield return null;
            h.Log.Add("c");
        }

        var c = h.StartCoroutine(Routine());
        Assert.Equal(new[] { "a" }, h.Log);
        Frame(0.016f);
        Assert.Equal(new[] { "a", "b" }, h.Log);
        Frame(0.016f);
        Assert.True(c.IsDone);
        Assert.Equal(new[] { "a", "b", "c" }, h.Log);
    }

    [Fact]
    public void WaitForSeconds_UsesScaledTime_AndFreezesWhilePaused()
    {
        var h = MakeHost();
        bool done = false;
        IEnumerator Routine() { yield return new WaitForSeconds(1f); done = true; }
        h.StartCoroutine(Routine());

        Time.paused = true;
        for (int i = 0; i < 10; i++) Frame(0.5f);
        Assert.False(done);

        Time.paused = false;
        Time.timeScale = 2f;
        Frame(0.3f); // 0.6 scaled
        Assert.False(done);
        Frame(0.3f); // 1.2 scaled
        Assert.True(done);
    }

    [Fact]
    public void WaitForSecondsRealtime_IgnoresTimeScale()
    {
        var h = MakeHost();
        bool done = false;
        IEnumerator Routine() { yield return new WaitForSecondsRealtime(0.5f); done = true; }
        h.StartCoroutine(Routine());
        Time.timeScale = 0f;
        Frame(0.3f);
        Assert.False(done);
        Frame(0.3f);
        Assert.True(done);
    }

    [Fact]
    public void WaitForFixedUpdate_WaitUntil_WaitWhile_AndNested()
    {
        var h = MakeHost();
        bool flag = false;
        IEnumerator Inner()
        {
            h.Log.Add("inner-start");
            yield return null;
            h.Log.Add("inner-end");
        }
        IEnumerator Outer()
        {
            yield return new WaitForFixedUpdate();
            h.Log.Add("fixed");
            yield return new WaitUntil(() => flag);
            h.Log.Add("until");
            yield return new WaitWhile(() => flag);
            h.Log.Add("while");
            yield return Inner();
            h.Log.Add("outer-end");
        }

        h.StartCoroutine(Outer());
        Frame(0.016f);
        Assert.Empty(h.Log);
        CoroutineScheduler.TickFixed();
        Assert.Equal(new[] { "fixed" }, h.Log);
        Frame(0.016f);
        Assert.Equal(new[] { "fixed" }, h.Log);
        flag = true;
        Frame(0.016f);
        Assert.Contains("until", h.Log);
        flag = false;
        Frame(0.016f);
        Assert.Contains("while", h.Log);
        Assert.Contains("inner-start", h.Log);
        Frame(0.016f);
        Assert.Equal("outer-end", h.Log[^1]);
    }

    [Fact]
    public void YieldCoroutine_WaitsForOtherCoroutine()
    {
        var h = MakeHost();
        IEnumerator Child() { yield return new WaitForSeconds(0.5f); h.Log.Add("child"); }
        IEnumerator Parent() { yield return h.StartCoroutine(Child()); h.Log.Add("parent"); }
        h.StartCoroutine(Parent());
        Frame(0.3f);
        Assert.Empty(h.Log);
        Frame(0.3f);
        Assert.Contains("child", h.Log);
        Frame(0.016f);
        Assert.Equal(new[] { "child", "parent" }, h.Log);
    }

    [Fact]
    public void StopCoroutine_DisableAndDestroy_StopRoutines()
    {
        var h = MakeHost();
        int ticks = 0;
        IEnumerator Loop() { while (true) { ticks++; yield return null; } }

        var c = h.StartCoroutine(Loop());
        Frame(0.016f);
        h.StopCoroutine(c);
        int after = ticks;
        Frame(0.016f);
        Assert.Equal(after, ticks);

        h.StartCoroutine(Loop());
        h.Enabled = false;
        after = ticks;
        Frame(0.016f);
        Assert.Equal(after, ticks);
        Assert.Equal(0, CoroutineScheduler.ActiveCount);

        h.Enabled = true;
        h.StartCoroutine(Loop());
        SceneService.Destroy(h.gameObject!);
        after = ticks;
        Frame(0.016f);
        Assert.Equal(after, ticks);
    }

    [Fact]
    public void Invoke_InvokeRepeating_CancelInvoke()
    {
        var h = MakeHost();
        h.Invoke(nameof(Host.Ping), 0.5f);
        Assert.True(h.IsInvoking(nameof(Host.Ping)));
        Frame(0.3f);
        Assert.Equal(0, h.Calls);
        Frame(0.3f);
        Assert.Equal(1, h.Calls);
        Frame(1f);
        Assert.Equal(1, h.Calls);

        int actionCalls = 0;
        h.InvokeRepeating(() => actionCalls++, 0f, 0.25f);
        Frame(0.1f);
        Assert.Equal(1, actionCalls);
        Frame(0.25f);
        Assert.Equal(2, actionCalls);
        h.CancelInvoke();
        Frame(1f);
        Assert.Equal(2, actionCalls);
        Assert.False(h.IsInvoking());
    }

    [Fact]
    public void UndoHistory_SurvivesPlaySnapshotReload_WithRemappedReferences()
    {
        var go = new GameObject("Crate");
        go.Transform.Position = new Vector3(0, 0, 0);
        var child = new GameObject("Lid");
        go.AddChild(child);
        SceneService.Add(go);

        var posProp = typeof(Transform).GetProperty(nameof(Transform.Position))!;
        UndoService.RecordPropertyChange(go.Transform, posProp, new Vector3(0, 0, 0), new Vector3(5, 0, 0));
        go.Transform.Position = new Vector3(5, 0, 0);

        GameObject captured = child;
        UndoService.RecordAction("Rename Lid", () => captured.Name = "Lid", () => captured.Name = "Top", executeNow: true);
        Assert.Equal(2, UndoService.UndoCount);

        // Play: snapshot + capture, play-mode edit, then Stop reloads the snapshot.
        var snapshot = Path.Combine(Path.GetTempPath(), $"undo_play_{Guid.NewGuid():N}.scene");
        try
        {
            var roots = new List<GameObject>(SceneService.Root);
            SceneSerialization.SaveScene(snapshot, roots);
            var capture = PlayModeUndoRemap.Capture(roots);
            UndoService.BeginPlaySession();

            UndoService.RecordAction("Play edit", () => { }, () => { });
            Assert.Equal(3, UndoService.UndoCount);

            SceneService.LoadFromFile(snapshot);
            var map = PlayModeUndoRemap.BuildMap(capture, SceneService.Root);
            UndoService.EndPlaySession(map);
        }
        finally { try { File.Delete(snapshot); } catch { } }

        Assert.Equal(2, UndoService.UndoCount);
        var restored = SceneService.Root[0];
        Assert.NotSame(go, restored);
        var restoredChild = restored.Children[0];
        Assert.Equal("Top", restoredChild.Name);

        UndoService.Undo();
        Assert.Equal("Lid", restoredChild.Name);
        UndoService.Undo();
        Assert.Equal(0, restored.Transform.Position.X, 3);
        UndoService.Redo();
        Assert.Equal(5, restored.Transform.Position.X, 3);
    }
}

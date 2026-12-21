#nullable enable
using System;
using System.Collections;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>
/// Coroutine sample: waits, then toggles a named GameObject on/off a few times.
/// Uses WaitForSeconds (pauses with Time.paused / timeScale), a nested routine, and Invoke.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class CoroutineBlinker : Behavior
{
    [Persist] public string TargetName { get; set; } = "";
    [Persist] public float StartDelay { get; set; } = 1f;
    [Persist] public float Interval { get; set; } = 0.25f;
    [Persist] public int Blinks { get; set; } = 6;

    public override void Start()
    {
        StartCoroutine(Run());
    }

    IEnumerator Run()
    {
        yield return new WaitForSeconds(Math.Max(0f, StartDelay));
        var target = SampleHelpers.FindByName(TargetName);
        if (target == null)
        {
            LogWarning($"No GameObject named '{TargetName}'.");
            yield break;
        }
        yield return Blink(target);
        Invoke(nameof(Finished), 0.5f);
    }

    IEnumerator Blink(GameObject target)
    {
        for (int i = 0; i < Blinks * 2; i++)
        {
            target.Enabled = !target.Enabled;
            yield return new WaitForSeconds(Math.Max(0.01f, Interval));
        }
        target.Enabled = true;
    }

    void Finished() => LogInfo("Blink sequence finished.");
}

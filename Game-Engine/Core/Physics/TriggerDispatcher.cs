#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;

namespace Game_Engine.Core.Physics;

internal enum ContactPhase { Enter, Stay, Exit }

/// <summary>
/// Dispatches Unity-style trigger messages to every <see cref="Behavior"/> on both GameObjects
/// involved in the overlap. The listener is the collider on the detecting body (character/rigidbody);
/// <paramref name="trigger"/> is the other volume (usually <see cref="Collider.IsTrigger"/>).
/// Also hosts the 3D collision and 2D trigger/collision message dispatch.
/// </summary>
public static class TriggerDispatcher
{
    public static void DispatchEnter(Collider? listener, Collider trigger)
    {
        if (!TryPair(listener, trigger, requireActiveHierarchy: true, out var listenerGo, out var trigGo)) return;
        DispatchToBehaviors(listenerGo, trigger, requireActive: true, static (b, o) => b.OnTriggerEnter(o));
        DispatchToBehaviors(trigGo, listener!, requireActive: true, static (b, o) => b.OnTriggerEnter(o));
    }

    public static void DispatchStay(Collider? listener, Collider trigger)
    {
        if (!TryPair(listener, trigger, requireActiveHierarchy: true, out var listenerGo, out var trigGo)) return;
        DispatchToBehaviors(listenerGo, trigger, requireActive: true, static (b, o) => b.OnTriggerStay(o));
        DispatchToBehaviors(trigGo, listener!, requireActive: true, static (b, o) => b.OnTriggerStay(o));
    }

    public static void DispatchExit(Collider? listener, Collider trigger)
    {
        if (listener == null || ReferenceEquals(listener, trigger)) return;
        var lg = listener.gameObject;
        var tg = trigger.gameObject;
        if (lg == null || tg == null) return;
        DispatchToBehaviors(lg, trigger, requireActive: false, static (b, o) => b.OnTriggerExit(o));
        DispatchToBehaviors(tg, listener, requireActive: false, static (b, o) => b.OnTriggerExit(o));
    }

    static bool TryPair(Collider? listener, Collider trigger, bool requireActiveHierarchy, out GameObject listenerGo, out GameObject trigGo)
    {
        listenerGo = null!;
        trigGo = null!;
        if (listener == null || trigger.gameObject is not { } tg) return false;
        if (listener.gameObject is not { } lg) return false;
        trigGo = tg;
        listenerGo = lg;
        if (ReferenceEquals(listener, trigger)) return false;
        if (requireActiveHierarchy)
        {
            if (!tg.IsActiveInHierarchy || !lg.IsActiveInHierarchy) return false;
        }
        return true;
    }

    static void DispatchToBehaviors(GameObject go, Collider? other, bool requireActive, Action<Behavior, Collider?> invoke)
        => DispatchToBehaviors(go, other, requireActive, invoke, "OnTrigger");

    internal static void DispatchCollision(GameObject go, Collision collision, ContactPhase phase, bool requireActive)
    {
        switch (phase)
        {
            case ContactPhase.Enter: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionEnter(c), nameof(Behavior.OnCollisionEnter)); break;
            case ContactPhase.Stay: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionStay(c), nameof(Behavior.OnCollisionStay)); break;
            default: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionExit(c), nameof(Behavior.OnCollisionExit)); break;
        }
    }

    internal static void DispatchCollision2D(GameObject go, Collision2D collision, ContactPhase phase, bool requireActive)
    {
        switch (phase)
        {
            case ContactPhase.Enter: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionEnter2D(c), nameof(Behavior.OnCollisionEnter2D)); break;
            case ContactPhase.Stay: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionStay2D(c), nameof(Behavior.OnCollisionStay2D)); break;
            default: DispatchToBehaviors(go, collision, requireActive, static (b, c) => b.OnCollisionExit2D(c), nameof(Behavior.OnCollisionExit2D)); break;
        }
    }

    internal static void DispatchTrigger2D(GameObject go, Collider2D other, ContactPhase phase, bool requireActive)
    {
        if (requireActive && !go.IsActiveInHierarchy) return;
        switch (phase)
        {
            case ContactPhase.Enter: DispatchToBehaviors(go, other, requireActive, static (b, o) => b.OnTriggerEnter2D(o), nameof(Behavior.OnTriggerEnter2D)); break;
            case ContactPhase.Stay: DispatchToBehaviors(go, other, requireActive, static (b, o) => b.OnTriggerStay2D(o), nameof(Behavior.OnTriggerStay2D)); break;
            default: DispatchToBehaviors(go, other, requireActive, static (b, o) => b.OnTriggerExit2D(o), nameof(Behavior.OnTriggerExit2D)); break;
        }
    }

    [ThreadStatic] static Stack<List<Behavior>>? t_pool;

    /// <summary>Iterates a snapshot so callbacks may add/remove components or destroy objects.</summary>
    static void DispatchToBehaviors<T>(GameObject go, T arg, bool requireActive, Action<Behavior, T> invoke, string where)
    {
        var pool = t_pool ??= new Stack<List<Behavior>>();
        var list = pool.Count > 0 ? pool.Pop() : new List<Behavior>(8);
        try
        {
            list.AddRange(go.Behaviors);
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                if (requireActive && !b.IsActiveAndEnabled) continue;
                try { invoke(b, arg); }
                catch (Exception ex) { Log.Error(ex, $"{where}@{b.GetType().Name}"); }
            }
        }
        finally
        {
            list.Clear();
            pool.Push(list);
        }
    }
}

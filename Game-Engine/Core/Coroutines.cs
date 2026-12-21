#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace Game_Engine.Core
{
    /// <summary>Base type for objects a coroutine can <c>yield return</c> to suspend itself.</summary>
    public abstract class YieldInstruction { }

    /// <summary>Suspends a coroutine for the given number of scaled seconds (frozen while paused / timeScale 0).</summary>
    public sealed class WaitForSeconds : YieldInstruction
    {
        public float Seconds { get; }
        public WaitForSeconds(float seconds) => Seconds = seconds;
    }

    /// <summary>Suspends a coroutine for the given number of unscaled (wall clock) seconds.</summary>
    public sealed class WaitForSecondsRealtime : YieldInstruction
    {
        public float Seconds { get; }
        public WaitForSecondsRealtime(float seconds) => Seconds = seconds;
    }

    /// <summary>Resumes after the next FixedUpdate step (not while physics is frozen).</summary>
    public sealed class WaitForFixedUpdate : YieldInstruction { }

    /// <summary>Resumes after every behavior's LateUpdate this frame.</summary>
    public sealed class WaitForEndOfFrame : YieldInstruction { }

    /// <summary>Base for custom waits: the coroutine stays suspended while <see cref="keepWaiting"/> is true.</summary>
    public abstract class CustomYieldInstruction : YieldInstruction
    {
        public abstract bool keepWaiting { get; }
    }

    /// <summary>Suspends until the predicate returns true (checked once per frame).</summary>
    public sealed class WaitUntil : CustomYieldInstruction
    {
        readonly Func<bool> _predicate;
        public WaitUntil(Func<bool> predicate) => _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        public override bool keepWaiting => !_predicate();
    }

    /// <summary>Suspends while the predicate returns true (checked once per frame).</summary>
    public sealed class WaitWhile : CustomYieldInstruction
    {
        readonly Func<bool> _predicate;
        public WaitWhile(Func<bool> predicate) => _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        public override bool keepWaiting => _predicate();
    }

    /// <summary>
    /// Handle returned by <see cref="Behavior.StartCoroutine(IEnumerator)"/>. Yield it from another
    /// coroutine to wait for it to finish; pass it to <see cref="Behavior.StopCoroutine(Coroutine)"/> to cancel.
    /// </summary>
    public sealed class Coroutine : YieldInstruction
    {
        internal readonly Behavior? Owner;
        internal readonly Stack<IEnumerator> Stack = new();
        internal object? Waiting;
        internal float ResumeAt;

        public bool IsDone { get; internal set; }

        internal Coroutine(Behavior? owner, IEnumerator routine)
        {
            Owner = owner;
            Stack.Push(routine);
        }
    }

    /// <summary>
    /// Drives coroutines and Invoke/InvokeRepeating timers. The play loop calls
    /// <see cref="TickUpdate"/> after Update, <see cref="TickEndOfFrame"/> after LateUpdate and
    /// <see cref="TickFixed"/> after each FixedUpdate step.
    /// </summary>
    public static class CoroutineScheduler
    {
        enum Phase { Update, Fixed, EndOfFrame }

        sealed class InvokeEntry
        {
            public Behavior Owner = null!;
            public string? Name;
            public Action? Callback;
            public float NextTime;
            public float Rate;
            public bool Cancelled;
        }

        static readonly List<Coroutine> s_active = new(64);
        static readonly List<Coroutine> s_snapshot = new(64);
        static readonly List<InvokeEntry> s_invokes = new(32);
        static readonly List<InvokeEntry> s_invokeSnapshot = new(32);
        const int MaxStepsPerResume = 10000;

        public static int ActiveCount => s_active.Count;
        public static int PendingInvokeCount => s_invokes.Count;

        /// <summary>Stop everything (play stop / scene replace).</summary>
        public static void Clear()
        {
            foreach (var c in s_active) c.IsDone = true;
            s_active.Clear();
            s_invokes.Clear();
        }

        internal static Coroutine Start(Behavior? owner, IEnumerator routine)
        {
            var c = new Coroutine(owner, routine);
            Advance(c);
            if (!c.IsDone) s_active.Add(c);
            return c;
        }

        internal static void Stop(Coroutine? c)
        {
            if (c == null || c.IsDone) return;
            c.IsDone = true;
            c.Stack.Clear();
            s_active.Remove(c);
        }

        internal static void StopRoutine(Behavior owner, IEnumerator routine)
        {
            for (int i = s_active.Count - 1; i >= 0; i--)
            {
                var c = s_active[i];
                if (!ReferenceEquals(c.Owner, owner)) continue;
                if (c.Stack.Contains(routine)) { Stop(c); }
            }
        }

        internal static void StopAll(Behavior owner)
        {
            for (int i = s_active.Count - 1; i >= 0; i--)
            {
                var c = s_active[i];
                if (ReferenceEquals(c.Owner, owner))
                {
                    c.IsDone = true;
                    c.Stack.Clear();
                    s_active.RemoveAt(i);
                }
            }
        }

        internal static bool HasAny(Behavior owner)
        {
            foreach (var c in s_active)
                if (ReferenceEquals(c.Owner, owner)) return true;
            return false;
        }

        public static void TickUpdate()
        {
            TickInvokes();
            Run(Phase.Update);
        }

        public static void TickFixed() => Run(Phase.Fixed);
        public static void TickEndOfFrame() => Run(Phase.EndOfFrame);

        static void Run(Phase phase)
        {
            if (s_active.Count == 0) return;
            s_snapshot.Clear();
            s_snapshot.AddRange(s_active);
            for (int i = 0; i < s_snapshot.Count; i++)
            {
                var c = s_snapshot[i];
                if (c.IsDone) continue;
                if (OwnerGone(c)) { Stop(c); continue; }
                if (!IsReady(c, phase)) continue;
                Advance(c);
                if (c.IsDone) s_active.Remove(c);
            }
            s_snapshot.Clear();
        }

        static bool OwnerGone(Coroutine c)
        {
            var o = c.Owner;
            if (o == null) return false;
            if (o.IsDestroyed) return true;
            var go = o.gameObject;
            return go != null && !go.IsActiveInHierarchy;
        }

        static bool IsReady(Coroutine c, Phase phase)
        {
            switch (c.Waiting)
            {
                case null:
                    return phase == Phase.Update;
                case WaitForSeconds:
                    return phase == Phase.Update && Time.time >= c.ResumeAt;
                case WaitForSecondsRealtime:
                    return phase == Phase.Update && Time.unscaledTime >= c.ResumeAt;
                case WaitForFixedUpdate:
                    return phase == Phase.Fixed;
                case WaitForEndOfFrame:
                    return phase == Phase.EndOfFrame;
                case CustomYieldInstruction custom:
                    if (phase != Phase.Update) return false;
                    try { return !custom.keepWaiting; }
                    catch (Exception ex) { Log.Error(ex, "Coroutine wait predicate"); c.IsDone = true; return false; }
                case Coroutine other:
                    return phase == Phase.Update && other.IsDone;
                default:
                    return phase == Phase.Update;
            }
        }

        static void Advance(Coroutine c)
        {
            c.Waiting = null;
            int guard = 0;
            while (c.Stack.Count > 0)
            {
                if (++guard > MaxStepsPerResume)
                {
                    Log.Warning("[Coroutine] Stopped a coroutine that yielded nested enumerators too many times in one frame.");
                    break;
                }

                var top = c.Stack.Peek();
                bool moved;
                try { moved = top.MoveNext(); }
                catch (Exception ex)
                {
                    Log.Error(ex, c.Owner != null ? $"{c.Owner.GetType().Name} coroutine" : "Coroutine");
                    break;
                }
                if (c.IsDone) return;

                if (!moved)
                {
                    c.Stack.Pop();
                    continue;
                }

                var cur = top.Current;
                if (cur is IEnumerator nested)
                {
                    c.Stack.Push(nested);
                    continue;
                }

                c.Waiting = cur;
                switch (cur)
                {
                    case WaitForSeconds w: c.ResumeAt = Time.time + Math.Max(0f, w.Seconds); break;
                    case WaitForSecondsRealtime r: c.ResumeAt = Time.unscaledTime + Math.Max(0f, r.Seconds); break;
                }
                return;
            }
            c.IsDone = true;
            c.Stack.Clear();
        }

        // ---- Invoke ----------------------------------------------------------------------

        internal static void AddInvoke(Behavior owner, string? name, Action? callback, float delay, float rate)
        {
            s_invokes.Add(new InvokeEntry
            {
                Owner = owner,
                Name = name,
                Callback = callback,
                NextTime = Time.time + Math.Max(0f, delay),
                Rate = rate
            });
        }

        internal static void CancelInvokes(Behavior owner, string? name)
        {
            for (int i = s_invokes.Count - 1; i >= 0; i--)
            {
                var e = s_invokes[i];
                if (!ReferenceEquals(e.Owner, owner)) continue;
                if (name != null && !string.Equals(e.Name, name, StringComparison.Ordinal)) continue;
                e.Cancelled = true;
                s_invokes.RemoveAt(i);
            }
        }

        internal static void CancelInvokes(Behavior owner, Action callback)
        {
            for (int i = s_invokes.Count - 1; i >= 0; i--)
            {
                var e = s_invokes[i];
                if (!ReferenceEquals(e.Owner, owner) || e.Callback == null || !e.Callback.Equals(callback)) continue;
                e.Cancelled = true;
                s_invokes.RemoveAt(i);
            }
        }

        internal static bool IsInvoking(Behavior owner, string? name)
        {
            foreach (var e in s_invokes)
            {
                if (!ReferenceEquals(e.Owner, owner)) continue;
                if (name == null || string.Equals(e.Name, name, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        static void TickInvokes()
        {
            if (s_invokes.Count == 0) return;
            s_invokeSnapshot.Clear();
            s_invokeSnapshot.AddRange(s_invokes);
            float now = Time.time;
            foreach (var e in s_invokeSnapshot)
            {
                if (e.Cancelled) continue;
                if (e.Owner.IsDestroyed) { s_invokes.Remove(e); continue; }
                if (now < e.NextTime) continue;

                if (e.Rate > 0f)
                    e.NextTime += e.Rate;
                else
                {
                    e.Cancelled = true;
                    s_invokes.Remove(e);
                }

                if (!e.Owner.IsActiveAndEnabled) continue;
                try
                {
                    if (e.Callback != null) e.Callback();
                    else if (e.Name != null) InvokeByName(e.Owner, e.Name);
                }
                catch (Exception ex) { Log.Error(ex, $"{e.Owner.GetType().Name}.Invoke({e.Name ?? "Action"})"); }
            }
            s_invokeSnapshot.Clear();
        }

        static readonly Dictionary<(Type, string), MethodInfo?> s_methodCache = new();

        static void InvokeByName(Behavior owner, string name)
        {
            var key = (owner.GetType(), name);
            if (!s_methodCache.TryGetValue(key, out var m))
            {
                m = owner.GetType().GetMethod(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy,
                    null, Type.EmptyTypes, null);
                s_methodCache[key] = m;
            }
            if (m == null)
            {
                Log.Warning($"[{owner.GetType().Name}] Invoke: no parameterless method named '{name}'.");
                return;
            }
            var result = m.Invoke(owner, null);
            if (result is IEnumerator routine) owner.StartCoroutine(routine);
        }
    }

    public abstract partial class Behavior
    {
        /// <summary>True after this component has been destroyed.</summary>
        public bool IsDestroyed => _destroyed;

        /// <summary>
        /// Start a coroutine. It runs immediately until its first <c>yield return</c>, then resumes from
        /// the play loop: <c>null</c> = next frame, <see cref="WaitForSeconds"/>, <see cref="WaitForSecondsRealtime"/>,
        /// <see cref="WaitForFixedUpdate"/>, <see cref="WaitForEndOfFrame"/>, <see cref="WaitUntil"/>, <see cref="WaitWhile"/>,
        /// another <see cref="Coroutine"/>, or a nested <see cref="IEnumerator"/>. Stopped when this component
        /// is disabled or destroyed, or when its GameObject becomes inactive.
        /// </summary>
        public Coroutine StartCoroutine(IEnumerator routine)
        {
            if (routine == null) throw new ArgumentNullException(nameof(routine));
            if (_destroyed)
            {
                LogWarning("StartCoroutine called on a destroyed component.");
                var dead = new Coroutine(this, routine) { IsDone = true };
                return dead;
            }
            return CoroutineScheduler.Start(this, routine);
        }

        /// <summary>Start a coroutine by method name (method must return IEnumerator and take no parameters).</summary>
        public Coroutine? StartCoroutine(string methodName)
        {
            var m = GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (m == null || !typeof(IEnumerator).IsAssignableFrom(m.ReturnType))
            {
                LogWarning($"StartCoroutine: no parameterless IEnumerator method named '{methodName}'.");
                return null;
            }
            return StartCoroutine((IEnumerator)m.Invoke(this, null)!);
        }

        public void StopCoroutine(Coroutine? coroutine) => CoroutineScheduler.Stop(coroutine);
        public void StopCoroutine(IEnumerator routine) { if (routine != null) CoroutineScheduler.StopRoutine(this, routine); }
        public void StopAllCoroutines() => CoroutineScheduler.StopAll(this);

        /// <summary>Call a parameterless method by name after <paramref name="delay"/> scaled seconds.</summary>
        public void Invoke(string methodName, float delay) => CoroutineScheduler.AddInvoke(this, methodName, null, delay, 0f);

        /// <summary>Call <paramref name="action"/> after <paramref name="delay"/> scaled seconds.</summary>
        public void Invoke(Action action, float delay) => CoroutineScheduler.AddInvoke(this, null, action, delay, 0f);

        /// <summary>Call a method by name after <paramref name="delay"/>, then every <paramref name="repeatRate"/> seconds.</summary>
        public void InvokeRepeating(string methodName, float delay, float repeatRate)
            => CoroutineScheduler.AddInvoke(this, methodName, null, delay, Math.Max(0.0001f, repeatRate));

        public void InvokeRepeating(Action action, float delay, float repeatRate)
            => CoroutineScheduler.AddInvoke(this, null, action, delay, Math.Max(0.0001f, repeatRate));

        /// <summary>Cancel every pending Invoke / InvokeRepeating on this component.</summary>
        public void CancelInvoke() => CoroutineScheduler.CancelInvokes(this, (string?)null);
        public void CancelInvoke(string methodName) => CoroutineScheduler.CancelInvokes(this, methodName);
        public void CancelInvoke(Action action) { if (action != null) CoroutineScheduler.CancelInvokes(this, action); }
        public bool IsInvoking() => CoroutineScheduler.IsInvoking(this, null);
        public bool IsInvoking(string methodName) => CoroutineScheduler.IsInvoking(this, methodName);

        void StopAllCoroutinesAndInvokes()
        {
            CoroutineScheduler.StopAll(this);
            CoroutineScheduler.CancelInvokes(this, (string?)null);
        }
    }
}

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.Events;

namespace Game_Engine.Views;

/// <summary>
/// Keeps Inspector-wired <see cref="EngineEvent"/> targets bound to live objects in the editor.
/// Listeners loaded from a scene only carry a name path; binding them right after load means a later
/// rename or reparent follows the object instead of leaving a path that no longer resolves.
/// </summary>
public static class EngineEventTargetTracker
{
    static bool s_installed;
    static bool s_queued;
    static readonly ConcurrentDictionary<Type, Func<object, EngineEvent?>[]> s_accessors = new();

    static DispatcherTimer? s_idle;

    public static void Install()
    {
        if (s_installed) return;
        s_installed = true;
        SceneService.SceneReplaced += Queue;
        UndoService.Changed += Queue;
        // Gizmo drags fire Changed every frame; wait until edits pause before walking the scene.
        s_idle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        s_idle.Tick += (_, _) => { s_idle.Stop(); Queue(); };
        SceneService.Changed += () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) { s_idle.Stop(); s_idle.Start(); }
            else Dispatcher.UIThread.Post(() => { s_idle.Stop(); s_idle.Start(); });
        };
        Queue();
    }

    static void Queue()
    {
        if (s_queued) return;
        s_queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            s_queued = false;
            if (GameView.IsAnyViewPlaying) return;
            try { BindAll(SceneService.Root); }
            catch (Exception ex) { Log.Warning($"[Events] Could not refresh event targets: {ex.Message}"); }
        }, DispatcherPriority.Background);
    }

    /// <summary>Resolve unbound listener targets and refresh the stored paths of bound ones. Returns listeners visited.</summary>
    public static int BindAll(IEnumerable<GameObject> roots)
    {
        int visited = 0;
        var stack = new Stack<GameObject>();
        foreach (var r in roots) stack.Push(r);
        while (stack.Count > 0)
        {
            var go = stack.Pop();
            foreach (var b in go.Behaviors)
            {
                if (b == null) continue;
                foreach (var get in Accessors(b.GetType()))
                {
                    EngineEvent? ev;
                    try { ev = get(b); } catch { continue; }
                    if (ev == null) continue;
                    ev.Owner ??= go;
                    foreach (var l in ev.Listeners)
                    {
                        visited++;
                        Bind(l, ev.Owner);
                    }
                }
            }
            foreach (var c in go.Children) stack.Push(c);
        }
        return visited;
    }

    static void Bind(EngineEventListener l, GameObject? owner)
    {
        var target = l.ResolveTarget(owner);
        if (target != null && GameObjectPath.IsInScene(target))
            l.TargetPath = GameObjectPath.Get(target, owner);

        if (l.ArgKind == EngineEventArgKind.Object)
        {
            var arg = l.ResolveObjectArg(owner);
            if (arg != null && GameObjectPath.IsInScene(arg))
                l.ObjectArgPath = GameObjectPath.Get(arg, owner);
        }
    }

    static Func<object, EngineEvent?>[] Accessors(Type t) => s_accessors.GetOrAdd(t, static type =>
    {
        var list = new List<Func<object, EngineEvent?>>();
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (var cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            foreach (var p in cur.GetProperties(F | BindingFlags.DeclaredOnly))
            {
                if (!typeof(EngineEvent).IsAssignableFrom(p.PropertyType) || p.GetIndexParameters().Length > 0) continue;
                var getter = p.GetGetMethod(nonPublic: true);
                if (getter == null) continue;
                list.Add(o => p.GetValue(o) as EngineEvent);
            }
            foreach (var f in cur.GetFields(F | BindingFlags.DeclaredOnly))
            {
                if (!typeof(EngineEvent).IsAssignableFrom(f.FieldType)) continue;
                // Auto-property backing fields are already covered by the property.
                if (f.Name.Contains("k__BackingField", StringComparison.Ordinal)) continue;
                list.Add(o => f.GetValue(o) as EngineEvent);
            }
        }
        return list.ToArray();
    });
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Events;

namespace Game_Engine.Views.Inspector;

/// <summary>
/// Inspector editor for <see cref="EngineEvent"/> properties: listener rows with a target object,
/// a component/method picker and an argument field. Every edit is one undo step.
/// </summary>
public static class EngineEventEditor
{
    sealed class MethodItem
    {
        public string Label { get; init; } = "";
        public EngineEventMethod? Method { get; init; }
    }

    /// <summary>Build the editor for <paramref name="prop"/> on <paramref name="target"/>.</summary>
    public static Control Build(object target, PropertyInfo prop)
    {
        var outer = new Border
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 2)
        };
        var root = new StackPanel { Spacing = 6 };
        outer.Child = root;

        void Rebuild()
        {
            root.Children.Clear();
            var ev = Current(target, prop);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            header.Children.Add(new TextBlock
            {
                Text = Nicify(prop.Name),
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (ev.DynamicType != null)
            {
                header.Children.Add(new TextBlock
                {
                    Text = $"(value: {FriendlyType(ev.DynamicType)})",
                    Opacity = 0.6,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            root.Children.Add(header);

            if (ev.Listeners.Count == 0)
                root.Children.Add(new TextBlock { Text = "List is empty", Opacity = 0.5, FontSize = 11 });

            for (int i = 0; i < ev.Listeners.Count; i++)
                root.Children.Add(BuildRow(target, prop, ev, i, Rebuild));

            var add = new Button { Content = "+ Add listener", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 2) };
            add.Click += (_, __) => Mutate(target, prop, "Add Event Listener",
                e => e.Listeners.Add(new EngineEventListener()), Rebuild);
            root.Children.Add(add);
        }

        Rebuild();
        return outer;
    }

    static Control BuildRow(object target, PropertyInfo prop, EngineEvent ev, int index, Action rebuild)
    {
        var listener = ev.Listeners[index];
        var owner = OwnerOf(target) ?? ev.Owner;

        var box = new Border
        {
            BorderBrush = Brushes.DimGray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 4)
        };
        var col = new StackPanel { Spacing = 4 };
        box.Child = col;

        // Target object
        var targetRow = new DockPanel();
        var remove = new Button { Content = "×", Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Top };
        ToolTip.SetTip(remove, "Remove listener");
        remove.Click += (_, __) => Mutate(target, prop, "Remove Event Listener", e =>
        {
            if (index < e.Listeners.Count) e.Listeners.RemoveAt(index);
        }, rebuild);
        DockPanel.SetDock(remove, Dock.Right);
        targetRow.Children.Add(remove);

        var goField = ObjectReferenceEditor.CreateGameObjectField(
            () => listener.ResolveTarget(owner),
            go =>
            {
                if (ReferenceEquals(go, listener.ResolveTarget(owner))) return;
                Mutate(target, prop, "Set Event Target", e =>
                {
                    var l = e.Listeners[index];
                    l.Target = go;
                    l.TargetPath = go != null ? GameObjectPath.Get(go, owner) : "";
                    // Keep the method only if the new target still has that component.
                    if (go == null || (l.ComponentType != EngineEvent.GameObjectComponent
                                       && FindComponent(go, l.ComponentType) == null))
                    {
                        l.ComponentType = "";
                        l.MethodName = "";
                        l.ArgKind = EngineEventArgKind.None;
                    }
                }, rebuild);
            },
            acceptPrefabInstantiate: false);
        targetRow.Children.Add(goField);
        col.Children.Add(targetRow);

        // Method picker
        var targetGo = listener.ResolveTarget(owner);
        var items = new List<MethodItem> { new() { Label = "(No function)" } };
        int selected = 0;
        if (targetGo != null)
        {
            foreach (var m in EngineEvent.GetCandidateMethods(targetGo, ev.DynamicType))
            {
                if (m.ComponentType == listener.ComponentType && m.MethodName == listener.MethodName && m.ArgKind == listener.ArgKind)
                    selected = items.Count;
                items.Add(new MethodItem { Label = m.DisplayName, Method = m });
            }
        }
        if (selected == 0 && listener.HasMethod)
        {
            // Keep showing a method the target no longer offers (missing component / renamed script).
            selected = items.Count;
            items.Add(new MethodItem { Label = $"<Missing> {listener.Describe()}" });
        }

        var combo = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberBinding = new Binding(nameof(MethodItem.Label)),
            SelectedIndex = selected,
            MinWidth = 220,
            MaxWidth = 320,
            IsEnabled = targetGo != null,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        combo.SelectionChanged += (_, __) =>
        {
            if (combo.SelectedIndex == selected) return;
            if (combo.SelectedItem is not MethodItem sel) return;
            if (sel.Method == null && sel.Label.StartsWith("<Missing>", StringComparison.Ordinal)) return;
            Mutate(target, prop, "Set Event Function", e =>
            {
                var l = e.Listeners[index];
                if (sel.Method == null)
                {
                    l.ComponentType = "";
                    l.MethodName = "";
                    l.ArgKind = EngineEventArgKind.None;
                }
                else
                {
                    l.ComponentType = sel.Method.ComponentType;
                    l.MethodName = sel.Method.MethodName;
                    l.ArgKind = sel.Method.ArgKind;
                }
            }, rebuild);
        };
        col.Children.Add(combo);

        var arg = BuildArgEditor(target, prop, listener, index, owner, rebuild);
        if (arg != null) col.Children.Add(arg);

        return box;
    }

    static Control? BuildArgEditor(object target, PropertyInfo prop, EngineEventListener listener, int index,
        GameObject? owner, Action rebuild)
    {
        switch (listener.ArgKind)
        {
            case EngineEventArgKind.Bool:
            {
                var cb = new CheckBox { Content = "Value", IsChecked = listener.BoolArg };
                cb.IsCheckedChanged += (_, __) =>
                {
                    bool v = cb.IsChecked == true;
                    if (v == listener.BoolArg) return;
                    Mutate(target, prop, "Set Event Argument", e => e.Listeners[index].BoolArg = v, rebuild);
                };
                return cb;
            }
            case EngineEventArgKind.Int:
                return CommitTextBox(listener.IntArg.ToString(CultureInfo.InvariantCulture), "0", text =>
                {
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v == listener.IntArg) return;
                    Mutate(target, prop, "Set Event Argument", e => e.Listeners[index].IntArg = v, rebuild);
                });
            case EngineEventArgKind.Float:
                return CommitTextBox(listener.FloatArg.ToString("R", CultureInfo.InvariantCulture), "0", text =>
                {
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v.Equals(listener.FloatArg)) return;
                    Mutate(target, prop, "Set Event Argument", e => e.Listeners[index].FloatArg = v, rebuild);
                });
            case EngineEventArgKind.String:
                return CommitTextBox(listener.StringArg ?? "", "text", text =>
                {
                    if (string.Equals(text, listener.StringArg, StringComparison.Ordinal)) return;
                    Mutate(target, prop, "Set Event Argument", e => e.Listeners[index].StringArg = text, rebuild);
                });
            case EngineEventArgKind.Object:
                return ObjectReferenceEditor.CreateGameObjectField(
                    () => listener.ResolveObjectArg(owner),
                    go =>
                    {
                        if (ReferenceEquals(go, listener.ResolveObjectArg(owner))) return;
                        Mutate(target, prop, "Set Event Argument", e =>
                        {
                            var l = e.Listeners[index];
                            l.ObjectArg = go;
                            l.ObjectArgPath = go != null ? GameObjectPath.Get(go, owner) : "";
                        }, rebuild);
                    },
                    acceptPrefabInstantiate: false);
            case EngineEventArgKind.Dynamic:
                return new TextBlock { Text = "Receives the event value", Opacity = 0.6, FontSize = 11 };
            default:
                return null;
        }
    }

    static TextBox CommitTextBox(string text, string watermark, Action<string> commit)
    {
        var tb = new TextBox { Text = text, Width = 200, PlaceholderText = watermark, HorizontalAlignment = HorizontalAlignment.Left };
        tb.LostFocus += (_, __) => commit(tb.Text ?? "");
        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { commit(tb.Text ?? ""); e.Handled = true; }
        };
        return tb;
    }

    static EngineEvent Current(object target, PropertyInfo prop)
    {
        if (prop.GetValue(target) is EngineEvent ev)
        {
            ev.Owner ??= OwnerOf(target);
            return ev;
        }
        var created = Create(prop.PropertyType);
        created.Owner = OwnerOf(target);
        try { prop.SetValue(target, created); } catch { }
        return created;
    }

    static EngineEvent Create(Type t)
        => !t.IsAbstract && typeof(EngineEvent).IsAssignableFrom(t)
            ? (EngineEvent)Activator.CreateInstance(t)!
            : new EngineEvent();

    static GameObject? OwnerOf(object target) => (target as Behavior)?.gameObject;

    /// <summary>
    /// Apply <paramref name="change"/> to a copy and swap it in. The previous instance is never edited
    /// again, so the undo stack can hold it as the "before" value.
    /// </summary>
    static void Mutate(object target, PropertyInfo prop, string label, Action<EngineEvent> change, Action rebuild)
    {
        var old = Current(target, prop);
        var next = old.Clone();
        next.Owner = OwnerOf(target) ?? old.Owner;
        change(next);
        if (UndoService.IsExecuting)
            prop.SetValue(target, next);
        else
            UndoService.RecordPropertyChange(target, prop, old, next, label);
        SceneService.NotifyChanged();
        rebuild();
    }

    static Behavior? FindComponent(GameObject go, string typeName)
    {
        foreach (var b in go.Behaviors)
        {
            if (b == null) continue;
            var t = b.GetType();
            if (t.FullName == typeName || t.Name == typeName) return b;
        }
        return null;
    }

    static string FriendlyType(Type t)
    {
        if (t == typeof(bool)) return "bool";
        if (t == typeof(int)) return "int";
        if (t == typeof(float)) return "float";
        if (t == typeof(string)) return "string";
        return t.Name;
    }

    static string Nicify(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1])) sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }
}

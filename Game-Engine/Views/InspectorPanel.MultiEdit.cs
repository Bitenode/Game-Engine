using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Views.Inspector;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CoreTransform = Game_Engine.Core.Component.Transform;

namespace Game_Engine.Views;

/// <summary>
/// Multi-object Inspector: one editor per shared value. An edit applies to every selected object as a single
/// undo step; values that differ show <see cref="MultiObjectEdit.MixedPlaceholder"/>.
/// </summary>
public partial class InspectorPanel
{
    /// <summary>One edited value: reads every target's value and applies a per-target transform.</summary>
    sealed class SharedEdit
    {
        public required string Label { get; init; }
        public required Type Type { get; init; }
        public required Func<IReadOnlyList<object?>> Read { get; init; }
        /// <summary>Apply <c>old → new</c> to every target; the string is the undo label.</summary>
        public required Action<Func<object?, object?>, string> Apply { get; init; }
    }

    static bool s_multiShowStacked;
    static bool s_multiFoldObject = true, s_multiFoldTransform = true;
    static readonly Dictionary<Type, bool> s_multiFoldComponents = new();

    /// <summary>Root of the current shared-value view (multi-edit or data asset); null when another view is shown.</summary>
    Control? _sharedEditRoot;
    readonly List<Action<bool>> _sharedEditRefreshers = new();
    bool _sharedEditHooked;

    /// <summary>Build the inspector for several selected GameObjects.</summary>
    void BuildMultiUI(List<GameObject> objects)
    {
        if (s_multiShowStacked && objects.Count > 1)
        {
            BuildMultiUIStacked(objects);
            var back = new Button { Content = "Edit shared values", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 3) };
            back.Classes.Add("insp-secondary-btn");
            back.Click += (_, __) =>
            {
                s_multiShowStacked = false;
                BuildMultiUI(new List<GameObject>(SelectionService.Selected));
            };
            Host.Children.Insert(0, back);
            return;
        }
        BuildSharedMultiUI(objects);
    }

    void BeginSharedEditView(Control root)
    {
        _sharedEditRefreshers.Clear();
        _sharedEditRoot = root;
        if (_sharedEditHooked) return;
        _sharedEditHooked = true;

        Action onTouch = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshSharedEditors(force: false));
        SelectionService.Changed += onTouch;
        this.Unloaded += (_, __) =>
        {
            SelectionService.Changed -= onTouch;
            _sharedEditHooked = false;
        };
    }

    void RefreshSharedEditors(bool force)
    {
        if (_sharedEditRoot == null || !Host.Children.Contains(_sharedEditRoot)) return;
        foreach (var r in _sharedEditRefreshers.ToList())
        {
            try { r(force); } catch { }
        }
    }

    void BuildSharedMultiUI(List<GameObject> objects)
    {
        Host.Children.Clear();
        RememberBuiltSelection();

        if (objects.Count == 0)
        {
            _sharedEditRoot = null;
            SetSelectionSummary("No selection");
            Host.Children.Add(BuildEmptyState());
            return;
        }

        SetSelectionSummary($"{objects.Count} objects selected");
        var root = new StackPanel { Spacing = 6 };
        BeginSharedEditView(root);
        Host.Children.Add(root);

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 4) };
        var stackBtn = new Button { Content = "Show each separately", Padding = new Thickness(8, 2), FontSize = 11 };
        stackBtn.Classes.Add("insp-secondary-btn");
        stackBtn.Click += (_, __) =>
        {
            s_multiShowStacked = true;
            BuildMultiUI(new List<GameObject>(SelectionService.Selected));
        };
        DockPanel.SetDock(stackBtn, Dock.Right);
        header.Children.Add(stackBtn);
        header.Children.Add(new TextBlock
        {
            Text = $"{objects.Count} objects selected",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(header);
        root.Children.Add(new TextBlock
        {
            Text = $"Edits apply to all {objects.Count} objects. {MultiObjectEdit.MixedPlaceholder} marks values that differ.",
            FontSize = 11,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 2, 4)
        });

        // ---- Object ----
        var gos = objects.Cast<object>().ToList();
        var goType = typeof(GameObject);
        var objPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 6) };
        objPanel.Children.Add(InspectorLabeledRow("Enabled", SharedEditor(PropertyEdit(gos, goType.GetProperty(nameof(GameObject.Enabled))!))));
        objPanel.Children.Add(InspectorLabeledRow("Name", SharedEditor(PropertyEdit(gos, goType.GetProperty(nameof(GameObject.Name))!))));
        objPanel.Children.Add(InspectorLabeledRow("Tag", SharedEditor(PropertyEdit(gos, goType.GetProperty(nameof(GameObject.Tag))!))));
        objPanel.Children.Add(InspectorLabeledRow("Layer", SharedLayerEditor(PropertyEdit(gos, goType.GetProperty(nameof(GameObject.Layer))!))));
        root.Children.Add(InspectorFold.Section("Object", objPanel, s_multiFoldObject, v => s_multiFoldObject = v));

        // ---- Transform ----
        var transforms = objects.Select(o => (object)o.Transform).ToList();
        var trPanel = new StackPanel { Spacing = 2 };
        foreach (var name in new[] { nameof(CoreTransform.Position), nameof(CoreTransform.Rotation), nameof(CoreTransform.Scale) })
        {
            var p = typeof(CoreTransform).GetProperty(name)!;
            trPanel.Children.Add(InspectorLabeledRow(name, SharedEditor(PropertyEdit(transforms, p))));
        }
        root.Children.Add(InspectorFold.Section("Transform", trPanel, s_multiFoldTransform, v => s_multiFoldTransform = v));

        // ---- Shared components ----
        foreach (var type in MultiObjectEdit.CommonComponentTypes(objects))
        {
            var comps = MultiObjectEdit.ComponentsOfType(objects, type).Cast<object>().ToList();
            var body = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 6) };

            var pEnabled = typeof(Behavior).GetProperty(nameof(Behavior.Enabled))!;
            body.Children.Add(InspectorLabeledRow("Enabled", SharedEditor(PropertyEdit(comps, pEnabled))));

            foreach (var p in MultiObjectEdit.EditableProperties(type))
            {
                if (p.Name == nameof(Behavior.Enabled)) continue;
                body.Children.Add(InspectorLabeledRow(p.Name, SharedEditor(PropertyEdit(comps, p))));
            }

            var unsupported = MultiObjectEdit.UnsupportedProperties(type);
            if (unsupported.Count > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = "Multi-edit not supported: " + string.Join(", ", unsupported.Select(u => u.Name))
                           + ". Select a single object to edit these.",
                    FontSize = 11,
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            bool open = !s_multiFoldComponents.TryGetValue(type, out var o) || o;
            var t = type;
            root.Children.Add(InspectorFold.Section(type.Name, body, open, v => s_multiFoldComponents[t] = v));
        }

        int hidden = MultiObjectEdit.UncommonComponentTypeCount(objects);
        if (hidden > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = $"{hidden} component type(s) are not on every selected object and are hidden. Use \"Show each separately\" to edit them.",
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 6, 2, 0)
            });
        }
    }

    static SharedEdit PropertyEdit(IReadOnlyList<object> targets, PropertyInfo p) => new()
    {
        Label = p.Name,
        Type = p.PropertyType,
        Read = () => MultiObjectEdit.ReadValues(targets, p),
        Apply = (f, label) => MultiObjectEdit.ApplyToAll(targets, p, f, label)
    };

    // ------------------------------------------------------------------ editors

    /// <summary>Editor for a shared value, chosen by type. Unsupported types show a note.</summary>
    Control SharedEditor(SharedEdit e)
    {
        var t = e.Type;
        if (t == typeof(bool)) return SharedBoolEditor(e);
        if (t.IsEnum) return SharedEnumEditor(e);
        if (t == typeof(Color)) return SharedColorEditor(e);
        int axes = MultiObjectEdit.AxisCount(t);
        if (axes > 0) return SharedVectorEditor(e, axes);
        if (t == typeof(string) || MultiObjectEdit.IsNumeric(t)) return SharedTextEditor(e, null);
        return new TextBlock { Text = "Multi-edit not supported", Opacity = 0.6, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    }

    Control SharedTextEditor(SharedEdit e, Action<object?>? onShown)
    {
        var tb = new TextBox { MinWidth = 168, MaxWidth = 260 };
        string shown = "";
        bool mixed = false;

        void Refresh(bool force)
        {
            if (!force && tb.IsFocused) return;
            mixed = !MultiObjectEdit.TryGetCommon(e.Read(), out var common);
            tb.Text = mixed ? "" : MultiObjectEdit.Format(common);
            tb.PlaceholderText = mixed ? MultiObjectEdit.MixedPlaceholder : null;
            ToolTip.SetTip(tb, mixed ? "Values differ between the selected objects" : null);
            shown = tb.Text ?? "";
            onShown?.Invoke(mixed ? null : common);
        }

        void Commit()
        {
            var text = tb.Text ?? "";
            if (text == shown) return;
            if (mixed && text.Length == 0 && e.Type != typeof(string)) { Refresh(true); return; }
            if (!MultiObjectEdit.TryParse(e.Type, text, out var value)) { Refresh(true); return; }
            e.Apply(_ => value, $"Edit {e.Label}");
            Refresh(true);
        }

        tb.LostFocus += (_, __) => Commit();
        tb.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter) { Commit(); ke.Handled = true; }
            else if (ke.Key == Key.Escape) { Refresh(true); ke.Handled = true; }
        };

        Refresh(true);
        _sharedEditRefreshers.Add(Refresh);
        return tb;
    }

    Control SharedBoolEditor(SharedEdit e)
    {
        var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        bool suppress = false;

        void Refresh(bool _)
        {
            suppress = true;
            bool mixed = !MultiObjectEdit.TryGetCommon(e.Read(), out var common);
            cb.IsChecked = mixed ? null : common is true;
            ToolTip.SetTip(cb, mixed ? "Mixed — click to set all" : null);
            suppress = false;
        }

        cb.IsCheckedChanged += (_, __) =>
        {
            if (suppress || UndoService.IsExecuting) return;
            bool value = cb.IsChecked == true;
            e.Apply(_ => value, $"Edit {e.Label}");
            Refresh(true);
        };

        Refresh(true);
        _sharedEditRefreshers.Add(Refresh);
        return cb;
    }

    Control SharedEnumEditor(SharedEdit e)
    {
        var names = Enum.GetNames(e.Type);
        var cb = new ComboBox { MinWidth = 168, ItemsSource = names, PlaceholderText = MultiObjectEdit.MixedPlaceholder };
        bool suppress = false;

        void Refresh(bool _)
        {
            suppress = true;
            bool mixed = !MultiObjectEdit.TryGetCommon(e.Read(), out var common);
            cb.SelectedIndex = mixed || common == null ? -1 : Array.IndexOf(names, Enum.GetName(e.Type, common));
            suppress = false;
        }

        cb.SelectionChanged += (_, __) =>
        {
            if (suppress || cb.SelectedItem is not string name) return;
            var value = Enum.Parse(e.Type, name);
            e.Apply(_ => value, $"Edit {e.Label}");
            Refresh(true);
        };

        Refresh(true);
        _sharedEditRefreshers.Add(Refresh);
        return cb;
    }

    Control SharedLayerEditor(SharedEdit e)
    {
        Game_Engine.Core.Physics.PhysicsLayers.EnsureProjectHooks();
        Game_Engine.Core.Physics.PhysicsLayers.TryLoadFromProject();
        var items = new string[Game_Engine.Core.Physics.PhysicsLayers.LayerCount];
        for (int i = 0; i < items.Length; i++)
            items[i] = i + "  " + Game_Engine.Core.Physics.PhysicsLayers.GetName(i);
        var cb = new ComboBox { MinWidth = 200, ItemsSource = items, PlaceholderText = MultiObjectEdit.MixedPlaceholder };
        bool suppress = false;

        void Refresh(bool _)
        {
            suppress = true;
            bool mixed = !MultiObjectEdit.TryGetCommon(e.Read(), out var common);
            cb.SelectedIndex = mixed || common is not int layer ? -1 : Math.Clamp(layer, 0, items.Length - 1);
            suppress = false;
        }

        cb.SelectionChanged += (_, __) =>
        {
            if (suppress || cb.SelectedIndex < 0) return;
            int value = cb.SelectedIndex;
            e.Apply(_ => value, $"Edit {e.Label}");
            Refresh(true);
        };

        Refresh(true);
        _sharedEditRefreshers.Add(Refresh);
        return cb;
    }

    Control SharedColorEditor(SharedEdit e)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var swatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(3),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(swatch);
        row.Children.Add(SharedTextEditor(e, v =>
        {
            swatch.Background = v is Color c
                ? new SolidColorBrush(c)
                : new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Colors.Black, 0.5), new GradientStop(Colors.White, 0.5) }
                };
        }));
        return row;
    }

    Control SharedVectorEditor(SharedEdit e, int axes)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 4) };
        string[] labels = { "X", "Y", "Z", "W" };
        string[] colors = { "#D94A4A", "#3DA35D", "#3B82F6", "#9A6AD0" };

        for (int a = 0; a < axes; a++)
        {
            int axis = a;
            var tb = new TextBox { Width = 64 };
            string shown = "";
            bool mixed = false;

            void Refresh(bool force)
            {
                if (!force && tb.IsFocused) return;
                mixed = MultiObjectEdit.IsAxisMixed(e.Read(), axis, out var common);
                tb.Text = mixed ? "" : MultiObjectEdit.Format(common);
                tb.PlaceholderText = mixed ? MultiObjectEdit.MixedPlaceholder : null;
                ToolTip.SetTip(tb, mixed ? "Values differ between the selected objects" : null);
                shown = tb.Text ?? "";
            }

            void Commit()
            {
                var text = tb.Text ?? "";
                if (text == shown) return;
                if (text.Trim().Length == 0 || !MultiObjectEdit.TryParse(typeof(double), text, out var v)) { Refresh(true); return; }
                double value = (double)v!;
                e.Apply(old => MultiObjectEdit.WithAxis(e.Type, old, axis, value), $"Edit {e.Label}.{labels[axis]}");
                Refresh(true);
            }

            tb.LostFocus += (_, __) => Commit();
            tb.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter) { Commit(); ke.Handled = true; }
                else if (ke.Key == Key.Escape) { Refresh(true); ke.Handled = true; }
            };
            Refresh(true);
            _sharedEditRefreshers.Add(Refresh);

            var badge = new Border
            {
                Width = 18,
                Height = 22,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.Parse(colors[axis])),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = labels[axis],
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            group.Children.Add(badge);
            group.Children.Add(tb);
            row.Children.Add(group);
        }
        return row;
    }
}

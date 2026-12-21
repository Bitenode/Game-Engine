#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using Game_Engine.Core;
using Game_Engine.Core.Component;

namespace Game_Engine.Views.Inspector;

sealed class SpriteRendererInspector : ComponentInspector<SpriteRenderer>
{
    protected override IEnumerable<Control> BuildChrome(IInspectorHost host, GameObject owner, SpriteRenderer target)
    {
        var cols = new NumericUpDown { Minimum = 1, Maximum = 64, Value = 1, Width = 70 };
        var rows = new NumericUpDown { Minimum = 1, Maximum = 64, Value = 1, Width = 70 };
        var col = new NumericUpDown { Minimum = 0, Maximum = 63, Value = 0, Width = 70 };
        var row = new NumericUpDown { Minimum = 0, Maximum = 63, Value = 0, Width = 70 };
        var apply = new Button { Content = "Apply atlas slice", Padding = new Avalonia.Thickness(8, 2) };
        apply.Click += (_, _) =>
        {
            int c = Math.Max(1, (int)(cols.Value ?? 1));
            int r = Math.Max(1, (int)(rows.Value ?? 1));
            int cx = Math.Clamp((int)(col.Value ?? 0), 0, c - 1);
            int ry = Math.Clamp((int)(row.Value ?? 0), 0, r - 1);
            Sprite2DEditOps.ApplyAtlasSlice(target, cx, ry, c, r);
        };
        yield return new TextBlock { Text = "Atlas slice (columns × rows → UV rect)", FontSize = 11, Opacity = 0.8 };
        yield return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Cols", VerticalAlignment = VerticalAlignment.Center }, cols,
                new TextBlock { Text = "Rows", VerticalAlignment = VerticalAlignment.Center }, rows,
                new TextBlock { Text = "Col", VerticalAlignment = VerticalAlignment.Center }, col,
                new TextBlock { Text = "Row", VerticalAlignment = VerticalAlignment.Center }, row,
                apply
            }
        };
    }
}

sealed class SpriteAnimatorInspector : ComponentInspector<SpriteAnimator>
{
    protected override IReadOnlyCollection<string> HiddenProperties =>
        new HashSet<string>(StringComparer.Ordinal) { "ClipsJson" };

    protected override IEnumerable<Control> BuildBodySuffix(IInspectorHost host, SpriteAnimator target)
    {
        var nameBox = new TextBox { PlaceholderText = "clip name", Width = 90 };
        var start = new NumericUpDown { Minimum = 0, Maximum = 512, Value = 0, Width = 64 };
        var count = new NumericUpDown { Minimum = 1, Maximum = 512, Value = 1, Width = 64 };
        var fps = new NumericUpDown { Minimum = 1, Maximum = 60, Value = 12, Width = 64 };
        var list = new TextBlock
        {
            Text = FormatClips(target),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.85
        };
        var pick = new ComboBox { Width = 140, PlaceholderText = "clip to remove" };
        void Refresh()
        {
            list.Text = FormatClips(target);
            var names = target.GetClips().Select(c => c.Name).ToList();
            var keep = pick.SelectedItem as string;
            pick.ItemsSource = names;
            pick.SelectedItem = keep != null && names.Contains(keep) ? keep : null;
        }
        Refresh();

        var add = new Button { Content = "Add / update clip", Padding = new Avalonia.Thickness(8, 2) };
        add.Click += (_, _) =>
        {
            string name = string.IsNullOrWhiteSpace(nameBox.Text) ? "clip" : nameBox.Text!.Trim();
            Sprite2DEditOps.AddOrUpdateClip(target, name, (int)(start.Value ?? 0), Math.Max(1, (int)(count.Value ?? 1)),
                (float)(fps.Value ?? 12), loop: true, Refresh);
        };
        var remove = new Button { Content = "Remove clip", Padding = new Avalonia.Thickness(8, 2) };
        remove.Click += (_, _) =>
        {
            if (pick.SelectedItem is string name)
                Sprite2DEditOps.RemoveClip(target, name, Refresh);
        };
        yield return new TextBlock { Text = "Named clips (persisted)", FontSize = 11, Opacity = 0.8 };
        yield return list;
        yield return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { pick, remove }
        };
        yield return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                nameBox,
                new TextBlock { Text = "Start", VerticalAlignment = VerticalAlignment.Center }, start,
                new TextBlock { Text = "Frames", VerticalAlignment = VerticalAlignment.Center }, count,
                new TextBlock { Text = "FPS", VerticalAlignment = VerticalAlignment.Center }, fps,
                add
            }
        };
    }

    static string FormatClips(SpriteAnimator target)
    {
        var clips = target.GetClips();
        if (clips.Count == 0) return "(no named clips — Play uses the whole sheet)";
        return string.Join("\n", clips.Select(c =>
            $"{c.Name}: frames {c.StartFrame}..{c.StartFrame + c.FrameCount - 1} @ {c.FrameRate.ToString(CultureInfo.InvariantCulture)} fps"));
    }
}

sealed class NavMeshAgentInspector : ComponentInspector<NavMeshAgent>
{
    protected override IEnumerable<Control> BuildChrome(IInspectorHost host, GameObject owner, NavMeshAgent target)
    {
        var bake = new Button { Content = "Bake NavMesh", Padding = new Avalonia.Thickness(8, 2) };
        bake.Click += (_, _) =>
        {
            NavMesh.Bake(target.Height, target.Radius);
            SceneService.RequestFrame();
        };
        var clear = new Button { Content = "Clear", Padding = new Avalonia.Thickness(8, 2) };
        clear.Click += (_, _) =>
        {
            NavMesh.Clear();
            SceneService.RequestFrame();
        };
        yield return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { bake, clear, new TextBlock
            {
                Text = NavMesh.IsBaked ? "NavMesh baked" : "NavMesh not baked",
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.8
            }}
        };
    }
}

/// <summary>Undoable edits behind the SpriteRenderer / SpriteAnimator inspector buttons.</summary>
public static class Sprite2DEditOps
{
    static void Run(string label, Action undo, Action redo)
    {
        if (UndoService.IsExecuting)
        {
            redo();
            SceneService.NotifyChanged();
            return;
        }
        UndoService.RecordAction(label, undo, redo, executeNow: true);
    }

    public static void ApplyAtlasSlice(SpriteRenderer sr, int col, int row, int cols, int rows)
    {
        var (ux, uy, uw, uh) = (sr.UVX, sr.UVY, sr.UVWidth, sr.UVHeight);
        Run("Apply Atlas Slice",
            () =>
            {
                sr.UVX = ux; sr.UVY = uy; sr.UVWidth = uw; sr.UVHeight = uh;
                sr.RebuildVisual();
            },
            () => sr.SetSpriteFromGrid(col, row, cols, rows));
    }

    public static void AddOrUpdateClip(SpriteAnimator anim, string name, int startFrame, int frameCount,
        float fps, bool loop, Action? refresh = null)
    {
        string before = anim.ClipsJson ?? "[]";
        Run("Add Sprite Clip",
            () => SetClipsJson(anim, before, refresh),
            () =>
            {
                anim.AddClip(name, startFrame, frameCount, fps, loop);
                refresh?.Invoke();
            });
    }

    public static bool RemoveClip(SpriteAnimator anim, string name, Action? refresh = null)
    {
        if (!anim.GetClips().Any(c => c.Name == name)) return false;
        string before = anim.ClipsJson ?? "[]";
        var remaining = anim.GetClips().Where(c => c.Name != name).ToList();
        string after = System.Text.Json.JsonSerializer.Serialize(remaining);
        Run("Remove Sprite Clip",
            () => SetClipsJson(anim, before, refresh),
            () => SetClipsJson(anim, after, refresh));
        return true;
    }

    static void SetClipsJson(SpriteAnimator anim, string json, Action? refresh)
    {
        anim.ClipsJson = json;
        anim.PostDeserialize();
        refresh?.Invoke();
    }
}

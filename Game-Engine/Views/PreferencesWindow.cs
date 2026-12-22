#nullable enable
using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Grid = Avalonia.Controls.Grid;
using Game_Engine.Core.Editor;

namespace Game_Engine.Views;

/// <summary>Edit → Preferences: editor-wide settings stored in <see cref="EditorSettings"/>.</summary>
public sealed class PreferencesWindow : Window
{
    /// <summary>Raised after the user presses Save.</summary>
    public static event Action? Applied;

    public static Task ShowAsync(Window owner) => new PreferencesWindow().ShowDialog(owner);

    PreferencesWindow()
    {
        Title = "Preferences";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var welcome = Check("Show project hub on startup", EditorSettings.ShowWelcomeDialogOnStartup);
        var standardAssets = Check("Include standard assets in new projects", EditorSettings.IncludeStandardAssetsWhenCreatingProject);
        var clearOnPlay = Check("Clear Console on Play", EditorSettings.ClearConsoleOnPlay);
        var errorPause = Check("Error Pause (pause Play on the first error)", EditorSettings.ConsoleErrorPause);
        var collapse = Check("Collapse identical Console messages", EditorSettings.ConsoleCollapse);
        var lineNumbers = Check("Script editor: line numbers", EditorSettings.ScriptEditorShowLineNumbers);
        var wordWrap = Check("Script editor: word wrap", EditorSettings.ScriptEditorWordWrap);
        var minimap = Check("Script editor: minimap", EditorSettings.ScriptEditorShowMinimap);
        var autoRefresh = Check("Auto-refresh the Project panel when Assets change on disk", EditorSettings.AutoRefreshAssets);

        var snapMove = Number(EditorSettings.SceneSnapMoveStep, 0.001m, 1000m, 0.1m);
        var snapAngle = Number(EditorSettings.SceneSnapAngleDegrees, 0.1m, 180m, 1m);
        var snapScale = Number(EditorSettings.SceneSnapScaleIncrement, 0.001m, 100m, 0.05m);
        var undoLimit = Number(EditorSettings.UndoHistoryLimit, 10m, 10000m, 16m);
        undoLimit.FormatString = "0";

        var save = new Button { Content = "Save", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        cancel.Click += (_, _) => Close();
        save.Click += (_, _) =>
        {
            EditorSettings.ShowWelcomeDialogOnStartup = welcome.IsChecked == true;
            EditorSettings.IncludeStandardAssetsWhenCreatingProject = standardAssets.IsChecked == true;
            EditorSettings.ClearConsoleOnPlay = clearOnPlay.IsChecked == true;
            EditorSettings.ConsoleErrorPause = errorPause.IsChecked == true;
            EditorSettings.ConsoleCollapse = collapse.IsChecked == true;
            EditorSettings.ScriptEditorShowLineNumbers = lineNumbers.IsChecked == true;
            EditorSettings.ScriptEditorWordWrap = wordWrap.IsChecked == true;
            EditorSettings.ScriptEditorShowMinimap = minimap.IsChecked == true;
            EditorSettings.AutoRefreshAssets = autoRefresh.IsChecked == true;
            EditorSettings.SceneSnapMoveStep = (float)(snapMove.Value ?? (decimal)EditorSettings.DefaultSceneSnapMoveStep);
            EditorSettings.SceneSnapAngleDegrees = (float)(snapAngle.Value ?? (decimal)EditorSettings.DefaultSceneSnapAngleDegrees);
            EditorSettings.SceneSnapScaleIncrement = (float)(snapScale.Value ?? (decimal)EditorSettings.DefaultSceneSnapScaleIncrement);
            EditorSettings.UndoHistoryLimit = (int)(undoLimit.Value ?? 128m);
            UndoService.MaxHistory = EditorSettings.UndoHistoryLimit;
            try { EditorSettings.Save(); }
            catch (Exception ex) { Log.Warning($"[Editor] Could not save preferences: {ex.Message}"); }
            Applied?.Invoke();
            Close();
        };

        var body = new StackPanel { Spacing = 6, Margin = new Thickness(16) };
        body.Children.Add(Header("General"));
        body.Children.Add(welcome);
        body.Children.Add(standardAssets);
        body.Children.Add(Row("Undo history (steps)", undoLimit));
        body.Children.Add(Header("Console"));
        body.Children.Add(clearOnPlay);
        body.Children.Add(errorPause);
        body.Children.Add(collapse);
        body.Children.Add(Header("Scene View snapping"));
        body.Children.Add(Row("Move step (units)", snapMove));
        body.Children.Add(Row("Rotate step (degrees)", snapAngle));
        body.Children.Add(Row("Scale step", snapScale));
        body.Children.Add(Header("Script editor"));
        body.Children.Add(lineNumbers);
        body.Children.Add(wordWrap);
        body.Children.Add(minimap);
        body.Children.Add(Header("Assets"));
        body.Children.Add(autoRefresh);
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { cancel, save }
        });
        Content = new ScrollViewer { Content = body, MaxHeight = 720 };
    }

    static CheckBox Check(string text, bool value) => new() { Content = text, IsChecked = value };

    static NumericUpDown Number(double value, decimal min, decimal max, decimal step) => new()
    {
        Minimum = min,
        Maximum = max,
        Increment = step,
        Value = Math.Clamp((decimal)value, min, max),
        Width = 140,
        FormatString = "0.###",
    };

    static TextBlock Header(string text) => new()
    {
        Text = text,
        FontWeight = FontWeight.Bold,
        Margin = new Thickness(0, 10, 0, 2),
    };

    static Grid Row(string label, Control editor)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(editor, 1);
        g.Children.Add(t);
        g.Children.Add(editor);
        return g;
    }
}

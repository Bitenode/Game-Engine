#nullable enable
using System;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Physics;

namespace Game_Engine.Views;

public partial class PhysicsLayersWindow : Window
{
    readonly TextBox[] _nameBoxes = new TextBox[PhysicsLayers.LayerCount];
    readonly CheckBox[,] _cells = new CheckBox[PhysicsLayers.LayerCount, PhysicsLayers.LayerCount];
    bool _syncingMatrix;

    public PhysicsLayersWindow()
    {
        InitializeComponent();
        PhysicsLayers.EnsureProjectHooks();
        PhysicsLayers.TryLoadFromProject();

        for (int i = 0; i < PhysicsLayers.LayerCount; i++)
        {
            var row = new Avalonia.Controls.Grid
            {
                ColumnDefinitions = new ColumnDefinitions("36,*"),
                Margin = new Avalonia.Thickness(0, 0, 0, 2)
            };
            row.Children.Add(new TextBlock
            {
                Text = i.ToString(),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65
            });
            var box = new TextBox { Text = PhysicsLayers.GetName(i) };
            int captured = i;
            box.LostFocus += (_, _) =>
            {
                PhysicsLayers.SetName(captured, box.Text);
                box.Text = PhysicsLayers.GetName(captured);
            };
            _nameBoxes[i] = box;
            Avalonia.Controls.Grid.SetColumn(box, 1);
            row.Children.Add(box);
            LayerRows.Children.Add(row);
        }

        BuildMatrix();

        BtnReset.Click += (_, _) =>
        {
            PhysicsLayers.ResetToDefaults();
            for (int i = 0; i < _nameBoxes.Length; i++)
                _nameBoxes[i].Text = PhysicsLayers.GetName(i);
            RefreshMatrix();
        };
        BtnSave.Click += (_, _) =>
        {
            for (int i = 0; i < _nameBoxes.Length; i++)
                PhysicsLayers.SetName(i, _nameBoxes[i].Text);
            if (ProjectService.Current == null)
            {
                Log.Warning("[PhysicsLayers] Open a project before saving.");
                return;
            }
            if (PhysicsLayers.TrySaveToProject())
                Log.Success("[PhysicsLayers] Saved ProjectSettings/physics.layers.json");
        };
        BtnClose.Click += (_, _) => Close();
    }

    void BuildMatrix()
    {
        var grid = MatrixGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();

        int n = PhysicsLayers.LayerCount;
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(28)));
        for (int c = 0; c < n; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(22)));

        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int r = 0; r < n; r++)
            grid.RowDefinitions.Add(new RowDefinition(new GridLength(22)));

        for (int c = 0; c < n; c++)
        {
            var header = new TextBlock
            {
                Text = c.ToString(),
                FontSize = 10,
                Opacity = 0.6,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Avalonia.Controls.Grid.SetRow(header, 0);
            Avalonia.Controls.Grid.SetColumn(header, c + 1);
            grid.Children.Add(header);
        }

        for (int r = 0; r < n; r++)
        {
            var rowLabel = new TextBlock
            {
                Text = r.ToString(),
                FontSize = 10,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center
            };
            Avalonia.Controls.Grid.SetRow(rowLabel, r + 1);
            Avalonia.Controls.Grid.SetColumn(rowLabel, 0);
            grid.Children.Add(rowLabel);

            for (int c = 0; c <= r; c++)
            {
                int a = r, b = c;
                var cb = new CheckBox
                {
                    IsChecked = PhysicsLayers.GetCollide(a, b),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 18,
                    Padding = new Avalonia.Thickness(0)
                };
                ToolTip.SetTip(cb, $"{PhysicsLayers.GetName(a)} × {PhysicsLayers.GetName(b)}");
                cb.IsCheckedChanged += (_, _) =>
                {
                    if (_syncingMatrix) return;
                    PhysicsLayers.SetCollide(a, b, cb.IsChecked == true);
                    RefreshMatrix();
                };
                _cells[r, c] = cb;
                if (r != c) _cells[c, r] = cb;
                Avalonia.Controls.Grid.SetRow(cb, r + 1);
                Avalonia.Controls.Grid.SetColumn(cb, c + 1);
                grid.Children.Add(cb);
            }
        }
    }

    void RefreshMatrix()
    {
        _syncingMatrix = true;
        try
        {
            int n = PhysicsLayers.LayerCount;
            for (int r = 0; r < n; r++)
            {
                for (int c = 0; c <= r; c++)
                {
                    var cb = _cells[r, c];
                    if (cb != null)
                        cb.IsChecked = PhysicsLayers.GetCollide(r, c);
                }
            }
        }
        finally
        {
            _syncingMatrix = false;
        }
    }
}

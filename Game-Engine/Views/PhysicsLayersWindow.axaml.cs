#nullable enable
using System;
using Avalonia.Controls;
using Avalonia.Layout;
using Game_Engine.Core;
using Game_Engine.Core.Physics;

namespace Game_Engine.Views;

public partial class PhysicsLayersWindow : Window
{
    readonly TextBox[] _nameBoxes = new TextBox[PhysicsLayers.LayerCount];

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
            _nameBoxes[i] = box;
            Avalonia.Controls.Grid.SetColumn(box, 1);
            row.Children.Add(box);
            LayerRows.Children.Add(row);
        }

        BtnReset.Click += (_, _) =>
        {
            PhysicsLayers.ResetToDefaults();
            for (int i = 0; i < _nameBoxes.Length; i++)
                _nameBoxes[i].Text = PhysicsLayers.GetName(i);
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
}

#nullable enable
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Game_Engine.Core.Audio;

namespace Game_Engine.Views;

public partial class AudioMixerWindow : Window
{
    public AudioMixerWindow()
    {
        InitializeComponent();
        AudioMixer.EnsureProjectHooks();
        AudioMixer.TryLoadFromProject();
        Rebuild();

        if (this.FindControl<Button>("BtnSave") is { } save)
            save.Click += (_, _) => AudioMixer.TrySaveToProject();
        if (this.FindControl<Button>("BtnReset") is { } reset)
            reset.Click += (_, _) => { AudioMixer.ResetToDefaults(); Rebuild(); };
        if (this.FindControl<Button>("BtnClose") is { } close)
            close.Click += (_, _) => Close();
    }

    void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    void Rebuild()
    {
        var host = this.FindControl<StackPanel>("GroupRows");
        if (host == null) return;
        host.Children.Clear();
        AddGroup(host, AudioMixer.Master, 0);
    }

    static void AddGroup(StackPanel host, AudioMixerGroup group, int depth)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,120,70"),
            Margin = new Avalonia.Thickness(depth * 16, 0, 0, 0)
        };
        row.Children.Add(new TextBlock
        {
            Text = group.Name,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = depth == 0 ? FontWeight.SemiBold : FontWeight.Normal
        });
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = group.Volume,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(slider, 1);
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty)
                group.Volume = (float)slider.Value;
        };
        row.Children.Add(slider);
        var mute = new CheckBox
        {
            Content = "Mute",
            IsChecked = group.Muted,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(mute, 2);
        mute.IsCheckedChanged += (_, _) => group.Muted = mute.IsChecked == true;
        row.Children.Add(mute);
        host.Children.Add(row);

        foreach (var child in group.Children)
            AddGroup(host, child, depth + 1);
    }
}

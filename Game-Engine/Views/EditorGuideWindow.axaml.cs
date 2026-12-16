#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Game_Engine.Views;

using GuideTopic = EditorGuideContent.GuideTopic;

public partial class EditorGuideWindow : Window
{
    static EditorGuideWindow? _open;

    readonly List<GuideTopic> _topics = EditorGuideContent.BuildTopics();
    bool _advanced;

    public EditorGuideWindow()
    {
        InitializeComponent();
        BtnBasics.Click += (_, _) => SetMode(false);
        BtnAdvanced.Click += (_, _) => SetMode(true);
        SearchBox.TextChanged += (_, _) => RefreshList(keepSelection: false);
        TopicList.SelectionChanged += (_, _) => RenderSelected();
        Closed += (_, _) => { if (ReferenceEquals(_open, this)) _open = null; };
        SetMode(false);
    }

    public static void ShowOrActivate(Window owner)
    {
        if (_open != null)
        {
            _open.Activate();
            return;
        }
        _open = new EditorGuideWindow();
        _open.Show(owner);
    }

    void SetMode(bool advanced)
    {
        _advanced = advanced;
        BtnBasics.Classes.Set("on", !advanced);
        BtnAdvanced.Classes.Set("on", advanced);
        RefreshList(keepSelection: false);
    }

    void RefreshList(bool keepSelection)
    {
        var prev = TopicList.SelectedItem as GuideTopic;
        var q = (SearchBox.Text ?? "").Trim();
        IEnumerable<GuideTopic> src = _topics.Where(t => t.Advanced == _advanced);
        if (q.Length > 0)
        {
            src = src.Where(t =>
                t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Tip.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Reference.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase))
                || t.Steps.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase))
                || (t.Gotchas?.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false)
                || (t.Related?.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false));
        }
        var list = src.ToList();
        TopicList.ItemsSource = list;
        if (keepSelection && prev != null && list.Contains(prev))
            TopicList.SelectedItem = prev;
        else
            TopicList.SelectedIndex = list.Count > 0 ? 0 : -1;
        if (list.Count == 0)
            ShowEmpty(q);
    }

    void RenderSelected()
    {
        if (TopicList.SelectedItem is not GuideTopic topic)
        {
            if (TopicList.ItemCount == 0)
                ShowEmpty(SearchBox.Text ?? "");
            return;
        }
        Body.Children.Clear();
        Body.Children.Add(new TextBlock
        {
            Text = topic.Advanced ? "Advanced" : "Basics",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.55,
            Margin = new Avalonia.Thickness(0, 0, 0, 2)
        });
        Body.Children.Add(new TextBlock
        {
            Text = topic.Title,
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        Body.Children.Add(new TextBlock
        {
            Text = topic.Summary,
            FontSize = 14,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 0, 0, 8)
        });

        if (topic.Reference.Length > 0)
        {
            Body.Children.Add(new TextBlock
            {
                Text = "At a glance",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Opacity = 0.75,
                Margin = new Avalonia.Thickness(0, 4, 0, 4)
            });
            foreach (var line in topic.Reference)
            {
                var bullet = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("14,*"),
                    Margin = new Avalonia.Thickness(0, 0, 0, 4)
                };
                bullet.Children.Add(new TextBlock
                {
                    Text = "•",
                    FontSize = 14,
                    Opacity = 0.6,
                    VerticalAlignment = VerticalAlignment.Top
                });
                var text = new TextBlock
                {
                    Text = line,
                    FontSize = 13,
                    Opacity = 0.9,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18
                };
                Grid.SetColumn(text, 1);
                bullet.Children.Add(text);
                Body.Children.Add(bullet);
            }
        }

        if (topic.Steps.Length > 0)
        {
            Body.Children.Add(new TextBlock
            {
                Text = "Walkthrough",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Opacity = 0.75,
                Margin = new Avalonia.Thickness(0, 10, 0, 6)
            });
        }

        for (int i = 0; i < topic.Steps.Length; i++)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("28,*"),
                Margin = new Avalonia.Thickness(0, 0, 0, 6)
            };
            row.Children.Add(new TextBlock
            {
                Text = (i + 1).ToString(),
                FontWeight = FontWeight.SemiBold,
                FontSize = 14,
                Opacity = 0.55,
                VerticalAlignment = VerticalAlignment.Top
            });
            var step = new TextBlock
            {
                Text = topic.Steps[i],
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20
            };
            Grid.SetColumn(step, 1);
            row.Children.Add(step);
            Body.Children.Add(row);
        }

        AppendBulletSection("Common mistakes", topic.Gotchas, bulletOpacity: 0.75, accent: true);
        AppendBulletSection("See also", topic.Related, bulletOpacity: 0.5, accent: false);

        if (!string.IsNullOrWhiteSpace(topic.Tip))
        {
            Body.Children.Add(new Border
            {
                Margin = new Avalonia.Thickness(0, 10, 0, 0),
                Padding = new Avalonia.Thickness(12, 10),
                CornerRadius = new Avalonia.CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(28, 80, 140, 220)),
                Child = new TextBlock
                {
                    Text = "Tip — " + topic.Tip,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13
                }
            });
        }
    }

    void AppendBulletSection(string heading, string[]? lines, double bulletOpacity, bool accent)
    {
        if (lines is not { Length: > 0 }) return;
        Body.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Opacity = accent ? 0.8 : 0.65,
            Margin = new Avalonia.Thickness(0, 10, 0, 4)
        });
        foreach (var line in lines)
        {
            var bullet = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("14,*"),
                Margin = new Avalonia.Thickness(0, 0, 0, 4)
            };
            bullet.Children.Add(new TextBlock
            {
                Text = accent ? "!" : "→",
                FontSize = 13,
                Opacity = bulletOpacity,
                VerticalAlignment = VerticalAlignment.Top
            });
            var text = new TextBlock
            {
                Text = line,
                FontSize = 13,
                Opacity = 0.88,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            Grid.SetColumn(text, 1);
            bullet.Children.Add(text);
            Body.Children.Add(bullet);
        }
    }

    void ShowEmpty(string query)
    {
        Body.Children.Clear();
        Body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(query) ? "Pick a topic." : $"Nothing matches “{query.Trim()}”.",
            FontSize = 16,
            Opacity = 0.7
        });
    }
}

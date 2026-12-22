using System.Collections.Generic;
using Avalonia.Controls;

namespace Game_Engine.Docking;

public enum DockRegion { Left, Center, CenterSecondary, Right, BottomLeft, Bottom }

public sealed class DockManager
{
    private readonly TabControl _left, _center, _centerSecondary, _right, _bottomLeft, _bottom;

    private sealed class Registration
    {
        public TabItem Tab = null!;
        public DockRegion Home;
        public Window? FloatWindow;
        public string Header = "";
        public Control Content = null!;
    }

    private readonly Dictionary<Control, Registration> _map = new();

    public DockManager(TabControl left, TabControl center, TabControl centerSecondary, TabControl right,
                       TabControl bottomLeft, TabControl bottom)
    {
        _left = left; _center = center; _centerSecondary = centerSecondary; _right = right;
        _bottomLeft = bottomLeft; _bottom = bottom;
    }

    public void Add(Control content, string header, DockRegion region)
    {
        var tab = new TabItem { Header = header, Content = content };
        Host(region).Items.Add(tab);
        _map[content] = new Registration
        {
            Tab = tab,
            Home = region,
            Header = header,
            Content = content
        };
    }

    public void DockTo(Control content, DockRegion region)
    {
        if (!_map.TryGetValue(content, out var reg)) return;

        // Remove from current host, if any
        if (reg.Tab.Parent is TabControl oldHost)
            oldHost.Items.Remove(reg.Tab);

        // If floating, detach content and close the window without callbacks
        if (reg.FloatWindow is ToolWindow tw)
        {
            if (ReferenceEquals(tw.Content, reg.Content))
                tw.Content = null;      // avoid "already has a visual parent"
            tw.CloseFromManager();
            reg.FloatWindow = null;
        }

        reg.Tab.Content = reg.Content;
        Host(region).Items.Add(reg.Tab);
        reg.Home = region;
    }

    public void Float(Control content) => Float(content, null, null);

    /// <summary>Float <paramref name="content"/>, optionally at a saved screen position / size.</summary>
    public void Float(Control content, Avalonia.PixelPoint? position, Avalonia.Size? size)
    {
        if (!_map.TryGetValue(content, out var reg)) return;
        if (reg.FloatWindow != null) return;

        if (reg.Tab.Parent is TabControl oldHost)
            oldHost.Items.Remove(reg.Tab);

        reg.Tab.Content = null; // content moves into floating window

        // On user close: REMOVE the panel, do NOT re-dock.
        var win = new ToolWindow(reg.Header, reg.Content, () => Close(content));
        if (CanClosePanel is { } canClose)
            win.CanUserClose = () => canClose(content);
        if (size is { Width: > 50, Height: > 50 } s)
        {
            win.Width = s.Width;
            win.Height = s.Height;
        }
        if (position is { } p)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Position = p;
        }
        reg.FloatWindow = win;
        win.Show();
    }

    /// <summary>Every registered panel, docked or floating.</summary>
    public IEnumerable<Control> AllContents => _map.Keys;

    /// <summary>Floating panels with the region they re-dock to.</summary>
    public IEnumerable<(Control Content, DockRegion Home, string Header, Window Window)> FloatingPanels
    {
        get
        {
            foreach (var reg in _map.Values)
                if (reg.FloatWindow is { } w)
                    yield return (reg.Content, reg.Home, reg.Header, w);
        }
    }

    /// <summary>Put every floating panel back into its home region.</summary>
    public void DockAllFloating()
    {
        var list = new List<(Control, DockRegion)>();
        foreach (var f in FloatingPanels) list.Add((f.Content, f.Home));
        foreach (var (c, home) in list) DockTo(c, home);
    }

    /// <summary>Asked before a user closes a panel (tab menu or floating window X).</summary>
    public System.Func<Control, System.Threading.Tasks.Task<bool>>? CanClosePanel { get; set; }

    /// <summary>Close after <see cref="CanClosePanel"/> agrees. Returns false when the user cancelled.</summary>
    public async System.Threading.Tasks.Task<bool> TryCloseAsync(Control content)
    {
        if (CanClosePanel != null && !await CanClosePanel(content)) return false;
        Close(content);
        return true;
    }

    public void Close(Control content)
    {
        if (!_map.TryGetValue(content, out var reg)) return;

        // Remove from host
        if (reg.Tab.Parent is TabControl host)
            host.Items.Remove(reg.Tab);

        // If floating, detach content then close without recursion
        if (reg.FloatWindow is ToolWindow tw)
        {
            if (ReferenceEquals(tw.Content, reg.Content))
                tw.Content = null;
            tw.CloseFromManager();
        }

        reg.FloatWindow = null;
        _map.Remove(content);
    }

    private TabControl Host(DockRegion r) => r switch
    {
        DockRegion.Left => _left,
        DockRegion.Center => _center,
        DockRegion.CenterSecondary => _centerSecondary,
        DockRegion.Right => _right,
        DockRegion.BottomLeft => _bottomLeft,
        _ => _bottom
    };
}

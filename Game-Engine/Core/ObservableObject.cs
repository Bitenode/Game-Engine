using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Game_Engine.Core;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, ArgsFor(name));
        return true;
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PropertyChangedEventArgs> s_args = new();
    static PropertyChangedEventArgs ArgsFor(string? name)
        => name == null ? new PropertyChangedEventArgs(null) : s_args.GetOrAdd(name, static n => new PropertyChangedEventArgs(n));

    /// <summary>Raise <see cref="PropertyChanged"/> from undo/inspector when a setter did not (auto-properties, reflection).</summary>
    public void NotifyPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

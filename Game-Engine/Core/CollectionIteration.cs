#nullable enable
using System.Collections.ObjectModel;

namespace Game_Engine.Core;

/// <summary>
/// Allocation-free <c>foreach</c> over the scene graph's observable collections. Their own enumerator is an
/// interface, so every loop put one object on the heap: with several walks over the whole scene a frame that
/// was most of what the game thread allocated.
/// </summary>
public static class CollectionIteration
{
    /// <summary>Iterate by index. Items added or removed during the loop do not throw.</summary>
    public static IndexedItems<T> Each<T>(this Collection<T> items) => new(items);

    public readonly struct IndexedItems<T>
    {
        readonly Collection<T> _items;
        internal IndexedItems(Collection<T> items) => _items = items;
        public Enumerator GetEnumerator() => new(_items);

        public struct Enumerator
        {
            readonly Collection<T> _items;
            int _index;

            internal Enumerator(Collection<T> items)
            {
                _items = items;
                _index = -1;
            }

            public T Current => _items[_index];
            public bool MoveNext() => ++_index < _items.Count;
        }
    }
}
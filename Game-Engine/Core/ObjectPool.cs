#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core
{
    /// <summary>Generic pool of reusable objects. Not thread-safe.</summary>
    public sealed class ObjectPool<T> where T : class
    {
        readonly Stack<T> _free = new();
        readonly Func<T> _create;
        readonly Action<T>? _onGet, _onRelease, _onDestroy;
        readonly HashSet<T>? _released;

        /// <param name="maxSize">Released items beyond this count are destroyed instead of kept.</param>
        /// <param name="collectionCheck">Detect double release (costs a HashSet).</param>
        public ObjectPool(Func<T> create, Action<T>? onGet = null, Action<T>? onRelease = null, Action<T>? onDestroy = null,
            int maxSize = 10000, bool collectionCheck = true)
        {
            _create = create ?? throw new ArgumentNullException(nameof(create));
            _onGet = onGet;
            _onRelease = onRelease;
            _onDestroy = onDestroy;
            MaxSize = Math.Max(1, maxSize);
            if (collectionCheck) _released = new HashSet<T>(ReferenceEqualityComparer.Instance);
        }

        public int MaxSize { get; }
        public int CountInactive => _free.Count;
        public int CountAll { get; private set; }
        public int CountActive => CountAll - _free.Count;

        public T Get()
        {
            T item;
            if (_free.Count > 0)
            {
                item = _free.Pop();
                _released?.Remove(item);
            }
            else
            {
                item = _create();
                CountAll++;
            }
            _onGet?.Invoke(item);
            return item;
        }

        public void Release(T item)
        {
            if (item == null) return;
            if (_released != null && !_released.Add(item))
                throw new InvalidOperationException("Item was already released to the pool.");
            _onRelease?.Invoke(item);
            if (_free.Count < MaxSize)
            {
                _free.Push(item);
                return;
            }
            _released?.Remove(item);
            CountAll--;
            _onDestroy?.Invoke(item);
        }

        /// <summary>Create items up front so the first Gets do not allocate.</summary>
        public void Prewarm(int count)
        {
            var tmp = new List<T>(count);
            for (int i = 0; i < count; i++) tmp.Add(Get());
            foreach (var t in tmp) Release(t);
        }

        public void Clear()
        {
            while (_free.Count > 0)
            {
                var item = _free.Pop();
                CountAll--;
                _onDestroy?.Invoke(item);
            }
            _released?.Clear();
        }
    }

    /// <summary>Optional callbacks for components on pooled GameObjects (OnEnable/OnDisable also fire on reuse).</summary>
    public interface IPoolable
    {
        void OnSpawnFromPool();
        void OnReturnToPool();
    }

    /// <summary>
    /// Reuses instances of a prefab (or template GameObject) instead of instantiating and destroying them.
    /// Released objects are deactivated (components get OnDisable) and parked; <see cref="Spawn"/> reactivates them
    /// (OnEnable; Start only ran once). Components implementing <see cref="IPoolable"/> are notified as well.
    /// </summary>
    public sealed class GameObjectPool
    {
        readonly Prefab? _prefab;
        readonly GameObject? _template;
        readonly ObjectPool<GameObject> _pool;
        readonly HashSet<GameObject> _owned = new(ReferenceEqualityComparer.Instance);

        public GameObjectPool(Prefab prefab, int prewarm = 0, int maxSize = 1000)
        {
            _prefab = prefab ?? throw new ArgumentNullException(nameof(prefab));
            _pool = CreatePool(maxSize);
            if (prewarm > 0) _pool.Prewarm(prewarm);
        }

        public GameObjectPool(GameObject template, int prewarm = 0, int maxSize = 1000)
        {
            _template = template ?? throw new ArgumentNullException(nameof(template));
            _pool = CreatePool(maxSize);
            if (prewarm > 0) _pool.Prewarm(prewarm);
        }

        public int CountActive => _pool.CountActive;
        public int CountInactive => _pool.CountInactive;

        ObjectPool<GameObject> CreatePool(int maxSize) => new(
            create: CreateInstance,
            onGet: null,
            onRelease: go => go.SetActive(false),
            onDestroy: go => { _owned.Remove(go); GameObject.Destroy(go); },
            maxSize: maxSize,
            collectionCheck: true);

        GameObject CreateInstance()
        {
            GameObject? go = _prefab != null
                ? _prefab.Instantiate(SN.Vector3.Zero, SN.Quaternion.Identity)
                : GameObject.Instantiate(_template!);
            if (go == null) throw new InvalidOperationException("GameObjectPool could not create an instance.");
            _owned.Add(go);
            return go;
        }

        /// <summary>Take an instance, place it, and activate it.</summary>
        public GameObject Spawn(SN.Vector3 position, SN.Quaternion rotation, GameObject? parent = null)
        {
            var go = _pool.Get();
            if (!ReferenceEquals(go.Parent, parent) && parent != null) go.SetParent(parent, worldPositionStays: false);
            else if (parent == null && go.Parent != null) go.SetParent(null, worldPositionStays: false);
            go.Transform.SetPositionAndRotation(position, rotation);
            go.SetActive(true);
            Notify(go, spawn: true);
            return go;
        }

        public GameObject Spawn() => Spawn(SN.Vector3.Zero, SN.Quaternion.Identity);

        /// <summary>Return an instance obtained from <see cref="Spawn"/>. Objects not from this pool are destroyed.</summary>
        public void Release(GameObject go)
        {
            if (go == null) return;
            if (!_owned.Contains(go))
            {
                GameObject.Destroy(go);
                return;
            }
            Notify(go, spawn: false);
            _pool.Release(go);
        }

        /// <summary>Destroy all parked instances (active ones stay alive and are no longer tracked).</summary>
        public void Clear() => _pool.Clear();

        static readonly List<IPoolable> s_poolables = new();

        static void Notify(GameObject go, bool spawn)
        {
            s_poolables.Clear();
            go.GetComponentsInChildren(s_poolables);
            for (int i = 0; i < s_poolables.Count; i++)
            {
                try
                {
                    if (spawn) s_poolables[i].OnSpawnFromPool();
                    else s_poolables[i].OnReturnToPool();
                }
                catch (Exception ex) { Log.Error(ex, spawn ? "IPoolable.OnSpawnFromPool" : "IPoolable.OnReturnToPool"); }
            }
            s_poolables.Clear();
        }
    }
}

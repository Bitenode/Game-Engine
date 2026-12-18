#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Server-authoritative health mirrored through <see cref="NetworkSyncVars"/> (<c>hp</c> / <c>maxHp</c>).
    /// Place beside <see cref="NetworkIdentity"/> + <see cref="NetworkSyncVars"/> and a sample <c>Health</c> (or implement
    /// damage via <see cref="ApplyDamage"/> directly). Clients apply sync-var values; only the server mutates.
    /// </summary>
    [ComponentCategory("Samples/Networking")]
    [Require(typeof(NetworkIdentity))]
    public sealed class NetworkedHealth : Behavior
    {
        public const string HpKey = "hp";
        public const string MaxHpKey = "maxHp";

        [Persist] public float MaxHealth { get; set; } = 100f;
        [Persist] public float Current { get; set; } = 100f;
        [Persist] public bool SyncEveryFrame { get; set; }

        NetworkSyncVars? _vars;
        NetworkIdentity? _identity;
        float _lastPushed = float.NaN;
        object? _sampleHealth; // Standard Assets Health when present
        System.Reflection.PropertyInfo? _sampleCurrent;
        System.Reflection.PropertyInfo? _sampleMax;

        public bool IsDead => Current <= 0f;

        public override void OnEnable()
        {
            base.OnEnable();
            _identity = GetComponent<NetworkIdentity>();
            _vars = GetComponent<NetworkSyncVars>();
            if (_vars == null)
            {
                _vars = new NetworkSyncVars();
                gameObject!.AddBehavior(_vars);
            }

            BindSampleHealth();
            Current = Math.Clamp(Current, 0f, Math.Max(0.01f, MaxHealth));
            if (NetworkGameplayRules.IsAuthoritativePeer)
                PushSync(force: true);
        }

        public override void Update()
        {
            if (_vars == null) return;

            if (NetworkGameplayRules.IsAuthoritativePeer)
            {
                PullFromSampleHealth();
                if (SyncEveryFrame || Math.Abs(Current - _lastPushed) > 0.01f)
                    PushSync(force: false);
            }
            else
            {
                if (_vars.TryGetFloat(MaxHpKey, out float max) && max > 0f)
                    MaxHealth = max;
                if (_vars.TryGetFloat(HpKey, out float hp))
                {
                    Current = hp;
                    PushToSampleHealth();
                }
            }
        }

        /// <summary>Server-only damage. No-ops on clients / remote proxies.</summary>
        public void ApplyDamage(float amount)
        {
            if (!NetworkGameplayRules.IsAuthoritativePeer) return;
            if (amount <= 0f || IsDead) return;
            Current = Math.Max(0f, Current - amount);
            PushToSampleHealth();
            PushSync(force: true);
        }

        /// <summary>Server-only heal.</summary>
        public void Heal(float amount)
        {
            if (!NetworkGameplayRules.IsAuthoritativePeer) return;
            if (amount <= 0f || MaxHealth <= 0f) return;
            Current = Math.Min(MaxHealth, Current + amount);
            PushToSampleHealth();
            PushSync(force: true);
        }

        void PushSync(bool force)
        {
            if (_vars == null) return;
            if (!force && Math.Abs(Current - _lastPushed) <= 0.01f) return;
            _vars.SetFloat(MaxHpKey, MaxHealth);
            _vars.SetFloat(HpKey, Current);
            _lastPushed = Current;
        }

        void BindSampleHealth()
        {
            foreach (var b in gameObject!.Behaviors)
            {
                if (b == null || b == this) continue;
                var t = b.GetType();
                if (!string.Equals(t.Name, "Health", StringComparison.Ordinal)) continue;
                _sampleHealth = b;
                _sampleCurrent = t.GetProperty("Current");
                _sampleMax = t.GetProperty("MaxHealth");
                if (_sampleMax?.GetValue(b) is float mx && mx > 0f)
                    MaxHealth = mx;
                if (_sampleCurrent?.GetValue(b) is float cur)
                    Current = cur;
                break;
            }
        }

        void PullFromSampleHealth()
        {
            if (_sampleHealth == null || _sampleCurrent == null) return;
            if (_sampleCurrent.GetValue(_sampleHealth) is float cur)
                Current = cur;
            if (_sampleMax?.GetValue(_sampleHealth) is float mx && mx > 0f)
                MaxHealth = mx;
        }

        void PushToSampleHealth()
        {
            if (_sampleHealth == null) return;
            try
            {
                _sampleMax?.SetValue(_sampleHealth, MaxHealth);
                _sampleCurrent?.SetValue(_sampleHealth, Current);
            }
            catch { }
        }
    }
}

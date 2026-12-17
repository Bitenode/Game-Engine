#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Key/value sync bag on a networked object. Server (or owning peer via server relay) pushes dirty vars
    /// with a reliable <c>SyncVars</c> message. Clients apply when they do not have authority.
    /// </summary>
    [ComponentCategory("Networking")]
    [Require(typeof(NetworkIdentity))]
    public sealed class NetworkSyncVars : Behavior
    {
        public enum VarType : byte
        {
            Int32 = 1,
            Float = 2,
            Bool = 3,
            String = 4
        }

        readonly Dictionary<string, (VarType Type, object Value)> _vars = new(StringComparer.Ordinal);
        readonly HashSet<string> _dirty = new(StringComparer.Ordinal);

        /// <summary>Max UTF-16 length for string sync vars.</summary>
        public const int MaxStringChars = 256;

        /// <summary>Max keys per object.</summary>
        public const int MaxKeys = 64;

        public IReadOnlyDictionary<string, (VarType Type, object Value)> Vars => _vars;

        public void SetInt(string key, int value) => Set(key, VarType.Int32, value);
        public void SetFloat(string key, float value) => Set(key, VarType.Float, value);
        public void SetBool(string key, bool value) => Set(key, VarType.Bool, value);
        public void SetString(string key, string value)
        {
            value ??= "";
            if (value.Length > MaxStringChars)
                value = value[..MaxStringChars];
            Set(key, VarType.String, value);
        }

        public bool TryGetInt(string key, out int value)
        {
            if (_vars.TryGetValue(key, out var e) && e.Type == VarType.Int32)
            {
                value = (int)e.Value;
                return true;
            }
            value = 0;
            return false;
        }

        public bool TryGetFloat(string key, out float value)
        {
            if (_vars.TryGetValue(key, out var e) && e.Type == VarType.Float)
            {
                value = (float)e.Value;
                return true;
            }
            value = 0;
            return false;
        }

        public bool TryGetBool(string key, out bool value)
        {
            if (_vars.TryGetValue(key, out var e) && e.Type == VarType.Bool)
            {
                value = (bool)e.Value;
                return true;
            }
            value = false;
            return false;
        }

        public bool TryGetString(string key, out string value)
        {
            if (_vars.TryGetValue(key, out var e) && e.Type == VarType.String)
            {
                value = (string)e.Value;
                return true;
            }
            value = "";
            return false;
        }

        void Set(string key, VarType type, object value)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            key = key.Trim();
            if (key.Length > 64) key = key[..64];
            if (!_vars.ContainsKey(key) && _vars.Count >= MaxKeys) return;

            if (_vars.TryGetValue(key, out var existing)
                && existing.Type == type
                && Equals(existing.Value, value))
                return;

            _vars[key] = (type, value);
            _dirty.Add(key);

            var ni = GetComponent<NetworkIdentity>();
            if (ni != null)
                NetworkManager.NotifySyncVarsDirty(ni);
        }

        public bool HasDirty => _dirty.Count > 0;

        internal void WriteDirty(BinaryWriter bw)
        {
            var keys = new List<string>(_dirty);
            bw.Write(keys.Count);
            foreach (var key in keys)
            {
                if (!_vars.TryGetValue(key, out var e)) continue;
                bw.Write(key);
                bw.Write((byte)e.Type);
                WriteValue(bw, e.Type, e.Value);
            }
            _dirty.Clear();
        }

        internal void WriteAll(BinaryWriter bw)
        {
            bw.Write(_vars.Count);
            foreach (var kv in _vars)
            {
                bw.Write(kv.Key);
                bw.Write((byte)kv.Value.Type);
                WriteValue(bw, kv.Value.Type, kv.Value.Value);
            }
            _dirty.Clear();
        }

        /// <summary>Apply a count-prefixed key list from a SyncVars packet.</summary>
        internal void ReadApply(BinaryReader br, bool force)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > MaxKeys) return;
            for (int i = 0; i < count; i++)
            {
                string key = br.ReadString();
                var type = (VarType)br.ReadByte();
                object value = ReadValue(br, type);
                if (!force)
                {
                    var ni = GetComponent<NetworkIdentity>();
                    if (ni != null && ni.HasAuthority) continue;
                }
                _vars[key] = (type, value);
            }
        }

        static void WriteValue(BinaryWriter bw, VarType type, object value)
        {
            switch (type)
            {
                case VarType.Int32: bw.Write((int)value); break;
                case VarType.Float: bw.Write((float)value); break;
                case VarType.Bool: bw.Write((bool)value); break;
                case VarType.String: bw.Write((string)value); break;
            }
        }

        static object ReadValue(BinaryReader br, VarType type) => type switch
        {
            VarType.Int32 => br.ReadInt32(),
            VarType.Float => br.ReadSingle(),
            VarType.Bool => br.ReadBoolean(),
            VarType.String => br.ReadString(),
            _ => ""
        };
    }
}

#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Input
{
    sealed class ActionOverride
    {
        public List<KeyCode>? Keys;
        public List<MouseButton>? MouseButtons;
        public List<GamepadButton>? GamepadButtons;
    }

    sealed class AxisOverride
    {
        public List<KeyCode>? Positive;
        public List<KeyCode>? Negative;
        public List<GamepadButton>? PositiveButtons;
        public List<GamepadButton>? NegativeButtons;
    }

    public static partial class Input
    {
        /// <summary>Map that actions and axes join when none is given (including every binding from older files).</summary>
        public const string DefaultActionMap = "Gameplay";

        static readonly HashSet<string> sDisabledMaps = new(StringComparer.Ordinal);
        static readonly Dictionary<string, ActionOverride> sActionOverrides = new(StringComparer.Ordinal);
        static readonly Dictionary<string, AxisOverride> sAxisOverrides = new(StringComparer.Ordinal);

        // ------------ Action maps ------------

        /// <summary>Re-enable every action and axis in <paramref name="map"/>.</summary>
        public static void EnableActionMap(string map)
        {
            if (!string.IsNullOrEmpty(map)) sDisabledMaps.Remove(map);
        }

        /// <summary>Actions and axes in a disabled map report not pressed / 0 until it is enabled again.</summary>
        public static void DisableActionMap(string map)
        {
            if (!string.IsNullOrEmpty(map)) sDisabledMaps.Add(map);
        }

        public static void SetActionMapEnabled(string map, bool enabled)
        {
            if (enabled) EnableActionMap(map);
            else DisableActionMap(map);
        }

        /// <summary>Maps are enabled unless <see cref="DisableActionMap"/> was called (reset by <see cref="ClearAll"/>).</summary>
        public static bool IsActionMapEnabled(string map) => string.IsNullOrEmpty(map) || !sDisabledMaps.Contains(map);

        static bool IsMapLive(string map) => sDisabledMaps.Count == 0 || !sDisabledMaps.Contains(map);

        /// <summary>Every map used by an action or axis, sorted.</summary>
        public static List<string> GetActionMapNames()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in sActions) set.Add(kv.Value.Map);
            foreach (var kv in sAxes) set.Add(kv.Value.Map);
            var list = new List<string>(set);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public static string? GetActionMap(string action)
            => action != null && sActions.TryGetValue(action, out var b) ? b.Map : null;

        public static string? GetAxisMap(string axis)
            => axis != null && sAxes.TryGetValue(axis, out var a) ? a.Map : null;

        /// <summary>Move an existing action into <paramref name="map"/>. Returns false if the action does not exist.</summary>
        public static bool SetActionMap(string action, string map)
        {
            if (action == null || !sActions.TryGetValue(action, out var b)) return false;
            b.Map = string.IsNullOrWhiteSpace(map) ? DefaultActionMap : map.Trim();
            return true;
        }

        public static bool SetAxisMap(string axis, string map)
        {
            if (axis == null || !sAxes.TryGetValue(axis, out var a)) return false;
            a.Map = string.IsNullOrWhiteSpace(map) ? DefaultActionMap : map.Trim();
            return true;
        }

        // ------------ Runtime overrides (player rebinding) ------------
        // Overrides sit on top of the project bindings so the editor never saves a player's
        // rebinds into ProjectSettings/input.bindings.json. A null list keeps the project binding.

        public static bool HasBindingOverrides => sActionOverrides.Count > 0 || sAxisOverrides.Count > 0;

        public static void SetActionOverride(string action, IEnumerable<KeyCode>? keys,
            IEnumerable<MouseButton>? mouse = null, IEnumerable<GamepadButton>? gamepad = null)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            if (!sActionOverrides.TryGetValue(action, out var o))
            {
                o = new ActionOverride();
                sActionOverrides[action] = o;
            }
            if (keys != null) o.Keys = new List<KeyCode>(keys);
            if (mouse != null) o.MouseButtons = new List<MouseButton>(mouse);
            if (gamepad != null) o.GamepadButtons = new List<GamepadButton>(gamepad);
        }

        public static void SetAxisOverride(string axis, IEnumerable<KeyCode>? positive, IEnumerable<KeyCode>? negative,
            IEnumerable<GamepadButton>? positiveButtons = null, IEnumerable<GamepadButton>? negativeButtons = null)
        {
            if (string.IsNullOrWhiteSpace(axis)) return;
            if (!sAxisOverrides.TryGetValue(axis, out var o))
            {
                o = new AxisOverride();
                sAxisOverrides[axis] = o;
            }
            if (positive != null) o.Positive = new List<KeyCode>(positive);
            if (negative != null) o.Negative = new List<KeyCode>(negative);
            if (positiveButtons != null) o.PositiveButtons = new List<GamepadButton>(positiveButtons);
            if (negativeButtons != null) o.NegativeButtons = new List<GamepadButton>(negativeButtons);
        }

        public static bool ClearActionOverride(string action) => action != null && sActionOverrides.Remove(action);

        public static bool ClearAxisOverride(string axis) => axis != null && sAxisOverrides.Remove(axis);

        public static void ClearAllBindingOverrides()
        {
            sActionOverrides.Clear();
            sAxisOverrides.Clear();
        }

        /// <summary>Action bindings as the game sees them (project bindings plus any player override).</summary>
        public static ActionBindingInfo? GetEffectiveActionInfo(string name)
        {
            var info = GetActionInfo(name);
            if (info == null || !sActionOverrides.TryGetValue(name, out var o)) return info;
            if (o.Keys != null) { info.Keys.Clear(); info.Keys.AddRange(o.Keys); }
            if (o.MouseButtons != null) { info.MouseButtons.Clear(); info.MouseButtons.AddRange(o.MouseButtons); }
            if (o.GamepadButtons != null) { info.GamepadButtons.Clear(); info.GamepadButtons.AddRange(o.GamepadButtons); }
            return info;
        }

        public static AxisBindingInfo? GetEffectiveAxisInfo(string name)
        {
            var info = GetAxisInfo(name);
            if (info == null || !sAxisOverrides.TryGetValue(name, out var o)) return info;
            if (o.Positive != null) { info.Positive.Clear(); info.Positive.AddRange(o.Positive); }
            if (o.Negative != null) { info.Negative.Clear(); info.Negative.AddRange(o.Negative); }
            if (o.PositiveButtons != null) { info.PositiveButtons.Clear(); info.PositiveButtons.AddRange(o.PositiveButtons); }
            if (o.NegativeButtons != null) { info.NegativeButtons.Clear(); info.NegativeButtons.AddRange(o.NegativeButtons); }
            return info;
        }

        internal static IEnumerable<KeyValuePair<string, ActionOverride>> ActionOverrides => sActionOverrides;
        internal static IEnumerable<KeyValuePair<string, AxisOverride>> AxisOverrides => sAxisOverrides;

        static void ResolveAxisLists(AxisBinding a,
            out List<KeyCode> posKeys, out List<KeyCode> negKeys,
            out List<GamepadButton> posPad, out List<GamepadButton> negPad)
        {
            AxisOverride? o = null;
            if (sAxisOverrides.Count > 0) sAxisOverrides.TryGetValue(a.Name, out o);
            posKeys = o?.Positive ?? a.Positive;
            negKeys = o?.Negative ?? a.Negative;
            posPad = o?.PositiveButtons ?? a.PositiveButtons;
            negPad = o?.NegativeButtons ?? a.NegativeButtons;
        }

        internal static bool HasAction(string name) => name != null && sActions.ContainsKey(name);
        internal static bool HasAxis(string name) => name != null && sAxes.ContainsKey(name);

        internal static void CopyHeldKeys(HashSet<KeyCode> into)
        {
            into.Clear();
            foreach (var k in sHeldKeys) into.Add(k);
        }

        internal static void CopyHeldMouse(HashSet<MouseButton> into)
        {
            into.Clear();
            foreach (var m in sHeldMouse) into.Add(m);
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Game_Engine.Core.Input
{
    [Flags]
    public enum RebindDevices
    {
        None = 0,
        Keyboard = 1,
        Mouse = 2,
        Gamepad = 4,
        All = Keyboard | Mouse | Gamepad
    }

    public enum RebindOutcome { Completed, Canceled }

    public enum InputControlKind { None, Key, Mouse, Gamepad }

    /// <summary>What <see cref="InputRebinder"/> captured (or that the player canceled).</summary>
    public readonly struct RebindResult
    {
        public readonly string Name;
        public readonly bool IsAxis;
        /// <summary>For axes: true when the positive side was rebound.</summary>
        public readonly bool Positive;
        public readonly int Slot;
        public readonly RebindOutcome Outcome;
        public readonly InputControlKind Kind;
        public readonly KeyCode Key;
        public readonly MouseButton Mouse;
        public readonly GamepadButton Button;

        public RebindResult(string name, bool isAxis, bool positive, int slot, RebindOutcome outcome,
            InputControlKind kind, KeyCode key, MouseButton mouse, GamepadButton button)
        {
            Name = name; IsAxis = isAxis; Positive = positive; Slot = slot; Outcome = outcome;
            Kind = kind; Key = key; Mouse = mouse; Button = button;
        }

        public bool Completed => Outcome == RebindOutcome.Completed;
    }

    /// <summary>
    /// Runtime rebinding for players: listen for the next key / mouse button / pad button and store it as an
    /// override on top of the project bindings. Overrides are saved to a per-game JSON file
    /// (<see cref="GetOverridesPath"/>) and loaded automatically the first frame a project is active.
    /// <see cref="Update"/> runs from <see cref="Input.NewFrame"/>; calling it again in the same frame is a no-op.
    /// </summary>
    public static class InputRebinder
    {
        public const string OverridesFileName = "input_bindings.json";

        /// <summary>Pressing this cancels listening (default Escape).</summary>
        public static KeyCode CancelKey { get; set; } = KeyCode.Escape;

        /// <summary>Optional pad button that cancels listening (default none, so every pad button can be bound).</summary>
        public static GamepadButton CancelButton { get; set; } = GamepadButton.None;

        /// <summary>Write the overrides file after every completed rebind.</summary>
        public static bool AutoSave { get; set; } = true;

        /// <summary>Load the overrides file the first frame a project is active.</summary>
        public static bool AutoLoad { get; set; } = true;

        /// <summary>Replace the default file location (tests, custom save folders). Return null to disable persistence.</summary>
        public static Func<string?>? OverridesPathResolver { get; set; }

        public static bool IsListening => s_target != null;
        public static string? ListeningName => s_target;
        public static bool ListeningIsAxis => s_isAxis;

        /// <summary>
        /// True while listening and until the captured control is released, so it does not also fire its action.
        /// Actions report not pressed and UI navigation / submit is paused meanwhile.
        /// </summary>
        public static bool BlocksActions => s_target != null || s_waitRelease;

        static string? s_target;
        static bool s_isAxis;
        static bool s_positive;
        static int s_slot;
        static RebindDevices s_devices;
        static Action<RebindResult>? s_callback;
        static int s_lastFrame = -1;

        static readonly HashSet<KeyCode> s_prevKeys = new();
        static readonly HashSet<KeyCode> s_nowKeys = new();
        static readonly HashSet<MouseButton> s_prevMouse = new();
        static readonly HashSet<MouseButton> s_nowMouse = new();
        static uint s_prevPad;

        static bool s_waitRelease;
        static InputControlKind s_waitKind;
        static KeyCode s_waitKey;
        static MouseButton s_waitMouse;
        static GamepadButton s_waitButton;

        static object? s_loadedFor;

        static readonly JsonSerializerOptions s_json = CreateJson();

        static JsonSerializerOptions CreateJson()
        {
            var o = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            o.Converters.Add(new JsonStringEnumConverter());
            return o;
        }

        /// <summary>
        /// Start listening for a control for <paramref name="action"/>. The captured control replaces entry
        /// <paramref name="slot"/> of that device's list (keys, mouse buttons or pad buttons); a slot past the
        /// end appends. Returns false if the action does not exist.
        /// </summary>
        public static bool StartListening(string action, int slot, Action<RebindResult>? callback,
            RebindDevices devices = RebindDevices.All)
        {
            if (!Input.HasAction(action)) return false;
            Begin(action, false, true, slot, callback, devices);
            return true;
        }

        /// <summary>Rebind one side of a keyboard/pad-button axis (mouse buttons are ignored for axes).</summary>
        public static bool StartListeningAxis(string axis, bool positive, int slot, Action<RebindResult>? callback,
            RebindDevices devices = RebindDevices.Keyboard | RebindDevices.Gamepad)
        {
            if (!Input.HasAxis(axis)) return false;
            Begin(axis, true, positive, slot, callback, devices & ~RebindDevices.Mouse);
            return true;
        }

        static void Begin(string name, bool isAxis, bool positive, int slot, Action<RebindResult>? callback, RebindDevices devices)
        {
            if (s_target != null) Cancel();
            s_target = name;
            s_isAxis = isAxis;
            s_positive = positive;
            s_slot = Math.Max(0, slot);
            s_devices = devices;
            s_callback = callback;
            // Controls already held (the button that opened the prompt) only count after a fresh press.
            Input.CopyHeldKeys(s_prevKeys);
            Input.CopyHeldMouse(s_prevMouse);
            s_prevPad = AllPadBits();
        }

        public static void Cancel()
        {
            if (s_target == null) return;
            var r = new RebindResult(s_target, s_isAxis, s_positive, s_slot, RebindOutcome.Canceled,
                InputControlKind.None, KeyCode.None, MouseButton.Left, GamepadButton.None);
            var cb = s_callback;
            s_target = null;
            s_callback = null;
            cb?.Invoke(r);
        }

        /// <summary>Poll for the captured control. Runs once per <see cref="Input"/> frame.</summary>
        public static void Update()
        {
            int frame = Input.FrameId;
            if (frame == s_lastFrame) return;
            s_lastFrame = frame;

            if (AutoLoad) EnsureOverridesLoaded();

            if (s_waitRelease && !WaitControlHeld())
                s_waitRelease = false;

            if (s_target == null) return;

            Input.CopyHeldKeys(s_nowKeys);
            Input.CopyHeldMouse(s_nowMouse);
            uint pad = AllPadBits();

            if (s_nowKeys.Contains(CancelKey) && !s_prevKeys.Contains(CancelKey))
            {
                WaitForRelease(InputControlKind.Key, CancelKey, default, GamepadButton.None);
                Cancel();
                return;
            }
            if (CancelButton != GamepadButton.None && NewlyPressed(pad, CancelButton))
            {
                WaitForRelease(InputControlKind.Gamepad, KeyCode.None, default, CancelButton);
                Cancel();
                return;
            }

            if ((s_devices & RebindDevices.Keyboard) != 0)
            {
                foreach (var k in s_nowKeys)
                {
                    if (k == KeyCode.None || s_prevKeys.Contains(k)) continue;
                    Complete(InputControlKind.Key, k, default, GamepadButton.None);
                    return;
                }
            }
            if ((s_devices & RebindDevices.Mouse) != 0)
            {
                foreach (var m in s_nowMouse)
                {
                    if (s_prevMouse.Contains(m)) continue;
                    Complete(InputControlKind.Mouse, KeyCode.None, m, GamepadButton.None);
                    return;
                }
            }
            if ((s_devices & RebindDevices.Gamepad) != 0)
            {
                for (var b = GamepadButton.A; b <= GamepadButton.RightTrigger; b++)
                {
                    if (!NewlyPressed(pad, b)) continue;
                    Complete(InputControlKind.Gamepad, KeyCode.None, default, b);
                    return;
                }
            }

            s_prevKeys.Clear();
            foreach (var k in s_nowKeys) s_prevKeys.Add(k);
            s_prevMouse.Clear();
            foreach (var m in s_nowMouse) s_prevMouse.Add(m);
            s_prevPad = pad;
        }

        static bool NewlyPressed(uint pad, GamepadButton b)
        {
            uint m = Input.PadMaskFor(b);
            return (pad & m) != 0 && (s_prevPad & m) == 0;
        }

        static uint AllPadBits()
        {
            uint bits = 0;
            for (int i = 0; i < Input.MaxPlayers; i++) bits |= Input.PadHeldBits(i);
            return bits;
        }

        static void WaitForRelease(InputControlKind kind, KeyCode key, MouseButton mouse, GamepadButton button)
        {
            s_waitRelease = true;
            s_waitKind = kind;
            s_waitKey = key;
            s_waitMouse = mouse;
            s_waitButton = button;
        }

        static bool WaitControlHeld() => s_waitKind switch
        {
            InputControlKind.Key => Input.GetKey(s_waitKey),
            InputControlKind.Mouse => Input.GetMouse(s_waitMouse),
            InputControlKind.Gamepad => (AllPadBits() & Input.PadMaskFor(s_waitButton)) != 0,
            _ => false
        };

        static void Complete(InputControlKind kind, KeyCode key, MouseButton mouse, GamepadButton button)
        {
            string name = s_target!;
            if (s_isAxis) ApplyAxis(name, s_positive, s_slot, kind, key, button);
            else ApplyAction(name, s_slot, kind, key, mouse, button);

            var r = new RebindResult(name, s_isAxis, s_positive, s_slot, RebindOutcome.Completed, kind, key, mouse, button);
            var cb = s_callback;
            s_target = null;
            s_callback = null;
            WaitForRelease(kind, key, mouse, button);
            if (AutoSave) SaveOverrides();
            cb?.Invoke(r);
        }

        static void ApplyAction(string name, int slot, InputControlKind kind, KeyCode key, MouseButton mouse, GamepadButton button)
        {
            var info = Input.GetEffectiveActionInfo(name);
            if (info == null) return;
            switch (kind)
            {
                case InputControlKind.Key:
                    Input.SetActionOverride(name, Place(info.Keys, slot, key), null, null);
                    break;
                case InputControlKind.Mouse:
                    Input.SetActionOverride(name, null, Place(info.MouseButtons, slot, mouse), null);
                    break;
                case InputControlKind.Gamepad:
                    Input.SetActionOverride(name, null, null, Place(info.GamepadButtons, slot, button));
                    break;
            }
        }

        static void ApplyAxis(string name, bool positive, int slot, InputControlKind kind, KeyCode key, GamepadButton button)
        {
            var info = Input.GetEffectiveAxisInfo(name);
            if (info == null) return;
            if (kind == InputControlKind.Key)
            {
                if (positive) Input.SetAxisOverride(name, Place(info.Positive, slot, key), null);
                else Input.SetAxisOverride(name, null, Place(info.Negative, slot, key));
            }
            else if (kind == InputControlKind.Gamepad)
            {
                if (positive) Input.SetAxisOverride(name, null, null, Place(info.PositiveButtons, slot, button));
                else Input.SetAxisOverride(name, null, null, null, Place(info.NegativeButtons, slot, button));
            }
        }

        /// <summary>Put <paramref name="value"/> at <paramref name="slot"/> (append past the end) and drop duplicates elsewhere.</summary>
        internal static List<T> Place<T>(List<T> list, int slot, T value)
        {
            var result = new List<T>(list);
            var cmp = EqualityComparer<T>.Default;
            if (slot < result.Count) result[slot] = value;
            else result.Add(value);
            int keep = Math.Min(slot, result.Count - 1);
            for (int i = result.Count - 1; i >= 0; i--)
                if (i != keep && cmp.Equals(result[i], value)) result.RemoveAt(i);
            return result;
        }

        // ------------ Persistence ------------

        /// <summary>
        /// Per-game overrides file. Built games use <see cref="GameIdentity.LocalDataRoot"/>
        /// (<c>%LOCALAPPDATA%/&lt;Company&gt;/&lt;Product&gt;/input_bindings.json</c>, next to the saves folder); the editor uses
        /// <c>%AppData%/GameEngine/&lt;ProjectName&gt;/input_bindings.json</c>. Null without a project.
        /// </summary>
        public static string? GetOverridesPath()
        {
            if (OverridesPathResolver != null) return OverridesPathResolver();
            var proj = ProjectService.Current;
            if (proj == null) return null;
            if (GameIdentity.IsConfigured) return Path.Combine(GameIdentity.LocalDataRoot, OverridesFileName);
            string product = SanitizeFolderName(string.IsNullOrWhiteSpace(proj.Name) ? "Game" : proj.Name);
            string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(root))
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) return null;
            return Path.Combine(root, "GameEngine", product, OverridesFileName);
        }

        static string SanitizeFolderName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
            var s = new string(chars);
            return s.Length == 0 ? "Game" : s;
        }

        static void EnsureOverridesLoaded()
        {
            object? key = OverridesPathResolver ?? (object?)ProjectService.Current;
            if (key == null || ReferenceEquals(key, s_loadedFor)) return;
            s_loadedFor = key;
            LoadOverrides();
        }

        /// <summary>Forget which project's overrides were loaded so the next frame reloads them.</summary>
        public static void InvalidateLoadedOverrides() => s_loadedFor = null;

        sealed class OverridesFile
        {
            public int Version { get; set; } = 1;
            public List<ActionEntry>? Actions { get; set; }
            public List<AxisEntry>? Axes { get; set; }
        }

        sealed class ActionEntry
        {
            public string? Name { get; set; }
            public List<KeyCode>? Keys { get; set; }
            public List<MouseButton>? MouseButtons { get; set; }
            public List<GamepadButton>? GamepadButtons { get; set; }
        }

        sealed class AxisEntry
        {
            public string? Name { get; set; }
            public List<KeyCode>? Positive { get; set; }
            public List<KeyCode>? Negative { get; set; }
            public List<GamepadButton>? PositiveButtons { get; set; }
            public List<GamepadButton>? NegativeButtons { get; set; }
        }

        /// <summary>Write the current overrides. Returns the path, or null when there is no location or the write failed.</summary>
        public static string? SaveOverrides(string? path = null)
        {
            path ??= GetOverridesPath();
            if (string.IsNullOrEmpty(path)) return null;
            var file = new OverridesFile { Actions = new(), Axes = new() };
            foreach (var kv in Input.ActionOverrides)
                file.Actions.Add(new ActionEntry
                {
                    Name = kv.Key,
                    Keys = kv.Value.Keys,
                    MouseButtons = kv.Value.MouseButtons,
                    GamepadButtons = kv.Value.GamepadButtons
                });
            foreach (var kv in Input.AxisOverrides)
                file.Axes.Add(new AxisEntry
                {
                    Name = kv.Key,
                    Positive = kv.Value.Positive,
                    Negative = kv.Value.Negative,
                    PositiveButtons = kv.Value.PositiveButtons,
                    NegativeButtons = kv.Value.NegativeButtons
                });
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                IO.AtomicFile.WriteAllTextAtomic(path, JsonSerializer.Serialize(file, s_json));
                return path;
            }
            catch (Exception ex)
            {
                Log.Warning($"[Input] Could not save input overrides to '{path}': {ex.Message}");
                return null;
            }
        }

        /// <summary>Replace the current overrides with the file's contents. Returns true if a file was read.</summary>
        public static bool LoadOverrides(string? path = null)
        {
            path ??= GetOverridesPath();
            if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !File.Exists(path + ".bak"))) return false;
            OverridesFile? file;
            try
            {
                file = JsonSerializer.Deserialize<OverridesFile>(IO.AtomicFile.ReadAllTextWithBackupFallback(path), s_json);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Input] Ignoring unreadable input overrides '{path}': {ex.Message}");
                return false;
            }
            if (file == null) return false;

            Input.ClearAllBindingOverrides();
            if (file.Actions != null)
                foreach (var a in file.Actions)
                    if (!string.IsNullOrWhiteSpace(a.Name))
                        Input.SetActionOverride(a.Name!, a.Keys, a.MouseButtons, a.GamepadButtons);
            if (file.Axes != null)
                foreach (var a in file.Axes)
                    if (!string.IsNullOrWhiteSpace(a.Name))
                        Input.SetAxisOverride(a.Name!, a.Positive, a.Negative, a.PositiveButtons, a.NegativeButtons);
            return true;
        }

        /// <summary>Drop every override (and optionally write the now-empty file).</summary>
        public static void ResetAllOverrides(bool save = true)
        {
            Input.ClearAllBindingOverrides();
            if (save) SaveOverrides();
        }

        /// <summary>Drop one action's override.</summary>
        public static void ResetActionOverride(string action, bool save = true)
        {
            if (Input.ClearActionOverride(action) && save) SaveOverrides();
        }

        internal static void ResetStateForTests()
        {
            s_target = null;
            s_callback = null;
            s_waitRelease = false;
            s_lastFrame = -1;
            s_loadedFor = null;
        }
    }
}

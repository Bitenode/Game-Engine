#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Input
{
    public static partial class Input
    {
        /// <summary>Highest player count for per-player queries (one pad each).</summary>
        public const int MaxPlayers = Gamepad.MaxPads;

        /// <summary>
        /// Player whose per-player actions and axes also read keyboard and mouse (−1 = none).
        /// The merged queries without a player index always include keyboard and mouse.
        /// </summary>
        public static int KeyboardMousePlayer { get; set; } = 0;

        const uint LeftTriggerBit = 1u << 16;
        const uint RightTriggerBit = 1u << 17;

        static readonly uint[] sPadHeld = new uint[Gamepad.MaxPads];
        static readonly uint[] sPadPrev = new uint[Gamepad.MaxPads];
        static readonly bool[] sPadLeftTrigger = new bool[Gamepad.MaxPads];
        static readonly bool[] sPadRightTrigger = new bool[Gamepad.MaxPads];
        static int sPlayerAxesUpdatedInFrame = -1;

        static uint PadBit(GamepadButton b) => b switch
        {
            GamepadButton.LeftTrigger => LeftTriggerBit,
            GamepadButton.RightTrigger => RightTriggerBit,
            _ => Gamepad.ButtonMask(b)
        };

        /// <summary>Pad state for one slot: the active backend first, then the shared XInput/SDL snapshot.</summary>
        static GamepadState ReadPad(int index)
        {
            var s = InputBackends.Current.GetGamepadState(index);
            return s.Connected ? s : Gamepad.GetState(index);
        }

        /// <summary>Refresh per-pad button edges. Runs at the end of <see cref="PollGamepads"/>.</summary>
        static void SyncPlayerPads()
        {
            for (int i = 0; i < Gamepad.MaxPads; i++)
            {
                sPadPrev[i] = sPadHeld[i];
                var s = ReadPad(i);
                if (!s.Connected)
                {
                    sPadHeld[i] = 0;
                    sPadLeftTrigger[i] = sPadRightTrigger[i] = false;
                    continue;
                }
                sPadLeftTrigger[i] = TriggerHysteresis(sPadLeftTrigger[i], s.LeftTrigger);
                sPadRightTrigger[i] = TriggerHysteresis(sPadRightTrigger[i], s.RightTrigger);
                uint bits = s.Buttons;
                if (sPadLeftTrigger[i]) bits |= LeftTriggerBit;
                if (sPadRightTrigger[i]) bits |= RightTriggerBit;
                sPadHeld[i] = bits;
            }
        }

        static bool TriggerHysteresis(bool held, float v) => held ? v >= 0.40f : v > 0.55f;

        static void ClearPlayerPads()
        {
            Array.Clear(sPadHeld);
            Array.Clear(sPadPrev);
            Array.Clear(sPadLeftTrigger);
            Array.Clear(sPadRightTrigger);
        }

        static bool ValidPlayer(int player) => (uint)player < Gamepad.MaxPads;

        internal static uint PadMaskFor(GamepadButton b) => PadBit(b);
        internal static uint PadHeldBits(int player) => ValidPlayer(player) ? sPadHeld[player] : 0u;

        static bool PadHeld(int player, GamepadButton b) => ValidPlayer(player) && (sPadHeld[player] & PadBit(b)) != 0;
        static bool PadDown(int player, GamepadButton b)
        {
            if (!ValidPlayer(player)) return false;
            uint m = PadBit(b);
            return (sPadHeld[player] & m) != 0 && (sPadPrev[player] & m) == 0;
        }
        static bool PadUp(int player, GamepadButton b)
        {
            if (!ValidPlayer(player)) return false;
            uint m = PadBit(b);
            return (sPadHeld[player] & m) == 0 && (sPadPrev[player] & m) != 0;
        }

        // ------------ Per-player gamepad ------------

        public static bool GetGamepadButton(GamepadButton button, int player) => PadHeld(player, button);
        public static bool GetGamepadButtonDown(GamepadButton button, int player) => PadDown(player, button);
        public static bool GetGamepadButtonUp(GamepadButton button, int player) => PadUp(player, button);

        /// <summary>Deadzoned analog from pad <paramref name="player"/> only (0 when disconnected).</summary>
        public static float GetGamepadAxis(GamepadAxis axis, int player)
        {
            if (!ValidPlayer(player)) return 0f;
            var s = ReadPad(player);
            return s.Connected ? ApplyDeadzone(Gamepad.AxisValue(in s, axis), axis) : 0f;
        }

        // ------------ Per-player actions ------------

        public static bool GetAction(string name, int player)
        {
            if (!TryGetLiveAction(name, out _, out var keys, out var mouse, out var pad)) return false;
            if (player == KeyboardMousePlayer)
            {
                for (int i = 0; i < keys.Count; i++) if (sHeldKeys.Contains(keys[i])) return true;
                for (int i = 0; i < mouse.Count; i++) if (sHeldMouse.Contains(mouse[i])) return true;
            }
            for (int i = 0; i < pad.Count; i++) if (PadHeld(player, pad[i])) return true;
            return false;
        }

        public static bool GetActionDown(string name, int player)
        {
            if (!TryGetLiveAction(name, out _, out var keys, out var mouse, out var pad)) return false;
            if (player == KeyboardMousePlayer)
            {
                for (int i = 0; i < keys.Count; i++) if (sDownKeys.Contains(keys[i])) return true;
                for (int i = 0; i < mouse.Count; i++) if (sDownMouse.Contains(mouse[i])) return true;
            }
            for (int i = 0; i < pad.Count; i++) if (PadDown(player, pad[i])) return true;
            return false;
        }

        public static bool GetActionUp(string name, int player)
        {
            if (!TryGetLiveAction(name, out _, out var keys, out var mouse, out var pad)) return false;
            if (player == KeyboardMousePlayer)
            {
                for (int i = 0; i < keys.Count; i++) if (sUpKeys.Contains(keys[i])) return true;
                for (int i = 0; i < mouse.Count; i++) if (sUpMouse.Contains(mouse[i])) return true;
            }
            for (int i = 0; i < pad.Count; i++) if (PadUp(player, pad[i])) return true;
            return false;
        }

        // ------------ Per-player axes ------------

        /// <summary>Smoothed axis for one player: their pad, plus keyboard/mouse when they are <see cref="KeyboardMousePlayer"/>.</summary>
        public static float GetAxis(string name, int player)
        {
            if (!ValidPlayer(player) || !sAxes.TryGetValue(name, out var a) || !IsMapLive(a.Map)) return 0f;
            if (a.IsMouseX || a.IsMouseY) return ReadMouseAxisForPlayer(a, player, MouseSensitivity, GamepadLookSensitivity);
            EnsurePlayerAxesUpdated();
            return a.PlayerValues[player];
        }

        public static float GetAxisRaw(string name, int player)
        {
            if (!ValidPlayer(player) || !sAxes.TryGetValue(name, out var a) || !IsMapLive(a.Map)) return 0f;
            if (a.IsMouseX || a.IsMouseY) return ReadMouseAxisForPlayer(a, player, 1f, 1f);
            return ComputeAxisTarget(a, player);
        }

        static float ReadMouseAxisForPlayer(AxisBinding a, int player, float mouseScale, float padScale)
        {
            if (!WorldInputEnabled) return 0f;
            float v = ReadAnalog(a, player) * padScale;
            if (player == KeyboardMousePlayer)
                v += (a.IsMouseX ? sMouseDX : sMouseDY) * mouseScale;
            return v;
        }

        static void EnsurePlayerAxesUpdated()
        {
            if (sPlayerAxesUpdatedInFrame == sFrameId) return;
            sPlayerAxesUpdatedInFrame = sFrameId;
            float dt = sDt <= 0f ? (1f / 60f) : sDt;
            foreach (var kv in sAxes)
            {
                var a = kv.Value;
                if (a.IsMouseX || a.IsMouseY) continue;
                for (int p = 0; p < Gamepad.MaxPads; p++)
                    SmoothAxis(ref a.PlayerValues[p], a, ReadAnalog(a, p), ComputeAxisTarget(a, p), dt);
            }
        }

        static float ComputeAxisTarget(AxisBinding a, int player)
        {
            ResolveAxisLists(a, out var posKeys, out var negKeys, out var posPad, out var negPad);
            int pos = 0, neg = 0;
            if (player == KeyboardMousePlayer)
            {
                for (int i = 0; i < posKeys.Count; i++) if (sHeldKeys.Contains(posKeys[i])) pos = 1;
                for (int i = 0; i < negKeys.Count; i++) if (sHeldKeys.Contains(negKeys[i])) neg = 1;
            }
            for (int i = 0; i < posPad.Count; i++) if (PadHeld(player, posPad[i])) pos = 1;
            for (int i = 0; i < negPad.Count; i++) if (PadHeld(player, negPad[i])) neg = 1;
            float v = pos - neg + ReadAnalog(a, player);
            return Math.Clamp(v, -1f, 1f);
        }

        static float ReadAnalog(AxisBinding a, int player)
        {
            if (a.AnalogAxis == GamepadAxis.None) return 0f;
            float v = GetGamepadAxis(a.AnalogAxis, player);
            return a.InvertAnalog ? -v : v;
        }
    }
}

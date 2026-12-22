#nullable enable
using System;
using System.Runtime.InteropServices;

namespace Game_Engine.Core.Input
{
    /// <summary>Xbox-layout digital controls (including analog triggers past a threshold).</summary>
    public enum GamepadButton
    {
        None = 0,
        A,
        B,
        X,
        Y,
        LeftShoulder,
        RightShoulder,
        LeftStick,
        RightStick,
        Start,
        Back,
        DPadUp,
        DPadDown,
        DPadLeft,
        DPadRight,
        LeftTrigger,
        RightTrigger
    }

    /// <summary>Analog stick and trigger axes. Stick range is −1…1; triggers are 0…1.</summary>
    public enum GamepadAxis
    {
        None = 0,
        LeftStickX,
        LeftStickY,
        RightStickX,
        RightStickY,
        LeftTrigger,
        RightTrigger
    }

    /// <summary>Live snapshot of one XInput-compatible pad.</summary>
    public struct GamepadState
    {
        public bool Connected;
        public ushort Buttons;
        public float LeftStickX;
        public float LeftStickY;
        public float RightStickX;
        public float RightStickY;
        public float LeftTrigger;
        public float RightTrigger;
    }

    /// <summary>
    /// Windows XInput poller (Xbox 360/One/Series pads and compatible).
    /// Non-Windows platforms report no devices until a later backend is added.
    /// </summary>
    public static class Gamepad
    {
        public const int MaxPads = 4;

        public static int ConnectedCount { get; private set; }

        /// <summary>Number of connected pads (same as <see cref="ConnectedCount"/>).</summary>
        public static int Count => ConnectedCount;

        static readonly GamepadState[] s_pads = new GamepadState[MaxPads];
        static bool s_leftTriggerHeld, s_rightTriggerHeld;
        static bool s_xinputUnavailable;

        public static GamepadState GetState(int index)
        {
            if ((uint)index >= MaxPads) return default;
            return s_pads[index];
        }

        /// <summary>Snapshot of pad <paramref name="index"/> (0–3) for per-player input. Disconnected slots return default.</summary>
        public static GamepadState Get(int index) => GetState(index);

        public static bool IsConnected(int index) => (uint)index < MaxPads && s_pads[index].Connected;

        /// <summary>Merged analog from the first connected pad (0 if none).</summary>
        public static float GetAxisRaw(GamepadAxis axis)
        {
            for (int i = 0; i < MaxPads; i++)
            {
                if (!s_pads[i].Connected) continue;
                return AxisValue(in s_pads[i], axis);
            }
            return 0f;
        }

        public static float AxisValue(in GamepadState s, GamepadAxis axis) => axis switch
        {
            GamepadAxis.LeftStickX => s.LeftStickX,
            GamepadAxis.LeftStickY => s.LeftStickY,
            GamepadAxis.RightStickX => s.RightStickX,
            GamepadAxis.RightStickY => s.RightStickY,
            GamepadAxis.LeftTrigger => s.LeftTrigger,
            GamepadAxis.RightTrigger => s.RightTrigger,
            _ => 0f
        };

        /// <summary>Replace pad snapshots (used by the SDL backend).</summary>
        public static void OverwriteStates(ReadOnlySpan<GamepadState> states)
        {
            ConnectedCount = 0;
            Array.Clear(s_pads, 0, s_pads.Length);
            int n = Math.Min(MaxPads, states.Length);
            for (int i = 0; i < n; i++)
            {
                s_pads[i] = states[i];
                if (states[i].Connected) ConnectedCount++;
            }
        }

        /// <summary>Refresh <see cref="s_pads"/>. Returns how many pads are connected.</summary>
        public static int PollHardware()
        {
            ConnectedCount = 0;
            if (s_xinputUnavailable || !OperatingSystem.IsWindows())
            {
                Array.Clear(s_pads, 0, s_pads.Length);
                return 0;
            }

            for (int i = 0; i < MaxPads; i++)
            {
                if (!XInput.TryGetState(i, out var native))
                {
                    if (i == 0 && XInput.LibraryMissing)
                    {
                        s_xinputUnavailable = true;
                        Array.Clear(s_pads, 0, s_pads.Length);
                        return 0;
                    }
                    s_pads[i] = default;
                    continue;
                }

                s_pads[i] = new GamepadState
                {
                    Connected = true,
                    Buttons = native.Gamepad.wButtons,
                    LeftStickX = Stick(native.Gamepad.sThumbLX),
                    LeftStickY = Stick(native.Gamepad.sThumbLY),
                    RightStickX = Stick(native.Gamepad.sThumbRX),
                    RightStickY = Stick(native.Gamepad.sThumbRY),
                    LeftTrigger = native.Gamepad.bLeftTrigger / 255f,
                    RightTrigger = native.Gamepad.bRightTrigger / 255f
                };
                ConnectedCount++;
            }

            return ConnectedCount;
        }

        /// <summary>OR of face/bumper/dpad bits across all connected pads.</summary>
        public static ushort MergedButtons()
        {
            ushort bits = 0;
            for (int i = 0; i < MaxPads; i++)
                if (s_pads[i].Connected) bits |= s_pads[i].Buttons;
            return bits;
        }

        public static bool DigitalTriggerHeld(bool left, float downThreshold = 0.55f, float upThreshold = 0.40f)
        {
            float v = 0f;
            for (int i = 0; i < MaxPads; i++)
            {
                if (!s_pads[i].Connected) continue;
                float t = left ? s_pads[i].LeftTrigger : s_pads[i].RightTrigger;
                if (t > v) v = t;
            }

            ref bool held = ref left ? ref s_leftTriggerHeld : ref s_rightTriggerHeld;
            if (held)
            {
                if (v < upThreshold) held = false;
            }
            else if (v > downThreshold)
                held = true;
            return held;
        }

        static float Stick(short raw)
        {
            float v = raw < 0 ? raw / 32768f : raw / 32767f;
            return Math.Clamp(v, -1f, 1f);
        }

        public static bool ButtonBit(ushort bits, GamepadButton button) => (bits & ButtonMask(button)) != 0;

        /// <summary>XInput bit for a digital button (0 for triggers and <see cref="GamepadButton.None"/>).</summary>
        public static ushort ButtonMask(GamepadButton button) => button switch
        {
            GamepadButton.DPadUp => 0x0001,
            GamepadButton.DPadDown => 0x0002,
            GamepadButton.DPadLeft => 0x0004,
            GamepadButton.DPadRight => 0x0008,
            GamepadButton.Start => 0x0010,
            GamepadButton.Back => 0x0020,
            GamepadButton.LeftStick => 0x0040,
            GamepadButton.RightStick => 0x0080,
            GamepadButton.LeftShoulder => 0x0100,
            GamepadButton.RightShoulder => 0x0200,
            GamepadButton.A => 0x1000,
            GamepadButton.B => 0x2000,
            GamepadButton.X => 0x4000,
            GamepadButton.Y => 0x8000,
            _ => 0
        };
    }

    static class XInput
    {
        public static bool LibraryMissing { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        public struct GamepadNative
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StateNative
        {
            public uint dwPacketNumber;
            public GamepadNative Gamepad;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct VibrationNative
        {
            public ushort wLeftMotorSpeed;
            public ushort wRightMotorSpeed;
        }

        const uint ErrorDeviceNotConnected = 1167;

        static readonly string[] s_dlls = { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" };
        static int s_dllIndex;

        public static bool TryGetState(int userIndex, out StateNative state)
        {
            state = default;
            if (LibraryMissing) return false;

            for (int attempt = 0; attempt < s_dlls.Length; attempt++)
            {
                try
                {
                    uint err = s_dllIndex switch
                    {
                        1 => Native13.XInputGetState(userIndex, out state),
                        2 => Native91.XInputGetState(userIndex, out state),
                        _ => Native14.XInputGetState(userIndex, out state)
                    };
                    if (err == 0) return true;
                    if (err == ErrorDeviceNotConnected) { state = default; return false; }
                    return false;
                }
                catch (DllNotFoundException)
                {
                    s_dllIndex++;
                    if (s_dllIndex >= s_dlls.Length)
                    {
                        LibraryMissing = true;
                        return false;
                    }
                }
                catch (EntryPointNotFoundException)
                {
                    s_dllIndex++;
                    if (s_dllIndex >= s_dlls.Length)
                    {
                        LibraryMissing = true;
                        return false;
                    }
                }
            }

            LibraryMissing = true;
            return false;
        }

        public static bool TrySetVibration(int userIndex, float left, float right)
        {
            if (LibraryMissing) return false;
            var vib = new VibrationNative
            {
                wLeftMotorSpeed = (ushort)Math.Clamp((int)(left * 65535f), 0, 65535),
                wRightMotorSpeed = (ushort)Math.Clamp((int)(right * 65535f), 0, 65535)
            };
            try
            {
                uint err = s_dllIndex switch
                {
                    1 => Native13.XInputSetState(userIndex, ref vib),
                    2 => Native91.XInputSetState(userIndex, ref vib),
                    _ => Native14.XInputSetState(userIndex, ref vib)
                };
                return err == 0;
            }
            catch
            {
                return false;
            }
        }

        static class Native14
        {
            [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
            public static extern uint XInputGetState(int dwUserIndex, out StateNative pState);
            [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
            public static extern uint XInputSetState(int dwUserIndex, ref VibrationNative pVibration);
        }

        static class Native13
        {
            [DllImport("xinput1_3.dll", EntryPoint = "XInputGetState")]
            public static extern uint XInputGetState(int dwUserIndex, out StateNative pState);
            [DllImport("xinput1_3.dll", EntryPoint = "XInputSetState")]
            public static extern uint XInputSetState(int dwUserIndex, ref VibrationNative pVibration);
        }

        static class Native91
        {
            [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
            public static extern uint XInputGetState(int dwUserIndex, out StateNative pState);
            [DllImport("xinput9_1_0.dll", EntryPoint = "XInputSetState")]
            public static extern uint XInputSetState(int dwUserIndex, ref VibrationNative pVibration);
        }
    }
}

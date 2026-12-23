#nullable enable
using Game_Engine.Core.Input;

namespace Game_Engine.NativeHost;

/// <summary>GLFW key codes (glfw3.h, stable across GLFW 3.x) to engine <see cref="KeyCode"/>.</summary>
public static class GlfwKeyMap
{
    public static KeyCode FromGlfw(int key)
    {
        if (key >= 65 && key <= 90) return (KeyCode)((int)KeyCode.A + (key - 65));          // GLFW_KEY_A..Z
        if (key >= 48 && key <= 57) return (KeyCode)((int)KeyCode.D0 + (key - 48));         // GLFW_KEY_0..9
        if (key >= 290 && key <= 313) return (KeyCode)((int)KeyCode.F1 + (key - 290));      // GLFW_KEY_F1..F24
        if (key >= 320 && key <= 329) return (KeyCode)((int)KeyCode.NumPad0 + (key - 320)); // GLFW_KEY_KP_0..9
        return key switch
        {
            32 => KeyCode.Space,
            39 => KeyCode.OemQuotes,
            44 => KeyCode.OemComma,
            45 => KeyCode.OemMinus,
            46 => KeyCode.OemPeriod,
            47 => KeyCode.OemQuestion,
            59 => KeyCode.OemSemicolon,
            61 => KeyCode.OemPlus,
            91 => KeyCode.OemOpenBrackets,
            92 => KeyCode.OemPipe,
            93 => KeyCode.OemCloseBrackets,
            96 => KeyCode.OemTilde,
            161 => KeyCode.OemBackslash, // GLFW_KEY_WORLD_1 (ISO < >)
            256 => KeyCode.Escape,
            257 => KeyCode.Enter,
            258 => KeyCode.Tab,
            259 => KeyCode.Backspace,
            260 => KeyCode.Insert,
            261 => KeyCode.Delete,
            262 => KeyCode.RightArrow,
            263 => KeyCode.LeftArrow,
            264 => KeyCode.DownArrow,
            265 => KeyCode.UpArrow,
            266 => KeyCode.PageUp,
            267 => KeyCode.PageDown,
            268 => KeyCode.Home,
            269 => KeyCode.End,
            280 => KeyCode.CapsLock,
            281 => KeyCode.ScrollLock,
            282 => KeyCode.NumLock,
            283 => KeyCode.PrintScreen,
            284 => KeyCode.Pause,
            330 => KeyCode.Decimal,
            331 => KeyCode.Divide,
            332 => KeyCode.Multiply,
            333 => KeyCode.Subtract,
            334 => KeyCode.Add,
            335 => KeyCode.Enter,
            340 => KeyCode.LeftShift,
            341 => KeyCode.LeftCtrl,
            342 => KeyCode.LeftAlt,
            343 => KeyCode.LeftWindows,
            344 => KeyCode.RightShift,
            345 => KeyCode.RightCtrl,
            346 => KeyCode.RightAlt,
            347 => KeyCode.RightWindows,
            348 => KeyCode.Apps,
            _ => KeyCode.None,
        };
    }
}

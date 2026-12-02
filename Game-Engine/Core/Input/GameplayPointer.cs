#nullable enable
using System;

namespace Game_Engine.Core.Input
{
    /// <summary>
    /// Host bridge for free-form pointer visibility. Desktop Avalonia ignores this;
    /// Xbox UWP registers a handler that toggles <c>RequiresPointerMode</c> / cursor so
    /// gameplay uses a fixed crosshair instead of the stick-driven mouse cursor.
    /// </summary>
    public static class GameplayPointer
    {
        /// <summary>True = show free stick/mouse pointer (menus). False = hide for aim/gameplay.</summary>
        public static Action<bool>? SetFreePointerVisible;

        static int s_gameplayHold;

        public static void RequestGameplayAim()
        {
            s_gameplayHold++;
            if (s_gameplayHold == 1)
                SetFreePointerVisible?.Invoke(false);
        }

        public static void RequestMenuPointer()
        {
            if (s_gameplayHold > 0)
                s_gameplayHold--;
            if (s_gameplayHold == 0)
                SetFreePointerVisible?.Invoke(true);
        }

        /// <summary>Force menu pointer regardless of hold count (scene unload / host reset).</summary>
        public static void ResetToMenuPointer()
        {
            s_gameplayHold = 0;
            SetFreePointerVisible?.Invoke(true);
        }
    }
}

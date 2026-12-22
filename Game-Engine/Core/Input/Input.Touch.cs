#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Input
{
    public enum TouchPhase { Began, Moved, Stationary, Ended, Canceled }

    /// <summary>
    /// One finger on a touch screen for the current frame.
    /// <see cref="Position"/> uses the same space as <see cref="Input.MousePosition"/> (viewport pixels, Y down).
    /// </summary>
    public readonly struct Touch
    {
        public readonly int FingerId;
        public readonly SN.Vector2 Position;
        /// <summary>Movement since the previous frame.</summary>
        public readonly SN.Vector2 DeltaPosition;
        public readonly TouchPhase Phase;
        /// <summary>1 for a single tap, 2 for a double tap, … (counted on <see cref="TouchPhase.Began"/>).</summary>
        public readonly int TapCount;

        public Touch(int fingerId, SN.Vector2 position, SN.Vector2 deltaPosition, TouchPhase phase, int tapCount)
        {
            FingerId = fingerId;
            Position = position;
            DeltaPosition = deltaPosition;
            Phase = phase;
            TapCount = tapCount;
        }
    }

    public static partial class Input
    {
        /// <summary>
        /// When true (default) the first finger down also acts as the mouse: left button, position and delta.
        /// UI and scripts that only read the mouse then work on touch screens.
        /// </summary>
        public static bool SimulateMouseWithTouches { get; set; } = true;

        /// <summary>Seconds between taps that still count toward <see cref="Touch.TapCount"/>.</summary>
        public static float MultiTapTime { get; set; } = 0.3f;

        /// <summary>Max distance in pixels between taps that still count toward <see cref="Touch.TapCount"/>.</summary>
        public static float MultiTapRadius { get; set; } = 40f;

        struct TouchState
        {
            public int Id;
            public SN.Vector2 Position;
            public SN.Vector2 Delta;
            public TouchPhase Phase;
            public int Taps;
        }

        readonly struct PendingTouch
        {
            public readonly int Id;
            public readonly SN.Vector2 Position;
            public readonly TouchPhase Phase;
            public PendingTouch(int id, SN.Vector2 pos, TouchPhase phase) { Id = id; Position = pos; Phase = phase; }
        }

        static readonly List<TouchState> sTouches = new(10);
        static readonly List<PendingTouch> sPendingTouches = new(16);
        static readonly List<PendingTouch> sDeferredTouches = new(4);
        static int sPrimaryTouchId = -1;
        static bool sTouchSeen;
        static float sTouchClock;
        static float sLastTapTime = -10f;
        static SN.Vector2 sLastTapPos;
        static int sLastTapCount;

        /// <summary>Fingers on the screen this frame (including ones that ended this frame).</summary>
        public static int TouchCount => sTouches.Count;

        /// <summary>Unity-style alias for <see cref="TouchCount"/>.</summary>
        public static int touchCount => sTouches.Count;

        /// <summary>True once the host has reported any touch.</summary>
        public static bool TouchSupported => sTouchSeen;

        public static Touch GetTouch(int index)
        {
            if ((uint)index >= (uint)sTouches.Count)
                throw new ArgumentOutOfRangeException(nameof(index), $"Touch index {index} is out of range (touchCount = {sTouches.Count}).");
            var t = sTouches[index];
            return new Touch(t.Id, t.Position, t.Delta, t.Phase, t.Taps);
        }

        /// <summary>
        /// Queue a touch event from the host. <paramref name="x"/>/<paramref name="y"/> are in the
        /// <see cref="MousePosition"/> space. Events apply on the next <see cref="NewFrame"/>.
        /// Only <see cref="TouchPhase.Began"/>, <see cref="TouchPhase.Moved"/>, <see cref="TouchPhase.Ended"/> and
        /// <see cref="TouchPhase.Canceled"/> are meaningful; <see cref="TouchPhase.Stationary"/> is derived.
        /// </summary>
        public static void FeedTouch(int fingerId, float x, float y, TouchPhase phase)
        {
            sTouchSeen = true;
            sPendingTouches.Add(new PendingTouch(fingerId, new SN.Vector2(x, y), phase));
        }

        static void ClearTouches()
        {
            if (sPrimaryTouchId >= 0 && SimulateMouseWithTouches)
                sHeldMouse.Remove(MouseButton.Left);
            sTouches.Clear();
            sPendingTouches.Clear();
            sDeferredTouches.Clear();
            sPrimaryTouchId = -1;
            sLastTapTime = float.NegativeInfinity;
            sLastTapCount = 0;
        }

        static int FindTouch(int id)
        {
            for (int i = 0; i < sTouches.Count; i++)
                if (sTouches[i].Id == id) return i;
            return -1;
        }

        /// <summary>Advance touch phases for the new frame. Called from <see cref="NewFrame"/> after edges are cleared.</summary>
        static void ApplyPendingTouches(float dt)
        {
            sTouchClock += Math.Max(0f, dt);
            if (sTouches.Count == 0 && sPendingTouches.Count == 0 && sDeferredTouches.Count == 0) return;

            for (int i = sTouches.Count - 1; i >= 0; i--)
            {
                var t = sTouches[i];
                if (t.Phase == TouchPhase.Ended || t.Phase == TouchPhase.Canceled)
                {
                    sTouches.RemoveAt(i);
                    continue;
                }
                t.Phase = TouchPhase.Stationary;
                t.Delta = SN.Vector2.Zero;
                sTouches[i] = t;
            }

            // Ends that arrived in the same frame as their Began are replayed one frame later
            // so scripts and the UI still see the press.
            if (sDeferredTouches.Count > 0)
            {
                sPendingTouches.InsertRange(0, sDeferredTouches);
                sDeferredTouches.Clear();
            }

            for (int e = 0; e < sPendingTouches.Count; e++)
                ApplyTouchEvent(sPendingTouches[e]);
            sPendingTouches.Clear();
        }

        static void ApplyTouchEvent(in PendingTouch ev)
        {
            int idx = FindTouch(ev.Id);
            if (idx >= 0 && (sTouches[idx].Phase == TouchPhase.Ended || sTouches[idx].Phase == TouchPhase.Canceled))
            {
                // Hosts reuse finger ids; a new press on an id that ended this frame starts next frame.
                sDeferredTouches.Add(ev);
                return;
            }
            switch (ev.Phase)
            {
                case TouchPhase.Began:
                    if (idx >= 0)
                    {
                        MoveTouch(idx, ev.Position);
                        return;
                    }
                    BeginTouch(ev.Id, ev.Position);
                    return;

                case TouchPhase.Moved:
                case TouchPhase.Stationary:
                    if (idx < 0) BeginTouch(ev.Id, ev.Position);
                    else MoveTouch(idx, ev.Position);
                    return;

                case TouchPhase.Ended:
                case TouchPhase.Canceled:
                    if (idx < 0) return;
                    if (sTouches[idx].Phase == TouchPhase.Began)
                    {
                        sDeferredTouches.Add(ev);
                        return;
                    }
                    EndTouch(idx, ev.Position, ev.Phase);
                    return;
            }
        }

        static void BeginTouch(int id, SN.Vector2 pos)
        {
            int taps = 1;
            if (sTouchClock - sLastTapTime <= MultiTapTime && SN.Vector2.Distance(pos, sLastTapPos) <= MultiTapRadius)
                taps = sLastTapCount + 1;
            sTouches.Add(new TouchState { Id = id, Position = pos, Delta = SN.Vector2.Zero, Phase = TouchPhase.Began, Taps = taps });

            if (SimulateMouseWithTouches && sPrimaryTouchId < 0)
            {
                sPrimaryTouchId = id;
                FeedMousePosition(pos.X, pos.Y);
                FeedMouseButtonDown(MouseButton.Left);
            }
        }

        static void MoveTouch(int idx, SN.Vector2 pos)
        {
            var t = sTouches[idx];
            var d = pos - t.Position;
            t.Delta += d;
            t.Position = pos;
            if (t.Phase != TouchPhase.Began && d != SN.Vector2.Zero) t.Phase = TouchPhase.Moved;
            sTouches[idx] = t;

            if (SimulateMouseWithTouches && t.Id == sPrimaryTouchId)
            {
                FeedMousePosition(pos.X, pos.Y);
                FeedMouseDelta(d.X, d.Y);
            }
        }

        static void EndTouch(int idx, SN.Vector2 pos, TouchPhase phase)
        {
            var t = sTouches[idx];
            var d = pos - t.Position;
            t.Delta += d;
            t.Position = pos;
            t.Phase = phase;
            sTouches[idx] = t;

            if (phase == TouchPhase.Ended)
            {
                sLastTapTime = sTouchClock;
                sLastTapPos = pos;
                sLastTapCount = t.Taps;
            }

            if (t.Id == sPrimaryTouchId)
            {
                sPrimaryTouchId = -1;
                if (SimulateMouseWithTouches)
                {
                    FeedMousePosition(pos.X, pos.Y);
                    if (d != SN.Vector2.Zero) FeedMouseDelta(d.X, d.Y);
                    FeedMouseButtonUp(MouseButton.Left);
                }
            }
        }
    }
}

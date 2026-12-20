#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Avalonia.Media;

namespace Game_Engine.Core
{
    /// <summary>
    /// Built-in loading overlay used for player startup and <see cref="SceneManager.LoadSceneAsync"/>.
    /// Spawns a runtime Screen Space Overlay canvas that is not saved with the scene.
    /// </summary>
    public static class LoadingScreen
    {
        public const string RootName = "__LoadingScreen";

        static GameObject? s_root;
        static UIText? s_label;
        static UIProgressBar? s_bar;
        static AsyncSceneLoadOperation? s_op;
        static string s_message = "Loading…";
        static bool s_visible;
        static float s_manualProgress;
        static bool s_manual;
        static int s_startupFrames;

        public static bool IsVisible => s_visible;

        public static void Show(string? message = null, float progress = 0f)
        {
            s_message = string.IsNullOrWhiteSpace(message) ? "Loading…" : message!;
            s_manual = true;
            s_manualProgress = Math.Clamp(progress, 0f, 1f);
            s_op = null;
            s_visible = true;
            s_startupFrames = progress >= 0.999f ? 24 : 0;
            EnsureCanvas();
            ApplyVisuals();
        }

        public static void Track(AsyncSceneLoadOperation op, string? message = null)
        {
            if (op == null) return;
            s_op = op;
            s_manual = false;
            s_message = string.IsNullOrWhiteSpace(message)
                ? $"Loading {op.SceneName}…"
                : message!;
            s_visible = true;
            EnsureCanvas();
            ApplyVisuals();
        }

        public static void Hide()
        {
            s_visible = false;
            s_op = null;
            s_manual = false;
            DestroyCanvas();
        }

        /// <summary>Advance tracked async loads and hide when complete. Call once per play frame.</summary>
        public static void Tick()
        {
            if (!s_visible) return;
            EnsureCanvas();
            if (s_op != null)
            {
                if (s_op.IsDone)
                {
                    Hide();
                    return;
                }
            }
            else if (s_manual && s_startupFrames > 0)
            {
                s_startupFrames--;
                if (s_startupFrames <= 0)
                {
                    Hide();
                    return;
                }
            }
            ApplyVisuals();
        }

        static void EnsureCanvas()
        {
            if (s_root != null && s_root.Enabled && SceneService.Root.Contains(s_root))
                return;

            DestroyCanvas();

            var root = new GameObject(RootName) { IsRuntimeGenerated = true, HideInHierarchy = true };
            root.AddBehavior(new RectTransform
            {
                AnchorMinX = 0, AnchorMinY = 0, AnchorMaxX = 1, AnchorMaxY = 1,
                SizeDeltaX = 0, SizeDeltaY = 0
            });
            root.AddBehavior(new Canvas
            {
                RenderMode = CanvasRenderMode.ScreenSpaceOverlay,
                SortOrder = 10000,
                ScaleMode = CanvasScaleMode.ScaleWithScreenSize
            });

            var dim = new GameObject("Dim") { IsRuntimeGenerated = true, HideInHierarchy = true };
            root.AddChild(dim);
            dim.AddBehavior(new RectTransform
            {
                AnchorMinX = 0, AnchorMinY = 0, AnchorMaxX = 1, AnchorMaxY = 1,
                SizeDeltaX = 0, SizeDeltaY = 0
            });
            dim.AddBehavior(new UIPanel { Color = Color.FromArgb(220, 8, 10, 16) });

            var labelGo = new GameObject("Label") { IsRuntimeGenerated = true, HideInHierarchy = true };
            root.AddChild(labelGo);
            labelGo.AddBehavior(new RectTransform
            {
                AnchorMinX = 0.5f, AnchorMinY = 0.5f, AnchorMaxX = 0.5f, AnchorMaxY = 0.5f,
                PivotX = 0.5f, PivotY = 0.5f,
                AnchoredPositionY = 28,
                SizeDeltaX = 640, SizeDeltaY = 48
            });
            s_label = new UIText
            {
                Text = s_message,
                FontSize = 28,
                Alignment = TextAnchor.Center,
                Color = Colors.White
            };
            labelGo.AddBehavior(s_label);

            var barGo = new GameObject("Bar") { IsRuntimeGenerated = true, HideInHierarchy = true };
            root.AddChild(barGo);
            barGo.AddBehavior(new RectTransform
            {
                AnchorMinX = 0.5f, AnchorMinY = 0.5f, AnchorMaxX = 0.5f, AnchorMaxY = 0.5f,
                PivotX = 0.5f, PivotY = 0.5f,
                AnchoredPositionY = -20,
                SizeDeltaX = 420, SizeDeltaY = 18
            });
            s_bar = new UIProgressBar { MinValue = 0, MaxValue = 1, Value = 0 };
            barGo.AddBehavior(s_bar);

            SceneService.Add(root);
            s_root = root;
        }

        static void ApplyVisuals()
        {
            float p = s_manual ? s_manualProgress : (s_op?.Progress ?? 0f);
            if (s_label != null)
                s_label.Text = $"{s_message}  {(int)(p * 100f)}%";
            if (s_bar != null)
                s_bar.Value = p;
        }

        static void DestroyCanvas()
        {
            if (s_root != null)
            {
                try { SceneService.Destroy(s_root); } catch { }
            }
            s_root = null;
            s_label = null;
            s_bar = null;
        }
    }
}

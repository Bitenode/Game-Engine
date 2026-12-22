#nullable enable
using System;
using System.Threading.Tasks;
#if !XBOX_UWP
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
#endif

namespace Game_Engine.Core.Input
{
    /// <summary>
    /// Clipboard access for in-game UI (copy/cut/paste in <c>UIInputField</c>).
    /// Hosts may install their own handlers; otherwise the Avalonia main window clipboard is used,
    /// and with no UI at all (tests, headless) an in-process buffer stands in for the system clipboard.
    /// </summary>
    public static class ClipboardBridge
    {
        /// <summary>Host override for writing text. Replaces the default system clipboard write.</summary>
        public static Action<string>? SetTextHandler { get; set; }

        /// <summary>Host override for reading text synchronously.</summary>
        public static Func<string?>? GetTextHandler { get; set; }

        /// <summary>Host override for reading text asynchronously (used when <see cref="GetTextHandler"/> is null).</summary>
        public static Func<Task<string?>>? GetTextAsyncHandler { get; set; }

        /// <summary>When false only handlers and the in-process buffer are used.</summary>
        public static bool UseSystemClipboard { get; set; } = true;

        /// <summary>Last text copied through the bridge; read when no clipboard is available.</summary>
        public static string FallbackText { get; set; } = "";

        /// <summary>Copy <paramref name="text"/> to the clipboard.</summary>
        public static void SetText(string text)
        {
            text ??= "";
            FallbackText = text;
            if (SetTextHandler != null)
            {
                try { SetTextHandler(text); }
                catch (Exception ex) { Log.Warning($"[Clipboard] Set failed: {ex.Message}"); }
                return;
            }
            if (UseSystemClipboard) TrySetSystem(text);
        }

        /// <summary>
        /// Read clipboard text. <paramref name="onText"/> runs immediately when the text is available synchronously,
        /// otherwise later on the UI thread. Returns true when it already ran.
        /// </summary>
        public static bool GetText(Action<string?> onText)
        {
            if (GetTextHandler != null)
            {
                string? t;
                try { t = GetTextHandler(); }
                catch (Exception ex) { Log.Warning($"[Clipboard] Get failed: {ex.Message}"); t = FallbackText; }
                onText(t);
                return true;
            }

            Func<Task<string?>>? async = GetTextAsyncHandler;
            if (async == null && UseSystemClipboard) async = SystemGetter();
            if (async == null)
            {
                onText(FallbackText);
                return true;
            }

            Task<string?> task;
            try { task = async(); }
            catch (Exception ex)
            {
                Log.Warning($"[Clipboard] Get failed: {ex.Message}");
                onText(FallbackText);
                return true;
            }
            if (task.IsCompleted)
            {
                onText(task.Status == TaskStatus.RanToCompletion ? task.Result : FallbackText);
                return true;
            }
            var scheduler = System.Threading.SynchronizationContext.Current != null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : TaskScheduler.Default;
            task.ContinueWith(t => onText(t.Status == TaskStatus.RanToCompletion ? t.Result : FallbackText), scheduler);
            return false;
        }

        /// <summary>Clear handlers and the fallback buffer.</summary>
        public static void Reset()
        {
            SetTextHandler = null;
            GetTextHandler = null;
            GetTextAsyncHandler = null;
            UseSystemClipboard = true;
            FallbackText = "";
        }

#if !XBOX_UWP
        static IClipboard? FindClipboard()
        {
            try
            {
                return Avalonia.Application.Current?.ApplicationLifetime switch
                {
                    IClassicDesktopStyleApplicationLifetime { MainWindow: { } w } => w.Clipboard,
                    ISingleViewApplicationLifetime { MainView: { } v } => TopLevel.GetTopLevel(v)?.Clipboard,
                    _ => null
                };
            }
            catch
            {
                return null;
            }
        }

        static void TrySetSystem(string text)
        {
            if (Avalonia.Application.Current == null) return;
            async void Run()
            {
                try
                {
                    var cb = FindClipboard();
                    if (cb != null) await cb.SetTextAsync(text);
                }
                catch (Exception ex) { Log.Warning($"[Clipboard] Set failed: {ex.Message}"); }
            }
            if (Dispatcher.UIThread.CheckAccess()) Run();
            else Dispatcher.UIThread.Post(Run);
        }

        static Func<Task<string?>>? SystemGetter()
        {
            if (Avalonia.Application.Current == null) return null;
            return async () =>
            {
                if (!Dispatcher.UIThread.CheckAccess())
                    return await Dispatcher.UIThread.InvokeAsync(ReadOnUiThread);
                return await ReadOnUiThread();
            };
        }

        static async Task<string?> ReadOnUiThread()
        {
            var cb = FindClipboard();
            if (cb == null) return FallbackText;
            var text = await cb.TryGetTextAsync();
            return text ?? FallbackText;
        }
#else
        static void TrySetSystem(string text) { }
        static Func<Task<string?>>? SystemGetter() => null;
#endif
    }
}

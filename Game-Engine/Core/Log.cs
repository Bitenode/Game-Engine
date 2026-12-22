using System;
using System.Diagnostics;

namespace Game_Engine.Core
{
    public enum LogSeverity { Info, Warning, Error, Success, Debug }

    public sealed class LogItem
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public LogSeverity Severity { get; init; }
        public string Message { get; init; } = "";
        /// <summary>Call stack at the log call (warnings/errors) or the exception's trace.</summary>
        public string? StackTrace { get; init; }

        // Weak so the console history does not keep destroyed scene objects alive.
        internal WeakReference<GameObject>? ContextRef { get; init; }
        public GameObject? Context => ContextRef != null && ContextRef.TryGetTarget(out var go) ? go : null;
        public string? ContextName { get; init; }

        public override string ToString() => $"[{Timestamp:HH:mm:ss}] {Severity}: {Message}";
    }

    public static class Log
    {
        public static event EventHandler<LogItem>? Logged;

        public static void Info(string msg) => Write(LogSeverity.Info, msg);
        public static void Warning(string msg) => Write(LogSeverity.Warning, msg);
        public static void Error(string msg) => Write(LogSeverity.Error, msg);
        public static void Success(string msg) => Write(LogSeverity.Success, msg);
        public static void Debug(string msg) => Write(LogSeverity.Debug, msg);

        /// <summary>Log with a scene object the Console can select on double-click.</summary>
        public static void Info(string msg, GameObject? context) => Write(LogSeverity.Info, msg, context);
        public static void Warning(string msg, GameObject? context) => Write(LogSeverity.Warning, msg, context);
        public static void Error(string msg, GameObject? context) => Write(LogSeverity.Error, msg, context);

        public static void Error(Exception ex, string? context = null)
        {
            var msg = context is null ? ex.ToString() : $"{context}: {ex}";
            Write(LogSeverity.Error, msg, null, ex.StackTrace);
        }

        /// <summary>When true, mirrors log entries to <see cref="Debug.WriteLine(string)"/> in Debug builds (off by default to avoid debugger OutputDebugString stalls).</summary>
        public static bool WriteToDebugOutput { get; set; } = false;

        /// <summary>Record the call stack for warnings and errors (shown in the Console details pane).</summary>
        public static bool CaptureStackTraces { get; set; } = true;

        private static void Write(LogSeverity sev, string msg, GameObject? context = null, string? stackTrace = null)
        {
            if (stackTrace == null && CaptureStackTraces && sev is LogSeverity.Warning or LogSeverity.Error)
            {
                try { stackTrace = new StackTrace(2, false).ToString(); }
                catch { stackTrace = null; }
            }
            var item = new LogItem
            {
                Severity = sev,
                Message = msg,
                StackTrace = stackTrace,
                ContextRef = context != null ? new WeakReference<GameObject>(context) : null,
                ContextName = context?.Name,
            };
            if (WriteToDebugOutput)
                System.Diagnostics.Debug.WriteLine(item.ToString());
            Logged?.Invoke(null, item);
        }
    }
}

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Game_Engine.Core
{
    /// <summary>
    /// Thread-safe file logger that subscribes to <see cref="Log.Logged"/> and hooks
    /// <see cref="AppDomain.UnhandledException"/> and <see cref="TaskScheduler.UnobservedTaskException"/>
    /// so crashes and startup diagnostics are persisted to disk without stalling the render/main thread.
    /// Info/Warning lines may be dropped under a flood (and are counted); Error and Fatal lines never are:
    /// when the queue is full they are written synchronously and flushed to disk.
    /// </summary>
    public static class FileLogger
    {
        private readonly record struct Line(string Text, bool Severe);

        private static readonly object s_writerLock = new();
        private static readonly ConcurrentQueue<Line> s_queue = new();
        private static readonly AutoResetEvent s_signal = new(false);
        private static StreamWriter? s_writer;
        private static Thread? s_worker;
        private static volatile bool s_started;
        private static volatile bool s_stopping;
        private static long s_dropped;
        private static long s_droppedReported;
        private const int MaxRetainedLogFiles = 10;
        private const int MaxRetainedDumps = 3;
        internal const int MaxQueuedLines = 8192;

        /// <summary>Full path to the currently active log file, or null if not started.</summary>
        public static string? CurrentLogFilePath { get; private set; }

        /// <summary>Folder the log (and crash dumps) are written to, or null if not started.</summary>
        public static string? LogsDirectory { get; private set; }

        /// <summary>Lines discarded because the queue was full (never Error/Fatal).</summary>
        public static long DroppedLineCount => Interlocked.Read(ref s_dropped);

        /// <summary>Write a minidump next to the log when the process dies from an unhandled exception (Windows).</summary>
        public static bool WriteMiniDumpOnCrash { get; set; } = true;

        /// <summary>Raised on a terminating unhandled exception, after the log was flushed (hosts write recovery data here).</summary>
        public static event Action<Exception?>? FatalCrash;

        static string s_prefix = "engine";

        /// <summary>
        /// Initialize the file logger writing into <paramref name="logsDirectory"/>.
        /// Safe to call more than once; subsequent calls are no-ops.
        /// </summary>
        public static void Start(string logsDirectory, string filePrefix = "engine")
        {
            lock (s_writerLock)
            {
                if (s_started) return;
                s_started = true;
                s_stopping = false;
                s_prefix = filePrefix;

                try
                {
                    if (string.IsNullOrWhiteSpace(logsDirectory))
                        return;

                    Directory.CreateDirectory(logsDirectory);
                    PruneOldFiles(logsDirectory, $"{filePrefix}-*.log", MaxRetainedLogFiles);

                    string fileName = $"{filePrefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log";
                    string path = Path.Combine(logsDirectory, fileName);
                    var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 16384);
                    s_writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 16384)
                    {
                        AutoFlush = false
                    };
                    CurrentLogFilePath = path;
                    LogsDirectory = logsDirectory;

                    s_worker = new Thread(DrainLoop)
                    {
                        Name = "FileLogger",
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal
                    };
                    s_worker.Start();
                }
                catch
                {
                    s_writer = null;
                    CurrentLogFilePath = null;
                }
            }

            Log.Logged += OnLog;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            EnqueueRaw("Info", $"Log started ({filePrefix}, engine {ProjectService.EngineVersion}) at {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        }

        /// <summary>Synchronously drain buffered log entries and flush them through to disk.</summary>
        public static void Flush()
        {
            DrainAndFlushSync(toDisk: true);
        }

        /// <summary>Flush and close the log file and detach event handlers.</summary>
        public static void Shutdown()
        {
            Log.Logged -= OnLog;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

            s_stopping = true;
            s_signal.Set();
            try { s_worker?.Join(500); } catch { }

            ReportDroppedLines();
            lock (s_writerLock)
            {
                try
                {
                    DrainQueueLocked();
                    FlushLocked(toDisk: true);
                    s_writer?.Dispose();
                }
                catch { }
                finally
                {
                    s_writer = null;
                    s_worker = null;
                    s_started = false;
                }
            }
        }

        /// <summary>Write an exception (with stack) as Fatal and flush to disk before returning.</summary>
        public static void WriteFatal(string context, Exception? ex)
        {
            EnqueueRaw("Fatal", $"{context}: {ex?.ToString() ?? "(no exception object)"}");
            DrainAndFlushSync(toDisk: true);
        }

        private static void OnLog(object? sender, LogItem item)
        {
            EnqueueRaw(item.Severity.ToString(), item.Message);
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            string detail = e.ExceptionObject?.ToString() ?? "Unknown unhandled exception";
            EnqueueRaw("Fatal", $"UnhandledException (IsTerminating={e.IsTerminating}): {detail}");
            DrainAndFlushSync(toDisk: true);
            if (!e.IsTerminating) return;

            try { FatalCrash?.Invoke(ex); }
            catch (Exception hookEx) { EnqueueRaw("Error", "Crash handler failed: " + hookEx); }
            if (WriteMiniDumpOnCrash)
            {
                var dump = TryWriteMiniDump("crash");
                EnqueueRaw("Fatal", dump != null ? $"Minidump written: {dump}" : "No minidump written.");
            }
            ReportDroppedLines();
            DrainAndFlushSync(toDisk: true);
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            string detail = e.Exception?.ToString() ?? "Unknown unobserved task exception";
            EnqueueRaw("Error", $"UnobservedTaskException: {detail}");
            DrainAndFlushSync(toDisk: true);
        }

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            ReportDroppedLines();
            DrainAndFlushSync(toDisk: true);
        }

        private static bool IsSevere(string severity)
            => severity is "Error" or "Fatal";

        private static void EnqueueRaw(string severity, string message)
        {
            if (s_writer == null) return;
            bool severe = IsSevere(severity);
            var text = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}] {severity}: {message}";
            if (s_queue.Count >= MaxQueuedLines)
            {
                if (!severe)
                {
                    Interlocked.Increment(ref s_dropped);
                    return;
                }
                // Queue is saturated: write this line (and everything ahead of it) right now.
                lock (s_writerLock)
                {
                    if (s_writer == null) return;
                    try
                    {
                        DrainQueueLocked();
                        s_writer.WriteLine(text);
                        FlushLocked(toDisk: true);
                    }
                    catch { }
                }
                return;
            }
            s_queue.Enqueue(new Line(text, severe));
            s_signal.Set();
        }

        private static void ReportDroppedLines()
        {
            long dropped = Interlocked.Read(ref s_dropped);
            long reported = Interlocked.Exchange(ref s_droppedReported, dropped);
            if (dropped > reported)
                s_queue.Enqueue(new Line($"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}] Warning: {dropped - reported} log line(s) were dropped because the log queue was full ({dropped} total).", false));
        }

        private static void DrainLoop()
        {
            while (!s_stopping)
            {
                s_signal.WaitOne(250);
                ReportDroppedLines();
                DrainAndFlushSync(toDisk: false);
            }
            DrainAndFlushSync(toDisk: true);
        }

        private static void DrainAndFlushSync(bool toDisk)
        {
            if (s_queue.IsEmpty && !toDisk) return;
            lock (s_writerLock)
            {
                if (s_writer == null) return;
                try
                {
                    bool severe = DrainQueueLocked();
                    FlushLocked(toDisk || severe);
                }
                catch { }
            }
        }

        /// <summary>Returns true when an Error/Fatal line was written.</summary>
        private static bool DrainQueueLocked()
        {
            if (s_writer == null) return false;
            bool severe = false;
            while (s_queue.TryDequeue(out var line))
            {
                s_writer.WriteLine(line.Text);
                severe |= line.Severe;
            }
            return severe;
        }

        private static void FlushLocked(bool toDisk)
        {
            if (s_writer == null) return;
            s_writer.Flush();
            if (toDisk && s_writer.BaseStream is FileStream fs)
                fs.Flush(flushToDisk: true);
        }

        // ---------------------------------------------------------------- minidump

        /// <summary>
        /// Write a minidump of this process into <see cref="LogsDirectory"/>. Windows only; returns the path or null.
        /// </summary>
        public static string? TryWriteMiniDump(string tag)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(LogsDirectory)) return null;
            try
            {
                PruneOldFiles(LogsDirectory, $"{s_prefix}-*.dmp", MaxRetainedDumps);
                var path = Path.Combine(LogsDirectory, $"{s_prefix}-{tag}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.dmp");
                using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                using var proc = Process.GetCurrentProcess();
                const uint type = MiniDumpWithDataSegs | MiniDumpWithHandleData | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules;
                bool ok = MiniDumpWriteDump(proc.Handle, (uint)proc.Id, fs.SafeFileHandle, type, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (ok) return path;
                fs.Dispose();
                try { File.Delete(path); } catch { }
            }
            catch { }
            return null;
        }

        private const uint MiniDumpWithDataSegs = 0x00000001;
        private const uint MiniDumpWithHandleData = 0x00000004;
        private const uint MiniDumpWithUnloadedModules = 0x00000020;
        private const uint MiniDumpWithThreadInfo = 0x00001000;

        [DllImport("dbghelp.dll", SetLastError = true)]
        private static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
            uint dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

        private static void PruneOldFiles(string directory, string pattern, int keep)
        {
            try
            {
                var existing = Directory.GetFiles(directory, pattern)
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(keep - 1)
                    .ToList();

                foreach (var old in existing)
                {
                    try { old.Delete(); }
                    catch { }
                }
            }
            catch { }
        }

        internal static void ResetDroppedCountForTests()
        {
            Interlocked.Exchange(ref s_dropped, 0);
            Interlocked.Exchange(ref s_droppedReported, 0);
        }
    }
}

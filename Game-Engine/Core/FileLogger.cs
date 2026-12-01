#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Game_Engine.Core
{
    /// <summary>
    /// Thread-safe, non-blocking file logger that subscribes to <see cref="Log.Logged"/> and hooks
    /// <see cref="AppDomain.UnhandledException"/> and <see cref="TaskScheduler.UnobservedTaskException"/>
    /// so crashes and startup diagnostics are persisted to disk without stalling the render/main thread.
    /// </summary>
    public static class FileLogger
    {
        private static readonly object s_writerLock = new();
        private static readonly ConcurrentQueue<string> s_queue = new();
        private static readonly AutoResetEvent s_signal = new(false);
        private static StreamWriter? s_writer;
        private static Thread? s_worker;
        private static volatile bool s_started;
        private static volatile bool s_stopping;
        private const int MaxRetainedLogFiles = 10;
        private const int MaxQueuedLines = 8192;

        /// <summary>Full path to the currently active log file, or null if not started.</summary>
        public static string? CurrentLogFilePath { get; private set; }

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

                try
                {
                    if (string.IsNullOrWhiteSpace(logsDirectory))
                        return;

                    Directory.CreateDirectory(logsDirectory);
                    PruneOldLogs(logsDirectory, filePrefix);

                    string fileName = $"{filePrefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log";
                    string path = Path.Combine(logsDirectory, fileName);
                    var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 16384);
                    s_writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 16384)
                    {
                        AutoFlush = false
                    };
                    CurrentLogFilePath = path;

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

        /// <summary>Synchronously drain and flush buffered log entries to disk.</summary>
        public static void Flush()
        {
            DrainAndFlushSync();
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

            lock (s_writerLock)
            {
                try
                {
                    DrainQueueLocked();
                    s_writer?.Flush();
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

        private static void OnLog(object? sender, LogItem item)
        {
            EnqueueRaw(item.Severity.ToString(), item.Message);
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            string detail = e.ExceptionObject?.ToString() ?? "Unknown unhandled exception";
            EnqueueRaw("Fatal", $"UnhandledException (IsTerminating={e.IsTerminating}): {detail}");
            DrainAndFlushSync();
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            string detail = e.Exception?.ToString() ?? "Unknown unobserved task exception";
            EnqueueRaw("Error", $"UnobservedTaskException: {detail}");
            DrainAndFlushSync();
        }

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            DrainAndFlushSync();
        }

        private static void EnqueueRaw(string severity, string message)
        {
            if (s_writer == null) return;
            if (s_queue.Count >= MaxQueuedLines) return;
            s_queue.Enqueue($"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}] {severity}: {message}");
            s_signal.Set();
        }

        private static void DrainLoop()
        {
            while (!s_stopping)
            {
                s_signal.WaitOne(250);
                DrainAndFlushSync();
            }
            DrainAndFlushSync();
        }

        private static void DrainAndFlushSync()
        {
            if (s_queue.IsEmpty) return;
            lock (s_writerLock)
            {
                if (s_writer == null) return;
                try
                {
                    DrainQueueLocked();
                    s_writer.Flush();
                }
                catch { }
            }
        }

        private static void DrainQueueLocked()
        {
            if (s_writer == null) return;
            while (s_queue.TryDequeue(out var line))
            {
                s_writer.WriteLine(line);
            }
        }

        private static void PruneOldLogs(string logsDirectory, string filePrefix)
        {
            try
            {
                var existing = Directory.GetFiles(logsDirectory, $"{filePrefix}-*.log")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(MaxRetainedLogFiles - 1)
                    .ToList();

                foreach (var old in existing)
                {
                    try { old.Delete(); }
                    catch { }
                }
            }
            catch { }
        }
    }
}

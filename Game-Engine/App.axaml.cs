using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Game_Engine.Core;
using Game_Engine.Core.IO;
using Game_Engine.Views;

namespace Game_Engine;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Game_Engine.Core.EngineDispatcher.UseCallbacks(
            () => Avalonia.Threading.Dispatcher.UIThread.CheckAccess(),
            a => Avalonia.Threading.Dispatcher.UIThread.Post(a));
        Dispatcher.UIThread.UnhandledException += OnUiThreadUnhandledException;
        AtomicFile.BackupRecovered += (path, reason) =>
            ProjectOpenPrompts.Notify("Restored from backup",
                $"{System.IO.Path.GetFileName(path)} was {reason}; the last good copy (.bak) was loaded instead. Save to repair it.",
                NotificationType.Warning);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Exceptions escaping UI-thread callbacks (event handlers, bindings, posted work) are logged with their stack
    /// and swallowed so one bad handler does not take the editor down. Corrupted-state exceptions stay fatal.
    /// </summary>
    static void OnUiThreadUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;
        if (IsFatal(ex))
        {
            FileLogger.WriteFatal("Fatal exception on the UI thread", ex);
            SceneRecovery.TryWriteEmergency("crash: " + ex.GetType().Name);
            return;
        }
        Log.Error(ex, "Unhandled exception on the UI thread (the editor kept running)");
        FileLogger.Flush();
        e.Handled = true;
        ProjectOpenPrompts.Notify("Unexpected error", $"{ex.GetType().Name}: {ex.Message}\nDetails are in the Console and log file.");
    }

    internal static bool IsFatal(Exception ex)
        => ex is OutOfMemoryException or InsufficientExecutionStackException or AccessViolationException
              or InvalidProgramException or BadImageFormatException or AppDomainUnloadedException
              or System.Runtime.InteropServices.SEHException;
}

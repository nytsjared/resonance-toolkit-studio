// Resonance Toolkit: Studio - the program's start and end.
using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ResonanceStudio.Base;
using ResonanceStudio.Views;
using Serilog;

namespace ResonanceStudio;

public partial class App
{
    private static bool _restart;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string data = StudioData.Prepare();
        StudioLog.Start();
        Log.Information("Resonance Toolkit: Studio {Version}", Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        if (data != null) Log.Information("{Note:l}", data);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, x) => { Log.Fatal(x.ExceptionObject as Exception, "The Studio stopped"); Log.CloseAndFlush(); };
        TaskScheduler.UnobservedTaskException += (_, x) => { Log.Error(x.Exception, "A background task failed"); x.SetObserved(); };
        if (StudioSettings.Load() is { } note) Log.Information("{Note:l}", note);

        var window = new WuwaStudio();
        MainWindow = window;
        window.Show();
        _ = window.OpenGame();
        FolderWindow.Prepare(StudioSettings.Now.ExportFolder);
        _ = Updates.CleanUp();
        _ = Updates.LookOnceADay();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StudioSettings.Now.Save();
        string exe = Environment.ProcessPath;   // asked before an update moves the file
        Updates.Install();
        Log.Information("The Studio closed");
        Log.CloseAndFlush();
        if (_restart && exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        base.OnExit(e);
    }

    /// <summary>Closes the Studio and starts it again. False when the user keeps it open because an export is running.</summary>
    public static bool Restart()
    {
        bool closed = false;
        var window = Current.MainWindow;
        if (window == null) return false;
        void Closed(object s, EventArgs a) => closed = true;
        window.Closed += Closed;
        _restart = true;
        window.Close();
        if (closed) return true;
        window.Closed -= Closed;
        return _restart = false;
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Something went wrong");
        e.Handled = true;
        var answer = MessageBox.Show("Something went wrong: " + e.Exception.GetBaseException().Message + "\n\nThe log has the details. Restart the Studio?",
                                     "Resonance Toolkit: Studio", MessageBoxButton.YesNo, MessageBoxImage.Error);
        if (answer == MessageBoxResult.Yes) Restart();
    }
}

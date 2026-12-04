namespace GhTray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
#if DEBUG
        if (args is ["--screenshot", var dir, ..])
        {
            ApplicationConfiguration.Initialize();
            Screenshots.Run(dir, live: args.Contains("--live"));
            return;
        }
#endif
        using var mutex = new Mutex(initiallyOwned: true, @"Local\GhTray.SingleInstance", out var isFirst);
        if (!isFirst) return; // already running in the tray

        ApplicationConfiguration.Initialize();

        // A tray app should never die from a stray exception; the next poll gets another chance.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);

        Application.Run(new TrayContext());
    }

    private static void LogCrash(Exception? ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "GhTray.log");
            File.AppendAllText(path, $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch
        {
            // nowhere left to report it
        }
    }
}

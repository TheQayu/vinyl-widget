using System.Windows;

namespace VinylWidget;

public partial class App : Application
{
    private const string InstanceName = "VinylWidget.SingleInstance";
    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, InstanceName + ".Mutex", out bool isFirst);

        if (!isFirst)
        {
            // Zaten açık: mevcut widget'a "öne gel" sinyali gönder ve çık.
            try { EventWaitHandle.OpenExisting(InstanceName + ".Show").Set(); } catch { }
            Shutdown();
            return;
        }

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        var listener = new Thread(() =>
        {
            while (_showSignal.WaitOne())
                Dispatcher.Invoke(() => (MainWindow as MainWindow)?.BringToFront());
        }) { IsBackground = true };
        listener.Start();

        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}

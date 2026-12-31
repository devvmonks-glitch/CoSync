using System.Windows;

namespace CoSync.Host;

public partial class App : Application
{
    Mutex? single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        single = new Mutex(true, "CoSync.Host.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("CoSync Host is already open. Look for it on the taskbar.", "CoSync Host");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "CoSync Host ran into a problem", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        new MainWindow().Show();
    }
}

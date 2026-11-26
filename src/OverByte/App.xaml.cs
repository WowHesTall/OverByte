using System.Windows;

namespace OverByte;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        window.Show();
        if (e.Args.Length > 0 && Directory.Exists(e.Args[0]))
            window.StartScan(e.Args[0]);
    }
}

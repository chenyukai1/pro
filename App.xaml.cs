using System.Windows;

namespace PROChineseOverlay;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var controlWindow = new ControlWindow();
        MainWindow = controlWindow;
        controlWindow.Show();
    }
}

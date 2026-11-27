using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace GammaApp;

public partial class App : Application
{
    private readonly bool startup;
    private MainWindow? window;

    internal App(AppInstance instance, bool startup)
    {
        InitializeComponent();
        this.startup = startup;
        instance.Activated += (_, args) =>
        {
            if (args.Kind != ExtendedActivationKind.StartupTask && window is { } current)
                current.DispatcherQueue.TryEnqueue(current.ShowWindow);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new MainWindow();
        window.Start(startup);
    }
}

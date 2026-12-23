using Microsoft.UI.Xaml;

namespace LTEXP.Desktop;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if LTEXP_UI_PREVIEW
        _window = new PrototypeWindow();
#else
        var arguments = Environment.GetCommandLineArgs();
        _window = arguments.Contains("--legacy-ui", StringComparer.Ordinal)
            ? new MainWindow()
            : new PrototypeWindow(live: !arguments.Contains("--ui-preview", StringComparer.Ordinal));
#endif
        _window.Activate();
    }
}

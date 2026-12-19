using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace ControlTower.Desktop.Tests;

// WPF permits only one Application per process, even after Shutdown.
[CollectionDefinition("Dialogs", DisableParallelization = true)]
public sealed class DialogCollection : ICollectionFixture<DialogApplication> { }

public sealed class DialogApplication : IAsyncLifetime
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _lifetime = Task.CompletedTask;
    private Dispatcher _dispatcher = null!;

    public async Task InitializeAsync()
    {
        _lifetime = StaDispatcher.RunAsync(async () =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                foreach (var theme in new[] { "Spacing", "Typography", "Components" })
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri($"/ControlTower.Desktop;component/Themes/{theme}.xaml", UriKind.Relative)
                    });
                }
                app.Resources["BoolToVisibility"] = new System.Windows.Controls.BooleanToVisibilityConverter();
                foreach (var key in new[] { "BaseWindowStyle", "CardBorderStyle", "InsetCardBorderStyle",
                    "DestructiveButtonStyle", "PrimaryButtonStyle", "CaptionButtonStyle", "CloseCaptionButtonStyle",
                    "RailButtonStyle", "ButtonIconStyle" })
                    app.Resources[key] = new Style();
                app.Resources["SecondaryTextBrush"] = Brushes.Gray;
                app.Resources["WarningBrush"] = Brushes.Orange;
                app.Resources["PositiveBrush"] = Brushes.Green;
                app.Resources["TabularNumericCellStyle"] = new Style(typeof(System.Windows.Controls.TextBlock));
                _dispatcher = app.Dispatcher;
                _ready.SetResult();
                await _stop.Task;
            }
            finally
            {
                app.Shutdown();
            }
        });
        var startup = await Task.WhenAny(_ready.Task, _lifetime);
        await startup;
    }

    public Task RunAsync(Func<Task> body) => _dispatcher.InvokeAsync(body).Task.Unwrap();
    public Task RunAsync(Action body) => _dispatcher.InvokeAsync(body).Task;

    public Task DisposeAsync()
    {
        _stop.SetResult();
        return _lifetime;
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LinkDesk.Core;
using LinkDesk.Models;
using LinkDesk.UI;

namespace LinkDesk;

public sealed class App : Application
{
    private LinkDeskCoordinator? _coordinator;
    private TrayIconManager? _trayIcon;
    private SettingsWindow? _settingsWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            StartApplicationAsync(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async void StartApplicationAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        AppSettings settings = AppSettings.Load();
        if (!settings.IsInitialized)
        {
            var firstRun = new FirstRunWindow();
            bool? accepted = await firstRun.ShowDialogAsync();
            if (accepted != true)
            {
                desktop.Shutdown();
                return;
            }

            settings.MachineName = firstRun.ChosenMachineName;
            settings.Save();
        }

        _coordinator = new LinkDeskCoordinator(settings);
        _coordinator.Start();

        _trayIcon = new TrayIconManager(
            _coordinator.Network,
            openSettingsAction: ShowSettingsWindow,
            disconnectAction: () =>
            {
                _coordinator.Network.Disconnect();
                _coordinator.KeyRotation.RegenerateKey(unlock: true);
            },
            quitAction: () => QuitApplication(desktop));

        ShowSettingsWindow();
    }

    private void ShowSettingsWindow()
    {
        if (_coordinator is null) return;

        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_coordinator);
        }

        if (!_settingsWindow.IsVisible)
        {
            _settingsWindow.Show();
        }

        if (_settingsWindow.WindowState == WindowState.Minimized)
        {
            _settingsWindow.WindowState = WindowState.Normal;
        }

        _settingsWindow.Activate();
    }

    private void QuitApplication(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _trayIcon?.Dispose();
        _coordinator?.Dispose();
        desktop.Shutdown();
    }
}

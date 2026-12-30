using System.Windows;
using LinkDesk.Core;
using LinkDesk.Models;
using LinkDesk.UI;

namespace LinkDesk;

public partial class App : System.Windows.Application
{
    private LinkDeskCoordinator? _coordinator;
    private TrayIconManager? _trayIcon;
    private SettingsWindow? _settingsWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppSettings settings = AppSettings.Load();
        if (!settings.IsInitialized)
        {
            var firstRun = new FirstRunWindow();
            if (firstRun.ShowDialog() != true)
            {
                Shutdown();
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
            quitAction: QuitApplication);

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

    private void QuitApplication()
    {
        _trayIcon?.Dispose();
        _coordinator?.Dispose();
        Shutdown();
    }
}

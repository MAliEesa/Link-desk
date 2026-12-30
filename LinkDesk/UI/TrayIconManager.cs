using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LinkDesk.Core;

namespace LinkDesk.UI;

/// <summary>
/// Cross-platform Avalonia system tray icon with Open Settings, Disconnect, and Quit.
/// Works natively on Windows (Shell_NotifyIcon) and Linux (StatusNotifierItem / libappindicator).
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly NativeMenuItem _disconnectItem;

    public TrayIconManager(
        NetworkManager network,
        Action openSettingsAction,
        Action disconnectAction,
        Action quitAction)
    {
        var openItem = new NativeMenuItem("Open Settings");
        openItem.Click += (_, _) => Dispatcher.UIThread.Post(openSettingsAction);

        _disconnectItem = new NativeMenuItem("Disconnect")
        {
            IsEnabled = network.State == ConnectionState.Connected
        };
        _disconnectItem.Click += (_, _) => Dispatcher.UIThread.Post(disconnectAction);

        var quitItem = new NativeMenuItem("Quit");
        quitItem.Click += (_, _) => Dispatcher.UIThread.Post(quitAction);

        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(_disconnectItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quitItem);

        _trayIcon = new TrayIcon
        {
            Icon = CreateDefaultTrayIcon(),
            ToolTipText = "LinkDesk — Listening",
            Menu = menu,
            IsVisible = true
        };

        _trayIcon.Clicked += (_, _) => Dispatcher.UIThread.Post(openSettingsAction);

        network.ConnectionStateChanged += (state, peerName, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _disconnectItem.IsEnabled = state == ConnectionState.Connected;
                string suffix = state == ConnectionState.Connected && peerName is not null
                    ? $"Connected to {peerName}"
                    : state.ToString();
                _trayIcon.ToolTipText = $"LinkDesk — {suffix}";
            });
        };
    }

    private static WindowIcon CreateDefaultTrayIcon()
    {
        // Generate a crisp 16x16 RGBA LinkDesk icon in memory so no external .ico/.png file is required
        const int size = 16;
        using var wb = new WriteableBitmap(
            new Avalonia.PixelSize(size, size),
            new Avalonia.Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var fb = wb.Lock())
        {
            unsafe
            {
                byte* ptr = (byte*)fb.Address;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int idx = (y * size + x) * 4;
                        bool border = x is 1 or 14 || y is 1 or 14;
                        bool link = (x is >= 4 and <= 6 && y is >= 5 and <= 10) ||
                                    (x is >= 9 and <= 11 && y is >= 5 and <= 10) ||
                                    (y is 7 or 8 && x is >= 6 and <= 9);

                        if (link)
                        {
                            // #A6E3A1 (soft green)
                            ptr[idx + 0] = 0xA1;
                            ptr[idx + 1] = 0xE3;
                            ptr[idx + 2] = 0xA6;
                            ptr[idx + 3] = 0xFF;
                        }
                        else if (border)
                        {
                            // #89B4FA (accent blue)
                            ptr[idx + 0] = 0xFA;
                            ptr[idx + 1] = 0xB4;
                            ptr[idx + 2] = 0x89;
                            ptr[idx + 3] = 0xFF;
                        }
                        else
                        {
                            // #1E1E2E (dark background)
                            ptr[idx + 0] = 0x2E;
                            ptr[idx + 1] = 0x1E;
                            ptr[idx + 2] = 0x1E;
                            ptr[idx + 3] = 0xFF;
                        }
                    }
                }
            }
        }

        return new WindowIcon(wb);
    }

    public void Dispose()
    {
        _trayIcon.IsVisible = false;
        _trayIcon.Dispose();
    }
}

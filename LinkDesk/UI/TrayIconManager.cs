using System.Drawing;
using System.Windows.Forms;
using LinkDesk.Core;

namespace LinkDesk.UI;

/// <summary>
/// Manages the Windows system tray icon and right-click context menu:
/// Open Settings, Disconnect, and Quit.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _disconnectItem;

    public TrayIconManager(
        NetworkManager network,
        Action openSettingsAction,
        Action disconnectAction,
        Action quitAction)
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Open Settings");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => openSettingsAction();

        _disconnectItem = new ToolStripMenuItem("Disconnect")
        {
            Enabled = network.State == ConnectionState.Connected
        };
        _disconnectItem.Click += (_, _) => disconnectAction();

        var quitItem = new ToolStripMenuItem("Quit");
        quitItem.Click += (_, _) => quitAction();

        menu.Items.Add(openItem);
        menu.Items.Add(_disconnectItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(quitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "LinkDesk — Disconnected",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => openSettingsAction();

        network.ConnectionStateChanged += (state, peerName, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _disconnectItem.Enabled = state == ConnectionState.Connected;
                string suffix = state == ConnectionState.Connected && peerName is not null
                    ? $"Connected to {peerName}"
                    : state.ToString();
                _notifyIcon.Text = $"LinkDesk — {suffix}".Length > 63
                    ? $"LinkDesk — {suffix}"[..63]
                    : $"LinkDesk — {suffix}";
            });
        };
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}

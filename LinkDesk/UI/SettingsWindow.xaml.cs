using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LinkDesk.Core;

namespace LinkDesk.UI;

public partial class SettingsWindow : Window
{
    private readonly LinkDeskCoordinator _coordinator;
    private readonly DispatcherTimer _uiTimer;

    private bool _showKey;
    private bool _isDraggingTile;
    private System.Windows.Point _dragStartOffset;

    public SettingsWindow(LinkDeskCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        MachineNameBox.Text = _coordinator.Settings.MachineName;
        PeerTargetBox.Text = _coordinator.Settings.LastPeerTarget;
        LocalTileTitle.Text = _coordinator.Settings.MachineName;

        _coordinator.KeyRotation.KeyChanged += OnKeyChanged;
        _coordinator.Network.ConnectionStateChanged += OnConnectionStateChanged;
        _coordinator.FileTransfer.ProgressChanged += OnFileTransferProgress;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => UpdateKeyDisplay();
        _uiTimer.Start();

        Loaded += (_, _) => PositionLayoutTiles();
        LayoutCanvas.SizeChanged += (_, _) => PositionLayoutTiles();

        UpdateKeyDisplay();
        UpdateConnectionUi(
            _coordinator.Network.State,
            _coordinator.Network.ConnectedPeerName,
            _coordinator.Network.LastStatusMessage);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Hide to system tray instead of exiting when user closes Settings
        e.Cancel = true;
        Hide();
    }

    private void OnKeyChanged(string _, bool __)
    {
        Dispatcher.BeginInvoke(UpdateKeyDisplay);
    }

    private void OnConnectionStateChanged(ConnectionState state, string? peerName, string message)
    {
        Dispatcher.BeginInvoke(() => UpdateConnectionUi(state, peerName, message));
    }

    private void OnFileTransferProgress(FileTransferProgressInfo info)
    {
        Dispatcher.BeginInvoke(() =>
        {
            double pct = info.TotalBytes > 0 ? (double)info.BytesTransferred / info.TotalBytes * 100.0 : 100.0;
            TransferProgressBar.Value = Math.Clamp(pct, 0, 100);
            TransferPercentText.Text = $"{pct:0}%";

            string direction = info.IsOutgoing ? "Sending" : "Receiving";
            TransferStatusText.Text = info.IsCompleted
                ? $"{(info.IsOutgoing ? "Sent" : "Received")} {info.FileName} (SHA-256 verified)"
                : $"{direction} {info.FileName}...";
        });
    }

    private void UpdateKeyDisplay()
    {
        string key = _coordinator.KeyRotation.CurrentKey;
        SecurityKeyText.Text = _showKey ? key : "••••-••••-••••";

        if (_coordinator.KeyRotation.IsLocked)
        {
            KeyStatusText.Text = "Key locked for active session. Click 'New Key' to re-pair.";
        }
        else
        {
            TimeSpan remaining = _coordinator.KeyRotation.TimeUntilNextRotation;
            KeyStatusText.Text = $"Auto-rotates in {(int)remaining.TotalMinutes}:{remaining.Seconds:D2} until paired.";
        }
    }

    private void UpdateConnectionUi(ConnectionState state, string? peerName, string message)
    {
        StatusText.Text = message;
        StatusDot.Fill = state switch
        {
            ConnectionState.Connected => new SolidColorBrush(System.Windows.Media.Color.FromRgb(166, 227, 161)),
            ConnectionState.Connecting or ConnectionState.Pairing => new SolidColorBrush(System.Windows.Media.Color.FromRgb(137, 180, 250)),
            ConnectionState.Listening => new SolidColorBrush(System.Windows.Media.Color.FromRgb(249, 226, 175)),
            _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(243, 139, 168))
        };

        bool isConnected = state == ConnectionState.Connected;
        ConnectButton.Content = isConnected ? "Disconnect" : "Connect";
        ConnectButton.Background = new SolidColorBrush(isConnected
            ? System.Windows.Media.Color.FromRgb(243, 139, 168)
            : System.Windows.Media.Color.FromRgb(137, 180, 250));

        RemoteTileTitle.Text = !string.IsNullOrWhiteSpace(peerName) ? peerName : "Remote PC";
        UpdateKeyDisplay();
        PositionLayoutTiles();
    }

    private void OnSaveNameClick(object sender, RoutedEventArgs e)
    {
        string name = MachineNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        _coordinator.Settings.MachineName = name;
        _coordinator.Settings.Save();
        _coordinator.Layout.LocalMachineName = name;
        LocalTileTitle.Text = name;
    }

    private void OnToggleShowKeyClick(object sender, RoutedEventArgs e)
    {
        _showKey = !_showKey;
        ToggleKeyButton.Content = _showKey ? "Hide" : "Show";
        UpdateKeyDisplay();
    }

    private void OnCopyKeyClick(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_coordinator.KeyRotation.CurrentKey);
    }

    private void OnRegenerateKeyClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator.Network.State == ConnectionState.Connected)
        {
            _coordinator.Network.Disconnect();
        }
        _coordinator.KeyRotation.RegenerateKey(unlock: true);
        UpdateKeyDisplay();
    }

    private async void OnConnectDisconnectClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator.Network.State == ConnectionState.Connected)
        {
            _coordinator.Network.Disconnect();
            _coordinator.KeyRotation.RegenerateKey(unlock: true);
            return;
        }

        string target = PeerTargetBox.Text.Trim();
        string key = PeerKeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(key))
        {
            System.Windows.MessageBox.Show(
                "Enter the remote machine's name (or IP) and its currently displayed security key.",
                "LinkDesk",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _coordinator.Settings.LastPeerTarget = target;
        _coordinator.Settings.Save();

        ConnectButton.IsEnabled = false;
        var (success, msg) = await _coordinator.Network.ConnectToPeerAsync(
            target,
            _coordinator.Settings.ListenPort,
            key);
        ConnectButton.IsEnabled = true;

        if (!success)
        {
            System.Windows.MessageBox.Show(msg, "Pairing Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    #region Visual 2-Machine Layout Drag-and-Drop Picker

    private void PositionLayoutTiles()
    {
        double cw = LayoutCanvas.ActualWidth;
        double ch = LayoutCanvas.ActualHeight;
        if (cw <= 0 || ch <= 0) return;

        double centerX = (cw - LocalTile.Width) / 2.0;
        double centerY = (ch - LocalTile.Height) / 2.0;

        Canvas.SetLeft(LocalTile, centerX);
        Canvas.SetTop(LocalTile, centerY);

        if (_isDraggingTile) return;

        const double gap = 14.0;
        (double rx, double ry) = _coordinator.Layout.RemotePosition switch
        {
            RelativePosition.Left => (centerX - RemoteTile.Width - gap, centerY),
            RelativePosition.Right => (centerX + LocalTile.Width + gap, centerY),
            RelativePosition.Top => (centerX, centerY - RemoteTile.Height - gap),
            RelativePosition.Bottom => (centerX, centerY + LocalTile.Height + gap),
            _ => (centerX + LocalTile.Width + gap, centerY)
        };

        Canvas.SetLeft(RemoteTile, rx);
        Canvas.SetTop(RemoteTile, ry);
        LayoutSummaryText.Text = $"Remote PC is on the {_coordinator.Layout.RemotePosition}";
    }

    private void OnRemoteTileMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingTile = true;
        _dragStartOffset = e.GetPosition(RemoteTile);
        RemoteTile.CaptureMouse();
    }

    private void OnRemoteTileMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingTile) return;
        System.Windows.Point pos = e.GetPosition(LayoutCanvas);
        Canvas.SetLeft(RemoteTile, pos.X - _dragStartOffset.X);
        Canvas.SetTop(RemoteTile, pos.Y - _dragStartOffset.Y);
    }

    private void OnRemoteTileMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingTile) return;
        _isDraggingTile = false;
        RemoteTile.ReleaseMouseCapture();

        double localCenterX = Canvas.GetLeft(LocalTile) + LocalTile.Width / 2.0;
        double localCenterY = Canvas.GetTop(LocalTile) + LocalTile.Height / 2.0;
        double remoteCenterX = Canvas.GetLeft(RemoteTile) + RemoteTile.Width / 2.0;
        double remoteCenterY = Canvas.GetTop(RemoteTile) + RemoteTile.Height / 2.0;

        double dx = remoteCenterX - localCenterX;
        double dy = remoteCenterY - localCenterY;

        RelativePosition snapped = Math.Abs(dx) >= Math.Abs(dy)
            ? (dx >= 0 ? RelativePosition.Right : RelativePosition.Left)
            : (dy >= 0 ? RelativePosition.Bottom : RelativePosition.Top);

        _coordinator.UpdateRemotePosition(snapped);
        PositionLayoutTiles();
    }

    #endregion
}

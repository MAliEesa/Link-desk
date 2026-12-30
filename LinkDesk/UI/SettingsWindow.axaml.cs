using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using LinkDesk.Core;

namespace LinkDesk.UI;

public partial class SettingsWindow : Window
{
    private readonly LinkDeskCoordinator _coordinator;
    private readonly DispatcherTimer _uiTimer;

    private bool _showKey;
    private bool _isDraggingTile;
    private Point _dragStartOffset;

    public SettingsWindow(LinkDeskCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        MachineNameBox.Text = _coordinator.Settings.MachineName;
        PeerTargetBox.Text = _coordinator.Settings.LastPeerTarget;
        LocalTileTitle.Text = _coordinator.Settings.MachineName;

        SessionModeText.Text = $"Session: {_coordinator.SessionKind}  •  Drag-Drop: {_coordinator.DragDrop.ModeDescription}";
        DragModeNoteText.Text = _coordinator.DragDrop.IsNativeDragDropSupported
            ? "Drag-and-drop: Native OS drag-and-drop active."
            : "Wayland detected: Native cross-app drag-and-drop is sandboxed by Wayland. Use Ctrl+C / Ctrl+V or drag from Windows/X11 (auto-staged to Wayland clipboard for Ctrl+V).";

        _coordinator.KeyRotation.KeyChanged += OnKeyChanged;
        _coordinator.Network.ConnectionStateChanged += OnConnectionStateChanged;
        _coordinator.FileTransfer.ProgressChanged += OnFileTransferProgress;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => UpdateKeyDisplay();
        _uiTimer.Start();

        Opened += (_, _) => PositionLayoutTiles();
        LayoutCanvas.SizeChanged += (_, _) => PositionLayoutTiles();

        Closing += (_, e) =>
        {
            // Hide to system tray instead of exiting when user closes Settings
            e.Cancel = true;
            Hide();
        };

        UpdateKeyDisplay();
        UpdateConnectionUi(
            _coordinator.Network.State,
            _coordinator.Network.ConnectedPeerName,
            _coordinator.Network.LastStatusMessage);
    }

    private void OnKeyChanged(string _, bool __) => Dispatcher.UIThread.Post(UpdateKeyDisplay);

    private void OnConnectionStateChanged(ConnectionState state, string? peerName, string message) =>
        Dispatcher.UIThread.Post(() => UpdateConnectionUi(state, peerName, message));

    private void OnFileTransferProgress(FileTransferProgressInfo info)
    {
        Dispatcher.UIThread.Post(() =>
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
        StatusDot.Fill = new SolidColorBrush(state switch
        {
            ConnectionState.Connected => Color.FromRgb(166, 227, 161),
            ConnectionState.Connecting or ConnectionState.Pairing => Color.FromRgb(137, 180, 250),
            ConnectionState.Listening => Color.FromRgb(249, 226, 175),
            _ => Color.FromRgb(243, 139, 168)
        });

        bool isConnected = state == ConnectionState.Connected;
        ConnectButton.Content = isConnected ? "Disconnect" : "Connect";
        ConnectButton.Background = new SolidColorBrush(isConnected
            ? Color.FromRgb(243, 139, 168)
            : Color.FromRgb(137, 180, 250));

        RemoteTileTitle.Text = !string.IsNullOrWhiteSpace(peerName) ? peerName : "Remote PC";
        UpdateKeyDisplay();
        PositionLayoutTiles();
    }

    private void OnSaveNameClick(object? sender, RoutedEventArgs e)
    {
        string name = (MachineNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        _coordinator.Settings.MachineName = name;
        _coordinator.Settings.Save();
        _coordinator.Layout.LocalMachineName = name;
        LocalTileTitle.Text = name;
    }

    private void OnToggleShowKeyClick(object? sender, RoutedEventArgs e)
    {
        _showKey = !_showKey;
        ToggleKeyButton.Content = _showKey ? "Hide" : "Show";
        UpdateKeyDisplay();
    }

    private async void OnCopyKeyClick(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(_coordinator.KeyRotation.CurrentKey);
        }
    }

    private void OnRegenerateKeyClick(object? sender, RoutedEventArgs e)
    {
        if (_coordinator.Network.State == ConnectionState.Connected)
        {
            _coordinator.Network.Disconnect();
        }
        _coordinator.KeyRotation.RegenerateKey(unlock: true);
        UpdateKeyDisplay();
    }

    private async void OnConnectDisconnectClick(object? sender, RoutedEventArgs e)
    {
        PairingFeedbackText.IsVisible = false;

        if (_coordinator.Network.State == ConnectionState.Connected)
        {
            _coordinator.Network.Disconnect();
            _coordinator.KeyRotation.RegenerateKey(unlock: true);
            return;
        }

        string target = (PeerTargetBox.Text ?? string.Empty).Trim();
        string key = (PeerKeyBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(key))
        {
            PairingFeedbackText.Text = "Enter the remote machine's name (or IP) and its currently displayed security key.";
            PairingFeedbackText.IsVisible = true;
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
            PairingFeedbackText.Text = msg;
            PairingFeedbackText.IsVisible = true;
        }
    }

    #region Visual 2-Machine Layout Drag-and-Drop Picker

    private void PositionLayoutTiles()
    {
        double cw = LayoutCanvas.Bounds.Width;
        double ch = LayoutCanvas.Bounds.Height;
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

    private void OnRemoteTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _isDraggingTile = true;
        _dragStartOffset = e.GetPosition(RemoteTile);
        e.Pointer.Capture(RemoteTile);
    }

    private void OnRemoteTilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingTile) return;
        Point pos = e.GetPosition(LayoutCanvas);
        Canvas.SetLeft(RemoteTile, pos.X - _dragStartOffset.X);
        Canvas.SetTop(RemoteTile, pos.Y - _dragStartOffset.Y);
    }

    private void OnRemoteTilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingTile) return;
        _isDraggingTile = false;
        e.Pointer.Capture(null);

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

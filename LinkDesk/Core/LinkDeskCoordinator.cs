using LinkDesk.Models;

namespace LinkDesk.Core;

/// <summary>
/// Central cross-platform coordinator that wires together input capture/injection,
/// edge hand-off, network transport, pairing, key rotation, clipboard sync,
/// file transfer, and drag-and-drop for both Windows and Linux.
/// </summary>
public sealed class LinkDeskCoordinator : IDisposable
{
    public DesktopSessionKind SessionKind { get; }
    public AppSettings Settings { get; }
    public IScreenMetrics ScreenMetrics { get; }
    public MachineLayout Layout { get; }
    public KeyRotationService KeyRotation { get; }
    public PairingService Pairing { get; }
    public NetworkManager Network { get; }
    public IInputCapture InputCapture { get; }
    public IInputInjector InputInjector { get; }
    public EdgeDetector EdgeDetector { get; }
    public FileTransferService FileTransfer { get; }
    public IClipboardSyncService ClipboardSync { get; }
    public IDragDropBridge DragDrop { get; }

    private double _remoteVirtualNx = 0.5;
    private double _remoteVirtualNy = 0.5;
    private bool _remoteOwnsCursor;

    public bool RemoteOwnsCursor => _remoteOwnsCursor;

    public LinkDeskCoordinator(AppSettings settings)
    {
        Settings = settings;
        SessionKind = PlatformFactory.DetectSessionKind();
        ScreenMetrics = PlatformFactory.CreateScreenMetrics(SessionKind);

        Layout = new MachineLayout(ScreenMetrics)
        {
            LocalMachineName = settings.MachineName,
            RemotePosition = settings.RemotePosition
        };

        KeyRotation = new KeyRotationService(TimeSpan.FromMinutes(3));
        Pairing = new PairingService(KeyRotation, Layout);
        Network = new NetworkManager(Pairing, Layout);
        InputCapture = PlatformFactory.CreateInputCapture(SessionKind, ScreenMetrics);
        InputInjector = PlatformFactory.CreateInputInjector(SessionKind, ScreenMetrics);
        EdgeDetector = new EdgeDetector(Layout);
        FileTransfer = new FileTransferService(Network);
        ClipboardSync = PlatformFactory.CreateClipboardSync(SessionKind, Network, FileTransfer);
        DragDrop = PlatformFactory.CreateDragDropBridge(SessionKind, Network, Layout, FileTransfer, ClipboardSync);

        WireEvents();
    }

    public void Start()
    {
        Layout.LocalMachineName = Settings.MachineName;
        Layout.RemotePosition = Settings.RemotePosition;

        Pairing.StartDiscovery(Settings.DiscoveryPort, Settings.ListenPort);
        Network.StartListening(Settings.ListenPort);
        InputCapture.Start();
        ClipboardSync.Start();
        DragDrop.Initialize();
    }

    public void UpdateRemotePosition(RelativePosition newPosition)
    {
        Settings.RemotePosition = newPosition;
        Settings.Save();
        Layout.RemotePosition = newPosition;

        if (Network.State == ConnectionState.Connected)
        {
            var payload = new LayoutSyncPayload(
                newPosition,
                Layout.LocalVirtualBounds.Width,
                Layout.LocalVirtualBounds.Height);
            _ = Network.SendAsync(Protocol.SerializeJson(MessageType.LayoutSync, payload));
        }
    }

    private void WireEvents()
    {
        Network.ConnectionStateChanged += (state, _, _) =>
        {
            if (state != ConnectionState.Connected && _remoteOwnsCursor)
            {
                ReturnControlToLocal(0.5, 0.5);
            }
        };

        Network.MessageReceived += OnNetworkMessageReceived;

        InputCapture.LocalMouseMoved += (x, y, wheel, hWheel) =>
        {
            DragDrop.UpdateDragArmState(InputCapture.IsLeftMouseDown);

            if (_remoteOwnsCursor)
            {
                if (wheel != 0 || hWheel != 0)
                {
                    _ = Network.SendAsync(Protocol.SerializeJson(
                        MessageType.MouseMove,
                        new MouseMovePayload(_remoteVirtualNx, _remoteVirtualNy, wheel, hWheel)));
                }
                return;
            }

            if (Network.State != ConnectionState.Connected) return;

            // While the left mouse button is held down on a platform with native drag-drop,
            // let the edge-catcher window (IDropTarget / XDND) handle the hand-off if a file
            // is being dragged, instead of prematurely switching cursor before DragEnter fires.
            if (InputCapture.IsLeftMouseDown && DragDrop.IsNativeDragDropSupported)
            {
                return;
            }

            if (EdgeDetector.TryDetectLocalToRemoteHandoff(x, y, out double entryNx, out double entryNy))
            {
                HandOffControlToRemote(entryNx, entryNy);
            }
        };

        InputCapture.RemoteDeltaMoved += (dx, dy) =>
        {
            if (!_remoteOwnsCursor || Network.State != ConnectionState.Connected) return;

            double stepX = (double)dx / Math.Max(1, Layout.RemoteScreenSize.Width);
            double stepY = (double)dy / Math.Max(1, Layout.RemoteScreenSize.Height);

            _remoteVirtualNx = Math.Clamp(_remoteVirtualNx + stepX, 0.0, 1.0);
            _remoteVirtualNy = Math.Clamp(_remoteVirtualNy + stepY, 0.0, 1.0);

            if (EdgeDetector.TryDetectRemoteToLocalReturn(_remoteVirtualNx, _remoteVirtualNy, out double localNx, out double localNy))
            {
                ReturnControlToLocal(localNx, localNy);
                return;
            }

            _ = Network.SendAsync(Protocol.SerializeJson(
                MessageType.MouseMove,
                new MouseMovePayload(_remoteVirtualNx, _remoteVirtualNy, 0, 0)));
        };

        InputCapture.MouseButtonEvent += (button, isDown, _, _) =>
        {
            if (!_remoteOwnsCursor || Network.State != ConnectionState.Connected) return;

            if (button == MouseButtonKind.Left && !isDown)
            {
                DragDrop.NotifyOutgoingMouseUp(_remoteVirtualNx, _remoteVirtualNy);
            }

            _ = Network.SendAsync(Protocol.SerializeJson(
                MessageType.MouseClick,
                new MouseClickPayload(button, isDown, _remoteVirtualNx, _remoteVirtualNy)));
        };

        InputCapture.KeyboardEvent += (vk, scanCode, isDown, isExtended) =>
        {
            if (!_remoteOwnsCursor || Network.State != ConnectionState.Connected) return;

            _ = Network.SendAsync(Protocol.SerializeJson(
                MessageType.KeyEvent,
                new KeyEventPayload(vk, scanCode, isDown, isExtended)));
        };

        InputCapture.HotkeySwitchRequested += direction =>
        {
            if (Network.State != ConnectionState.Connected) return;

            EdgeDetector.MarkManualSwitch();
            if (!_remoteOwnsCursor && direction == Layout.RemotePosition)
            {
                HandOffControlToRemote(0.5, 0.5);
            }
            else if (_remoteOwnsCursor && direction == MachineLayout.Opposite(Layout.RemotePosition))
            {
                ReturnControlToLocal(0.5, 0.5);
            }
        };

        DragDrop.RequestHandoffToRemote += (nx, ny) =>
        {
            if (!_remoteOwnsCursor && Network.State == ConnectionState.Connected)
            {
                double entryNx = Layout.RemotePosition == RelativePosition.Right ? 0.02 :
                                 Layout.RemotePosition == RelativePosition.Left ? 0.98 : nx;
                double entryNy = Layout.RemotePosition == RelativePosition.Bottom ? 0.02 :
                                 Layout.RemotePosition == RelativePosition.Top ? 0.98 : ny;
                HandOffControlToRemote(entryNx, entryNy);
            }
        };
    }

    private void HandOffControlToRemote(double entryNx, double entryNy)
    {
        _remoteOwnsCursor = true;
        _remoteVirtualNx = entryNx;
        _remoteVirtualNy = entryNy;
        InputCapture.IsCapturingForRemote = true;

        _ = Network.SendAsync(Protocol.SerializeJson(
            MessageType.FocusSwitch,
            new FocusSwitchPayload(TargetOwnsCursor: true, entryNx, entryNy)));
    }

    private void ReturnControlToLocal(double localEntryNx, double localEntryNy)
    {
        _remoteOwnsCursor = false;
        InputCapture.IsCapturingForRemote = false;
        InputInjector.MoveMouseNormalized(localEntryNx, localEntryNy);

        if (Network.State == ConnectionState.Connected)
        {
            _ = Network.SendAsync(Protocol.SerializeJson(
                MessageType.FocusSwitch,
                new FocusSwitchPayload(TargetOwnsCursor: false, localEntryNx, localEntryNy)));
        }
    }

    private void OnNetworkMessageReceived(MessageType type, ReadOnlyMemory<byte> frame)
    {
        switch (type)
        {
            case MessageType.MouseMove:
            {
                var p = Protocol.DeserializeJson<MouseMovePayload>(frame.Span[1..]);
                InputInjector.MoveMouseNormalized(p.NormalizedX, p.NormalizedY, p.WheelDelta, p.HorizontalWheelDelta);
                break;
            }
            case MessageType.MouseClick:
            {
                var p = Protocol.DeserializeJson<MouseClickPayload>(frame.Span[1..]);
                InputInjector.SendMouseClick(p.Button, p.IsDown, p.NormalizedX, p.NormalizedY);
                break;
            }
            case MessageType.KeyEvent:
            {
                var p = Protocol.DeserializeJson<KeyEventPayload>(frame.Span[1..]);
                InputInjector.SendKeyEvent(p.VirtualKey, p.ScanCode, p.IsDown, p.IsExtended);
                break;
            }
            case MessageType.FocusSwitch:
            {
                var p = Protocol.DeserializeJson<FocusSwitchPayload>(frame.Span[1..]);
                if (p.TargetOwnsCursor)
                {
                    _remoteOwnsCursor = false;
                    InputCapture.IsCapturingForRemote = false;
                    InputInjector.MoveMouseNormalized(p.EntryNormalizedX, p.EntryNormalizedY);
                }
                break;
            }
            case MessageType.LayoutSync:
            {
                var p = Protocol.DeserializeJson<LayoutSyncPayload>(frame.Span[1..]);
                Layout.UpdateRemoteScreenSize(p.ScreenWidth, p.ScreenHeight);
                RelativePosition alignedPos = MachineLayout.Opposite(p.SenderSeesRemoteAt);
                if (Layout.RemotePosition != alignedPos)
                {
                    Layout.RemotePosition = alignedPos;
                    Settings.RemotePosition = alignedPos;
                    Settings.Save();
                }
                break;
            }
            case MessageType.ClipboardUpdate:
                ClipboardSync.HandleRemoteClipboardUpdate(frame.Span);
                break;
            case MessageType.FileTransferInit:
                FileTransfer.HandleFileTransferInit(frame.Span);
                break;
            case MessageType.FileChunk:
                FileTransfer.HandleFileChunk(frame);
                break;
            case MessageType.FileTransferComplete:
                FileTransfer.HandleFileTransferComplete(frame.Span);
                break;
            case MessageType.DragStart:
                DragDrop.HandleRemoteDragStart(frame.Span);
                break;
            case MessageType.DragDrop:
                DragDrop.HandleRemoteDragDrop(frame.Span);
                break;
            case MessageType.DragCancel:
                DragDrop.HandleRemoteDragCancel(frame.Span);
                break;
        }
    }

    public void Dispose()
    {
        DragDrop.Dispose();
        ClipboardSync.Dispose();
        InputCapture.Dispose();
        InputInjector.Dispose();
        Network.Dispose();
        Pairing.Dispose();
        KeyRotation.Dispose();
    }
}

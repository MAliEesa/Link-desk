# LinkDesk — Cross-Device Input & Native File Bridge

LinkDesk is a .NET 8 WPF Windows desktop application that lets one mouse and keyboard control two Windows machines seamlessly over a local network, with AES-256-GCM encrypted transport, clipboard sync, chunked file transfer, and native OLE drag-and-drop across screen edges.

## Solution Structure

- `LinkDesk.sln` / `LinkDesk/LinkDesk.csproj` (.NET 8 Windows, WPF + WinForms tray/screen integration)
- `LinkDesk/Models/AppSettings.cs` — Persisted machine name, ports, and layout configuration (`%AppData%\LinkDesk\settings.json`)
- `LinkDesk/Core/`
  - `Protocol.cs` — Length-prefixed binary/JSON wire protocol (`MouseMove`, `MouseClick`, `KeyEvent`, `ClipboardUpdate`, `FileChunk`, `DragStart`, `DragDrop`, `Heartbeat`, etc.)
  - `MachineLayout.cs` — Relative 2-machine positioning (`Left`, `Right`, `Top`, `Bottom`) and virtual desktop coordinate normalization
  - `KeyRotationService.cs` — Cryptographic key generator with automatic 3-minute rotation until paired, session locking, and HKDF/HMAC-SHA256 helpers
  - `PairingService.cs` — UDP LAN machine-name discovery and mutual HMAC-SHA256 challenge-response pairing
  - `NetworkManager.cs` — TCP listener/client, AES-256-GCM encrypted framing, heartbeats, and automatic reconnect
  - `InputCapture.cs` — Win32 `WH_MOUSE_LL` & `WH_KEYBOARD_LL` hooks + `Ctrl+Alt+Arrow` manual focus-switch hotkey
  - `InputInjector.cs` — Win32 `SendInput` mouse/keyboard injection across multi-monitor virtual desktops
  - `EdgeDetector.cs` — Screen-edge hand-off detection with cooldown hysteresis
  - `FileTransferService.cs` — Raw-byte 64 KB chunked file & folder transfer with SHA-256 integrity verification
  - `ClipboardSyncService.cs` — `AddClipboardFormatListener` text & file drop list sync
  - `DragDropBridge.cs` — Edge-catcher `IOleDropTarget` (sender) + STA `DoDragDrop` `IOleDropSource` (receiver)
  - `LinkDeskCoordinator.cs` — Wires all backend modules together
- `LinkDesk/UI/`
  - `FirstRunWindow.xaml(.cs)` — First-run machine naming prompt
  - `SettingsWindow.xaml(.cs)` — Machine name, masked/toggleable security key, peer pairing, draggable 2-machine layout picker, and transfer progress
  - `TrayIconManager.cs` — System tray icon with Open Settings, Disconnect, and Quit

## Building & Running

### Single-File Executable (No Visual Studio Required)

To build a runnable `.exe`, just double-click `build-exe.bat`. The final app will appear in the `Release-Build` folder as `LinkDesk.exe`.

### From Source / Visual Studio

1. Open `LinkDesk.sln` in **Visual Studio 2022** (with the **.NET Desktop Development** workload / .NET 8 SDK) or run:
   ```powershell
   dotnet build LinkDesk.sln
   ```
2. Run LinkDesk on both Windows machines (allow TCP port `48721` and UDP port `48722` in Windows Firewall on private networks).
3. On Machine A, name the PC and note the displayed security key.
4. On Machine B, enter Machine A's name (or IP) and the security key, then click **Connect**.
5. Drag the **Remote PC** tile in Settings to match your physical desk layout.

## License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

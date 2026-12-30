# LinkDesk — Cross-Device Input & Native File Bridge (Windows & Linux)

LinkDesk is a cross-platform **.NET 8 + Avalonia UI** desktop application that lets one mouse and keyboard control two machines (**Windows ↔ Windows**, **Linux ↔ Linux**, or **Windows ↔ Linux**) seamlessly over a local network, with AES-256-GCM encrypted transport, automatic rotating pairing keys, clipboard sync, chunked file transfer, and native drag-and-drop.

---

## Architecture

- **Shared Cross-Platform Core (`LinkDesk/Core/`)**:
  - `Protocol.cs` — Length-prefixed binary/JSON wire protocol (`MouseMove`, `MouseClick`, `KeyEvent`, `ClipboardUpdate`, `FileChunk`, `DragStart`, `DragDrop`, `Heartbeat`).
  - `MachineLayout.cs` & `EdgeDetector.cs` — 2-machine relative screen layout (`Left`, `Right`, `Top`, `Bottom`) and edge hand-off with hysteresis.
  - `KeyRotationService.cs` — Cryptographic `XXXX-XXXX-XXXX` key generator with 3-minute auto-rotation until paired, session locking, and HKDF/HMAC-SHA256 key derivation.
  - `PairingService.cs` & `NetworkManager.cs` — UDP LAN machine-name discovery, mutual HMAC-SHA256 pairing handshake, and AES-256-GCM encrypted TCP transport with heartbeats and auto-reconnect.
  - `FileTransferService.cs` — Raw-byte 64 KB chunked transfer for any file type or folder, with original filenames/extensions preserved and SHA-256 verification.
  - `KeyCodeMapper.cs` — Bidirectional Linux `evdev` ↔ Windows `VK_*` translation so mixed Windows/Linux sessions share identical keyboard behavior.
  - `PlatformAbstractions.cs` & `PlatformFactory.cs` — Clean `IInputCapture`, `IInputInjector`, `IClipboardSyncService`, `IDragDropBridge`, and `IScreenMetrics` interfaces selected automatically at startup.
- **Windows Backend (`LinkDesk/Platform/Windows/`)**:
  - `WindowsInputCapture.cs` (`WH_MOUSE_LL` / `WH_KEYBOARD_LL`), `WindowsInputInjector.cs` (`SendInput`), `WindowsClipboardService.cs` (`AddClipboardFormatListener`), `WindowsDragDropBridge.cs` (OLE `IDropTarget` + `DoDragDrop`).
- **Linux Backend (`LinkDesk/Platform/Linux/`)**:
  - `LinuxSessionDetector.cs` — Detects **X11** vs **Wayland** at startup.
  - `LinuxEvdevInputCapture.cs` — Reads `/dev/input/event*` via `evdev` (with `EVIOCGRAB` suppression when controlling the remote PC).
  - `LinuxXTestInputInjector.cs` (X11 via `libX11` + `libXtst`) and `LinuxUinputInjector.cs` (Wayland via `/dev/uinput`).
  - `LinuxClipboardService.cs` — Syncs text and `text/uri-list` files via `xclip` (X11) or `wl-copy`/`wl-paste` (Wayland).
  - `LinuxX11DragDropBridge.cs` (native XDND v5 protocol on X11) and `LinuxWaylandDragDropFallback.cs` (Wayland clipboard fallback).
- **Cross-Platform UI (`LinkDesk/UI/` & `App.axaml`)**:
  - Built with **Avalonia UI 11** (`FirstRunWindow`, `SettingsWindow`, and `TrayIconManager`) so the exact same UI compiles and runs natively on Windows and Linux.

---

## Windows Setup

### Option A: Use the Windows Installer Wizard
1. Build the single-file executable by double-clicking `build-exe.bat` (outputs `Release-Build\win-x64\LinkDesk.exe`).
2. Compile `installer\windows\LinkDesk.iss` with **Inno Setup 6** to generate `Release-Build\LinkDesk-Setup-x64.exe`.
3. Run `LinkDesk-Setup-x64.exe` and follow the Setup Wizard (**Next → Next → Install → Finish**), with Start Menu and optional Desktop shortcuts.

### Option B: Portable Single-File Executable (No Installer Required)
1. Double-click `build-exe.bat`.
2. Copy `Release-Build\win-x64\LinkDesk.exe` to any Windows 10/11 PC and double-click to run (the .NET 8 runtime is bundled inside).
3. Allow TCP port `48721` and UDP port `48722` in Windows Firewall on your private network.

---

## Linux Setup

### 1. Build & Package `.deb` Installer (Debian / Ubuntu)
On a Linux machine with the **.NET 8 SDK** and `dpkg-deb` installed:
```bash
chmod +x build-linux.sh installer/linux/build-deb.sh
./build-linux.sh
./installer/linux/build-deb.sh
```
This produces:
- Standalone single-file binary: `Release-Build/linux-x64/LinkDesk`
- Debian/Ubuntu installer: `Release-Build/linkdesk_1.0.0_amd64.deb`

Install the `.deb` package cleanly with:
```bash
sudo apt install ./Release-Build/linkdesk_1.0.0_amd64.deb
```
LinkDesk will appear in your Applications menu (`linkdesk.desktop`) and can also be launched via `linkdesk`.

### 2. Input Device Permissions (Required for `evdev` & `/dev/uinput`)
Linux requires read/write access to `/dev/input/event*` and `/dev/uinput` for global input capture and Wayland injection:
```bash
sudo usermod -aG input $USER
```
If `/dev/uinput` is restricted to `root`, add a udev rule so the `input` group can access it:
```bash
echo 'KERNEL=="uinput", GROUP="input", MODE="0660"' | sudo tee /etc/udev/rules.d/99-linkdesk-uinput.rules
sudo udevadm control --reload-rules && sudo udevadm trigger
```
Log out and log back in for group membership to take effect.

### 3. Firewall Ports
Allow TCP `48721` and UDP `48722` on your local network (e.g., `sudo ufw allow 48721/tcp && sudo ufw allow 48722/udp`).

---

## Platform Limitations (Wayland Drag-and-Drop)

- **Windows** supports full native cross-machine drag-and-drop via **OLE (`IDropTarget` / `DoDragDrop`)**.
- **Linux (X11)** supports full native cross-machine drag-and-drop via the **XDND v5** protocol.
- **Linux (Wayland)**: Wayland's compositor security model isolates pointer grabs and drag-and-drop surfaces per client, preventing any background application from intercepting an in-flight drag at a screen edge or synthesizing a cross-client native drag surface. When LinkDesk detects a Wayland session at startup, it **automatically enables a clipboard-based file transfer fallback**:
  - Files dragged toward the edge from Windows or Linux X11 are transferred over the encrypted link, verified via SHA-256, and automatically placed on the Wayland clipboard (`text/uri-list` via `wl-copy`) so you can immediately press `Ctrl+V` in any Wayland folder or app.
  - Outgoing file transfers from Wayland work seamlessly via `Ctrl+C` (synced to Windows/X11) and `Ctrl+V`.

---

## Automated Cloud Builds (GitHub Actions)

Builds also run automatically via **GitHub Actions** on every push to `main` (and can be triggered manually via `workflow_dispatch`). After a run completes, you can download the pre-built `LinkDesk.exe` (Windows) and `LinkDesk` binary + `.deb` package (Linux) directly from the repository's **Actions** tab under the latest workflow run's **Artifacts** section.

---

## License

This project is licensed under the MIT License — see the [LICENSE](LICENSE) file for details.

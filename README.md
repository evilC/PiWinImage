# PiWinImage

A prototype Windows host and Linux UI for a Raspberry Pi SD-card imaging app.
This is **not yet an imaging tool**: it only lists WSL 2 instances and checks
Linux prerequisites. It does not install packages, attach USB devices, or read
or write SD cards.

## Run the prototype

Requirements: Windows, WSL 2 with Ubuntu, the .NET 10 SDK, and the WebView2
runtime. The Windows host uses WinUI 3 and an app-local Windows App SDK. The
published Linux app includes its own runtime; no .NET installation inside
Ubuntu is needed. The current development build targets x64.

From the repository root in PowerShell:

```powershell
dotnet publish .\src\PiWinImage.Linux\PiWinImage.Linux.csproj --configuration Debug --runtime linux-x64 --self-contained true --output .\artifacts\linux-x64
dotnet build .\src\PiWinImage.Windows\PiWinImage.Windows.csproj -p:Platform=x64
.\src\PiWinImage.Windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\PiWinImage.Windows.exe
```

Select an Ubuntu WSL 2 instance and click **Connect**. The Linux app runs as
that instance's default user and serves the read-only UI on loopback. Click
**Disconnect** to stop its service without closing the Windows host; to switch
instances, disconnect, select another instance, and connect again. The service
is also stopped when the host closes. A per-launch token protects the local
service. This is a prototype, not a security boundary or a finished deployment
design.

The Windows host can identify a USB card reader by asking you to safely eject
one of its mounted cards. It saves the reader's Bus ID and VID/PID in
`%LOCALAPPDATA%\PiWinImage\settings.json`. **Force-bind reader** checks that the
device still matches the saved VID/PID and that none of its volumes are mounted
in Windows before requesting administrator approval to bind it with usbipd.
**Restore Windows access** removes that binding. Binding does not yet attach
the reader to WSL. The button changes with the reader's current state; use
the reader's **Refresh** button after changes made in another application.
Binding actions are unavailable if the state cannot be verified or the reader
is attached. Identify another reader after restoring Windows access to the
configured reader.

USB reader discovery and binding require usbipd-win to be installed. Binding
is a system-level operation; the app asks for administrator approval only when
binding or restoring Windows access.

The selected instance and optional **Connect automatically at startup** setting
are saved in `%LOCALAPPDATA%\PiWinImage\settings.json`. If the saved instance
is unavailable, select one manually; the app will not auto-connect to another.
At startup, the reader state is checked in parallel with WSL discovery and
auto-connect.

The Linux publish lives on Windows storage in `artifacts`, not in the WSL
virtual disk. No backups or large staging files are created by the prototype.
Build and publish output can be regenerated and is not committed.

## Development

Open the repository in Windows VS Code and press **F5** with the **Windows
host** launch configuration selected. It builds the Windows host, publishes the
Linux app to the Windows `artifacts` folder, and starts the Windows debugger.
The host runs the published Linux executable in the selected instance.
Single-window remote debugging of the Linux process is still to be configured
and verified.

To run the Linux service smoke test against an existing WSL instance:

```powershell
.\tests\Smoke-LinuxService.ps1 -Distro Ubuntu
```

It uses an isolated process with an empty `PATH` to check missing-dependency
reporting and local-service access controls; it does not install software.

The intended next steps are a fresh Ubuntu WSL 2 test instance, an opt-in
dependency installer, and safe virtual-disk tests. Existing CLI backups are
intended to be supported, but backup and restore are not implemented yet.

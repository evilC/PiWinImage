# PiWinImage

A prototype Windows host and Linux UI for a Raspberry Pi SD-card imaging app.
It can create and restore partition backups. It does not install packages.

## Run the prototype

Requirements: Windows, WSL 2 with Ubuntu, the .NET 10 SDK, and the WebView2
runtime. The Windows host uses WinUI 3 and an app-local Windows App SDK. The
published Linux app includes its own runtime; no .NET installation inside
Ubuntu is needed. The current development build targets x64.

From the repository root in PowerShell:

```powershell
dotnet publish .\src\PiWinImage.Linux\PiWinImage.Linux.csproj --configuration Debug --runtime linux-x64 --self-contained true --output .\artifacts\linux-x64
dotnet build .\src\PiWinImage.Windows\PiWinImage.Windows.csproj -p:Platform=x64
.\src\PiWinImage.Windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\PiWinImage.exe
```

The app opens on **Backup**; **Restore** shares its reader and saved locations.
Use **Card Reader** to set up the reader and **WSL Instance**
to select and connect the Linux instance and view Linux prerequisites.
Use **Refresh information** on that tab to recheck prerequisites.

On **WSL Instance**, select an Ubuntu WSL 2 instance and click **Connect**. The Linux app runs as
that instance's default user and serves the read-only UI on loopback. Click
**Disconnect** to stop its service without closing the Windows host; to switch
instances, disconnect, select another instance, and connect again. The service
is also stopped when the host closes. A per-launch token protects the local
service. This is a prototype, not a security boundary or a finished deployment
design.

The Windows host can identify a USB card reader by asking you to safely eject
one of its mounted cards. It saves the reader's Windows device instance ID and
VID/PID in `%LOCALAPPDATA%\PiWinImage\settings.json` and looks up its current
Bus ID through usbipd. Older settings without an instance ID require the reader
to be identified again. **Bind** checks that the device still matches the saved
identity and that none of its volumes are mounted
in Windows before requesting administrator approval to bind it with usbipd.
**Unbind** removes that binding. Binding alone does not attach
the reader to WSL. The button changes with the reader's current state; use
the reader's **Refresh** button after changes made in another application.
Binding actions are unavailable if the state cannot be verified or the reader
is attached. Identify another reader after restoring Windows access to the
configured reader.

With the reader force-bound and the Linux service connected, **Attach** keeps
the reader attached to WSL and displays all slots and their partition metadata
using `lsblk`. Linux `udevadm` events trigger updates when a card or reader
changes; there is no periodic polling, and some readers or drivers may not
emit events for every swap. The displayed information is a snapshot, not proof
of a card's identity, and slots can appear progressively as the reader is
enumerated. Filesystem details may be unknown if the Linux user lacks
device read permission. Inspection does not mount or write to cards. WSL and other
software may access an attached device, which is visible across WSL 2 instances.
Choose a card when multiple slots contain cards; a single card is selected
automatically. Each reported partition has an inclusion checkbox, checked by
default. A completed backup retains the selection if no reader change was
detected. Card and partition selections reset when the display is refreshed,
such as after a detected card change.

For a backup, use **+** to save a named parent folder or select **None
(This PC)** to browse without one. The selected parent is remembered between
launches. **Choose folder...** opens a Save As dialog
at the saved parent (or initially at This PC): navigate to a parent and enter
the new backup folder name in **File name**. Click an existing folder to copy
its name into that field, then edit it for the new backup. Windows may remember
the last visited folder when no parent is selected. Selecting a destination
does not create it or start a backup. Saved locations can be removed with **-**
without deleting their folders.

Open **Restore** to choose an existing backup folder using a folder picker.
The same saved parent locations are available on both tabs. The selected
folder must contain `manifest.txt`, `partitions.sfdisk`, and `SHA256SUMS`, and
must not contain `INCOMPLETE.txt`. The Linux service reads this metadata and
displays the preview; a folder can be chosen before connecting to WSL, but
cannot be inspected until connected. The preview is only an initial check;
backup images are verified when a restore is started.
Restore also requires `blockdev`, `partprobe`, `udevadm`, and `sync`. On Ubuntu,
`partprobe` is provided by the `parted` package (`sudo apt install parted`).
The backup table shows the saved partition layout; partitions with images are
selectable, while partitions without images are disabled. The destination card
appears below it in the same scrollable view, without partition-selection checkboxes.

To restore, select the images and attach exactly one destination card.
**Restore selected partitions** asks for confirmation before replacing the
entire destination partition table. All existing data on the card must be
considered lost, including data in unchecked partitions. The worker verifies
selected image checksums before writing and refuses a destination smaller than
the original card. Initially, only DOS/MBR backups and cards with 512-byte
logical sectors are supported. The original layout and filesystem sizes are
recreated: no shrinking or expansion is performed. A cancelled or failed restore
can leave the card incomplete and unusable. Do not change the backup files or
remove the card during a restore.

With exactly one card in the reader, select the partitions and a new local
Windows destination, then choose **Back up selected partitions**. The Linux
backup worker runs as root in the selected WSL instance; the web service
continues to run as the default user. It checks the reader, partition geometry,
and mount state before imaging, and rechecks the source during and after the
backup. It writes the CLI-style partition table, partclone images, manifest,
and checksums directly to the chosen Windows folder. Only selected partitions
are imaged; the partition table still describes the entire card. Required
Linux tools include `sfdisk`, `lsblk`, `blkid`, `zstd`, and the appropriate
`partclone` filesystem tools. Unsupported filesystems are rejected.

Cancel a running backup with **Cancel backup**. A failed or cancelled backup
is left in place for inspection and normally contains `INCOMPLETE.txt`; do not
restore it. Older CLI restore scripts do not check for this marker. The app
does not overwrite an existing destination. Reader event monitoring and
metadata checks reduce risk but cannot prove physical card identity or prevent
other software from changing the device while a backup is running.

The configured reader is left attached when the service disconnects or the app
closes. On reconnect, the app assumes that the same attached instance ID and
VID/PID belong to it, but verifies the Linux reader mapping; ambiguous matches are
rejected. **Detach** rechecks the reader and refuses to detach if a filesystem
is reported mounted in the service's Linux mount namespace or its connection
cannot be verified. The **Card Reader** tab offers a confirmation-protected
recovery action; forcing detach can interrupt other processes and cause data
loss. There is no OS-enforced exclusive reader ownership, so external
attachment changes or I/O can still race with checks.

USB reader discovery and binding require usbipd-win to be installed. Binding
is a system-level operation; the app asks for administrator approval only when
binding or restoring Windows access.

The selected instance and optional **Connect automatically at startup** setting
are saved in `%LOCALAPPDATA%\PiWinImage\settings.json`. If the saved instance
is unavailable, select one manually; the app will not auto-connect to another.
At startup, the reader state is checked in parallel with WSL discovery and
auto-connect.

The Linux publish lives on Windows storage in `artifacts`, not in the WSL
virtual disk.
Build and publish output can be regenerated and is not committed.
Each connection uses a separate temporary copy of the Linux publish so WSL
cannot reuse an older mapped assembly. The copy is removed after a clean
shutdown; a forced stop can leave it under `%TEMP%\PiWinImage`.
Starting a service stops any existing PiWinImage service in the selected WSL
instance and waits for it to exit. Per-instance locks prevent concurrent
startups from leaving multiple services running. The Linux service also watches
its Windows host connection and exits when that connection closes.

## Development

Open the repository in Windows VS Code and press **F5** with one of these launch
configurations selected:

- **Debug (rebuild both)** builds the Windows host and publishes Linux.
- **Debug (rebuild Linux only)** publishes Linux and uses the existing Windows
  build. Run the full configuration first and after changing Windows code.

Both publish the Linux app to the Windows `artifacts` folder and start the Windows debugger.
The host runs a temporary copy of the published Linux executable in the selected instance.
Single-window remote debugging of the Linux process is still to be configured
and verified.

To make a standalone x64 release folder, run **Tasks: Run Task** in VS Code and
select **package release**. Start `artifacts\release\PiWinImage.exe`
directly; it does not build on startup or require the .NET SDK. The adjacent
`linux-x64` folder is required and can be copied with the Windows files. This is
a portable folder, not an installer. Windows, WSL 2 with Ubuntu, WebView2, and
usbipd-win are still required. Each packaging run publishes into a fresh folder
and retains the previous release as `artifacts\release-previous-<id>`; delete
old releases manually when they are no longer needed. Close the app and any
command windows opened in its folder before packaging again.

To run the Linux service smoke test against an existing WSL instance:

```powershell
.\tests\Smoke-LinuxService.ps1 -Distro Ubuntu
```

It uses an isolated process with an empty `PATH` to check missing-dependency
reporting and local-service access controls; it does not install software.

To test service replacement, singleton locking, and host-disconnect cleanup
without changing the reader:

```powershell
.\tests\Smoke-LinuxInstance.ps1 -Distro Ubuntu
```

To test device event parsing and monitor failures without a reader:

```powershell
dotnet run --project .\tests\DeviceMonitorTests\DeviceMonitorTests.csproj
dotnet run --project .\tests\DeviceMonitorTests\DeviceMonitorTests.csproj -- --wsl Ubuntu
```

The second command also starts and stops a real WSL event monitor, without
attaching or changing devices.

To test the backup worker using disposable filesystem image files (requires
`sfdisk`, `mkfs.ext4`, `debugfs`, `partclone.ext4`, and `zstd` in WSL):

```powershell
dotnet publish .\tests\BackupWorkerTests\BackupWorkerTests.csproj -r linux-x64 --self-contained true -o .\tests\BackupWorkerTests\bin\linux-test
$testBinary = wsl.exe -d Ubuntu --exec wslpath -u (Resolve-Path .\tests\BackupWorkerTests\bin\linux-test\BackupWorkerTests).Path
wsl.exe -d Ubuntu --exec $testBinary
.\tests\Smoke-BackupWorker.ps1 -Distro Ubuntu
```

The smoke test uses the published app in `artifacts\linux-x64` and checks
backup and restore worker startup as WSL root, without writing to a card.

The intended next steps include a fresh Ubuntu WSL 2 test instance, an opt-in
dependency installer, and restore support for existing CLI backups.

$ErrorActionPreference = 'Stop'

function usbipd {
    $global:LASTEXITCODE = 0
    @'
Connected:
BUSID  VID:PID    DEVICE                                                        STATE
6-3    21c4:b060  USB Mass Storage Device                                       Shared (forced)
6-4    05e3:0764  USB Mass Storage Device                                       Not shared
1-1    abcd:1234  A Shared Device                                               Shared
1-2    abcd:5678  Another USB Device                                            Attached

Persisted:
GUID                                  DEVICE
'@ -split "`n"
}

function Get-PnpDevice { @() }
function Get-Disk { @() }
function Get-CimInstance { @() }

$json = & "$PSScriptRoot\..\src\PiWinImage.Windows\UsbDeviceSnapshot.ps1"
$snapshot = $json | ConvertFrom-Json
$expected = @{
    '6-3' = 'Shared (forced)'
    '6-4' = 'Not shared'
    '1-1' = 'Shared'
    '1-2' = 'Attached'
}
if ($snapshot.Devices.Count -ne $expected.Count) {
    throw "Expected $($expected.Count) devices; got $($snapshot.Devices.Count)."
}
foreach ($device in $snapshot.Devices) {
    if (-not $expected.ContainsKey($device.BusId) -or $device.State -cne $expected[$device.BusId]) {
        throw "Unexpected device state: $($device.BusId) = $($device.State)"
    }
}
if ($snapshot.MappingErrors.Count -ne 0) {
    throw "Unexpected mapping errors: $($snapshot.MappingErrors -join ', ')"
}
Write-Output 'USB device snapshot parsing test passed.'

$global:PiWinImageTestDiskState = 'No Media'
$global:PiWinImageTestErrorCategory = [System.Management.Automation.ErrorCategory]::ObjectNotFound
$global:PiWinImageTestDriveId = 'USBSTOR\DISK\TEST'

function Get-PnpDevice {
    [pscustomobject]@{
        InstanceId = 'USB\VID_21C4&PID_B060\TEST'
        FriendlyName = 'USB Mass Storage Device'
    }
}
function Get-PnpDeviceProperty {
    param($InstanceId, $KeyName)
    if ($KeyName -eq 'DEVPKEY_Device_LocationInfo') {
        return [pscustomobject]@{ Data = 'Port_#0003.Hub_#0006' }
    }
    return [pscustomobject]@{ Data = 'USB\VID_21C4&PID_B060\TEST' }
}
function Get-Disk {
    [CmdletBinding()]
    param($Number)
    [pscustomobject]@{
        Number = 5
        BusType = 'USB'
        OperationalStatus = $global:PiWinImageTestDiskState
        NumberOfPartitions = 0
    }
}
function Get-CimInstance {
    [CmdletBinding()]
    param($ClassName, $Filter)
    [pscustomobject]@{
        Index = 5
        PNPDeviceID = if ($Filter) { $global:PiWinImageTestDriveId } else { 'USBSTOR\DISK\TEST' }
        Partitions = 1
    }
}
function Get-Partition {
    [CmdletBinding()]
    param($DiskNumber)
    $exception = [InvalidOperationException]::new('Partition lookup failed')
    $record = [System.Management.Automation.ErrorRecord]::new(
        $exception, 'PartitionLookupFailed', $global:PiWinImageTestErrorCategory, $DiskNumber)
    $PSCmdlet.ThrowTerminatingError($record)
}

$snapshot = (& "$PSScriptRoot\..\src\PiWinImage.Windows\UsbDeviceSnapshot.ps1") | ConvertFrom-Json
$reader = @($snapshot.Devices | Where-Object { $_.BusId -eq '6-3' })[0]
if ($snapshot.MappingErrors.Count -ne 0 -or $reader.Disks.Count -ne 1 -or $reader.Disks[0].Volumes.Count -ne 0) {
    throw "An ejected card with a stale partition count must produce an empty reader slot: $($snapshot | ConvertTo-Json -Depth 8 -Compress)"
}

foreach ($scenario in @('disk still has media', 'different disk', 'unrelated error')) {
    $global:PiWinImageTestDiskState = if ($scenario -eq 'disk still has media') { 'Online' } else { 'No Media' }
    $global:PiWinImageTestDriveId = if ($scenario -eq 'different disk') { 'USBSTOR\DISK\OTHER' } else { 'USBSTOR\DISK\TEST' }
    $global:PiWinImageTestErrorCategory = if ($scenario -eq 'unrelated error') {
        [System.Management.Automation.ErrorCategory]::PermissionDenied
    } else {
        [System.Management.Automation.ErrorCategory]::ObjectNotFound
    }
    $snapshot = (& "$PSScriptRoot\..\src\PiWinImage.Windows\UsbDeviceSnapshot.ps1") | ConvertFrom-Json
    if ($snapshot.MappingErrors.Count -eq 0) {
        throw "Partition lookup failure must remain visible for: $scenario."
    }
}
Remove-Variable -Scope Global -Name PiWinImageTestDiskState, PiWinImageTestErrorCategory, PiWinImageTestDriveId
Write-Output 'USB ejected-card discovery tests passed.'

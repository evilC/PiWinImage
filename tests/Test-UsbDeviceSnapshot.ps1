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

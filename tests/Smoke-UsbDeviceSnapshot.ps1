$ErrorActionPreference = 'Stop'

function usbipd {
    $global:LASTEXITCODE = 0
    '{"Devices":[{"BusId":"5-3","InstanceId":"USB\\VID_21C4&PID_B060\\ONE","Description":"Reader","IsForced":true,"PersistedGuid":"11111111-1111-1111-1111-111111111111","ClientIPAddress":null},{"BusId":"6-2","InstanceId":"USB\\VID_21C4&PID_B060\\TWO","Description":"Attached","IsForced":true,"PersistedGuid":"22222222-2222-2222-2222-222222222222","ClientIPAddress":"127.0.0.1"},{"BusId":null,"InstanceId":"USB\\VID_21C4&PID_B060\\MISSING","PersistedGuid":"33333333-3333-3333-3333-333333333333"}]}'
}
function Get-PnpDevice { @() }
function Get-Disk { @() }
function Get-CimInstance { @() }

$snapshot = & (Join-Path $PSScriptRoot '..\src\PiWinImage.Windows\UsbDeviceSnapshot.ps1') | ConvertFrom-Json
if ($snapshot.MappingErrors.Count -ne 0 -or $snapshot.Devices.Count -ne 2) {
    throw 'Disconnected entries must be ignored and connected entries must be reported.'
}
$forced = @($snapshot.Devices | Where-Object { $_.InstanceId -eq 'USB\VID_21C4&PID_B060\ONE' })
$attached = @($snapshot.Devices | Where-Object { $_.InstanceId -eq 'USB\VID_21C4&PID_B060\TWO' })
if ($forced.Count -ne 1 -or $forced[0].BusId -ne '5-3' -or $forced[0].State -ne 'Shared (forced)' -or
    $attached.Count -ne 1 -or $attached[0].BusId -ne '6-2' -or $attached[0].State -ne 'Attached') {
    throw 'usbipd instance identities and binding states must survive without present PnP devices.'
}
Write-Output 'USB device snapshot tests passed.'

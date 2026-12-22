$ErrorActionPreference = 'Stop'

function Get-UsbAncestor {
    param([string]$InstanceId)

    $currentId = $InstanceId
    for ($depth = 0; $depth -lt 16 -and $currentId; $depth++) {
        if ($currentId -match '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\') {
            return $currentId
        }

        $parent = Get-PnpDeviceProperty -InstanceId $currentId -KeyName DEVPKEY_Device_Parent -ErrorAction SilentlyContinue
        if ($null -eq $parent -or $null -eq $parent.Data) {
            return $null
        }
        $currentId = [string]$parent.Data
    }

    return $null
}

$usbipdOutput = @(& usbipd list 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "usbipd list failed: $($usbipdOutput -join [Environment]::NewLine)"
}

$usbipdDevices = @{}
$mappingErrors = [System.Collections.Generic.List[string]]::new()
foreach ($line in $usbipdOutput) {
    if ([string]$line -match '^\s*(?<busId>\d+-[\d.]+)\s+(?<vidPid>[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4})\s+(?<description>.+?)\s+(?<state>Not shared|Shared(?: \(forced\))?|Attached)\s*$') {
        $busId = $Matches.busId
        $usbipdDevices[$busId] = [pscustomobject]@{
            BusId = $busId
            VidPid = $Matches.vidPid.ToUpperInvariant()
            Description = $Matches.description.Trim()
            State = $Matches.state
            InstanceId = $null
            IsMassStorage = $false
            Disks = [System.Collections.Generic.List[object]]::new()
        }
    }
}

$pnpUsbDevices = @(Get-PnpDevice -Class USB -PresentOnly)
$pnpByInstanceId = @{}
foreach ($pnpDevice in $pnpUsbDevices) {
    if ($pnpDevice.InstanceId -notmatch '^USB\\VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})\\') {
        continue
    }
    $vidPid = "$($Matches.vid):$($Matches.pid)"

    $location = Get-PnpDeviceProperty -InstanceId $pnpDevice.InstanceId -KeyName DEVPKEY_Device_LocationInfo -ErrorAction SilentlyContinue
    if ($null -eq $location -or [string]$location.Data -notmatch 'Port_#(?<port>\d+)\.Hub_#(?<hub>\d+)') {
        if ($pnpDevice.FriendlyName -match 'Mass Storage') {
            $mappingErrors.Add("Could not determine the USB location for '$($pnpDevice.FriendlyName)'.")
        }
        continue
    }

    $busId = "$([int]$Matches.hub)-$([int]$Matches.port)"
    if (-not $usbipdDevices.ContainsKey($busId)) {
        continue
    }

    $device = $usbipdDevices[$busId]
    if ($device.VidPid -ne $vidPid) {
        continue
    }
    $device.InstanceId = $pnpDevice.InstanceId
    $device.IsMassStorage = $pnpDevice.FriendlyName -match 'Mass Storage'
    $pnpByInstanceId[$pnpDevice.InstanceId] = $device
}

$usbDiskNumbers = @{}
foreach ($usbDisk in @(Get-Disk | Where-Object { [string]$_.BusType -eq 'USB' })) {
    $usbDiskNumbers[[string]$usbDisk.Number] = $true
}
$mappedUsbDiskNumbers = @{}
foreach ($disk in @(Get-CimInstance Win32_DiskDrive)) {
    if (-not $usbDiskNumbers.ContainsKey([string]$disk.Index)) {
        continue
    }

    $mappedUsbDiskNumbers[[string]$disk.Index] = $true
    $usbAncestor = Get-UsbAncestor -InstanceId $disk.PNPDeviceID
    if (-not $usbAncestor) {
        $mappingErrors.Add("Could not map USB disk $($disk.Index) to its parent device.")
        continue
    }
    if (-not $pnpByInstanceId.ContainsKey($usbAncestor)) {
        $mappingErrors.Add("Could not map USB disk $($disk.Index) to a usbipd Bus ID.")
        continue
    }

    $device = $pnpByInstanceId[$usbAncestor]
    if ([int]$disk.Partitions -eq 0) {
        $partitions = @()
    }
    else {
        try {
            $partitions = @(Get-Partition -DiskNumber $disk.Index -ErrorAction Stop)
        }
        catch {
            $partitionError = $_
            $emptyReaderSlot = $false
            if ($partitionError.CategoryInfo.Category -eq [System.Management.Automation.ErrorCategory]::ObjectNotFound) {
                try {
                    $currentDisk = @(Get-Disk -Number $disk.Index -ErrorAction Stop)
                    $currentDrive = @(Get-CimInstance Win32_DiskDrive -Filter "Index = $([int]$disk.Index)" -ErrorAction Stop)
                    $emptyReaderSlot = $currentDisk.Count -eq 1 -and $currentDrive.Count -eq 1 -and
                        [string]$currentDisk[0].BusType -eq 'USB' -and
                        @($currentDisk[0].OperationalStatus) -contains 'No Media' -and
                        [int]$currentDisk[0].NumberOfPartitions -eq 0 -and
                        [string]$currentDrive[0].PNPDeviceID -eq [string]$disk.PNPDeviceID
                }
                catch {
                    $mappingErrors.Add("Could not verify USB disk $($disk.Index) after a partition lookup failed: $($_.Exception.Message)")
                    continue
                }
            }
            if (-not $emptyReaderSlot) {
                $mappingErrors.Add("Could not inspect partitions on USB disk $($disk.Index): $($partitionError.Exception.Message)")
                continue
            }
            $partitions = @()
        }
    }
    $diskVolumes = [System.Collections.Generic.List[object]]::new()

    foreach ($partition in $partitions) {
        try {
            $volumes = @(Get-Volume -Partition $partition -ErrorAction Stop)
        }
        catch {
            $mappingErrors.Add("Could not inspect volumes on USB disk $($disk.Index), partition $($partition.PartitionNumber): $($_.Exception.Message)")
            continue
        }
        foreach ($volume in $volumes) {
            $mountPaths = @($partition.AccessPaths | Where-Object {
                $_ -and $_ -notmatch '^\\\\\?\\Volume\{'
            })
            if ($volume.DriveLetter) {
                $mountPaths += "$($volume.DriveLetter):\"
            }
            $mountPaths = @($mountPaths | Sort-Object -Unique)
            $isMounted = -not [string]::IsNullOrWhiteSpace([string]$volume.FileSystem) -or $mountPaths.Count -gt 0

            $volumeId = [string]$volume.Path
            if (-not $volumeId) {
                $volumeId = "$($disk.Index):$($partition.PartitionNumber)"
            }

            $diskVolumes.Add([pscustomobject]@{
                Id = $volumeId
                DriveLetter = if ($volume.DriveLetter) { [string]$volume.DriveLetter } else { $null }
                FileSystem = [string]$volume.FileSystem
                Label = [string]$volume.FileSystemLabel
                MountPaths = $mountPaths
                IsMounted = $isMounted
            })
        }
    }

    $device.IsMassStorage = $true
    $device.Disks.Add([pscustomobject]@{
        Number = [int]$disk.Index
        DeviceInstanceId = [string]$disk.PNPDeviceID
        Volumes = @($diskVolumes)
    })
}

foreach ($diskNumber in $usbDiskNumbers.Keys) {
    if (-not $mappedUsbDiskNumbers.ContainsKey($diskNumber)) {
        $mappingErrors.Add("Could not inspect USB disk $diskNumber.")
    }
}

$result = @($usbipdDevices.Values | Sort-Object BusId)
ConvertTo-Json -InputObject ([pscustomobject]@{
    Devices = $result
    MappingErrors = @($mappingErrors)
}) -Depth 8 -Compress

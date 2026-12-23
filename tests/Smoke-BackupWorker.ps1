param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$Distro,
    [string]$Binary = (Join-Path $PSScriptRoot '..\artifacts\linux-x64\PiWinImage.Linux')
)

$ErrorActionPreference = 'Stop'
$binaryPath = (Resolve-Path -LiteralPath $Binary).Path
$destination = Join-Path ([IO.Path]::GetTempPath()) ("piwinimage-backup-smoke-" + [Guid]::NewGuid().ToString('N'))

function Start-Worker([string]$Job = 'backup') {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = 'wsl.exe'
    $info.Arguments = "-d $Distro -u root -- sh -s"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['PIWINIMAGE_LINUX_APP'] = $binaryPath
    $info.EnvironmentVariables['PIWINIMAGE_BACKUP_DESTINATION'] = $destination
    $info.EnvironmentVariables['PIWINIMAGE_RESTORE_SOURCE'] = $destination
    $wslEnv = $info.EnvironmentVariables['WSLENV']
    $info.EnvironmentVariables['WSLENV'] = "$wslEnv`:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_BACKUP_DESTINATION/p:PIWINIMAGE_RESTORE_SOURCE/p".TrimStart(':')
    $process = [Diagnostics.Process]::Start($info)
    $process.StandardInput.Write("exec `"`$PIWINIMAGE_LINUX_APP`" --$Job-job`n")
    $process.StandardInput.Flush()
    $read = $process.StandardOutput.ReadLineAsync()
    if (-not $read.Wait(30000) -or $read.Result -ne "PIWINIMAGE_$($Job.ToUpperInvariant())_READY") {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
        throw 'Backup worker did not report readiness.'
    }
    return $process
}

$process = $null
try {
    $process = Start-Worker
    $process.StandardInput.Write("{`"VidPid`":`"0000:0000`",`"Before`":[],`"ReaderPath`":`"/not-a-reader`",`"UsbAddress`":`"1:2`",`"DiskPath`":`"/not-a-disk`",`"DiskSize`":1,`"PartitionTable`":`"dos`",`"Partitions`":[]}`n")
    $process.StandardInput.Flush()
    if (-not $process.WaitForExit(30000)) { throw 'Worker did not reject the request while input was open.' }
    $errorText = $process.StandardError.ReadToEnd()
    if ($process.ExitCode -ne 1 -or $errorText -notmatch 'Select at least one distinct partition') {
        throw "Unexpected worker result: $($process.ExitCode) $errorText"
    }
    $process.Dispose()
    $process = Start-Worker
    $process.StandardInput.Write("{`"VidPid`":`"0000:0000`",`"Before`":[],`"ReaderPath`":`"/not-a-reader`",`"UsbAddress`":`"1:2`",`"DiskPath`":`"/not-a-disk`",`"DiskSize`":1,`"PartitionTable`":`"dos`",`"Partitions`":[{`"Path`":`"/not-a-partition`",`"Size`":1,`"Start`":1,`"FsType`":`"ext4`",`"Uuid`":null}]}`n")
    $process.StandardInput.Close()
    if (-not $process.WaitForExit(10000)) { throw 'Worker did not stop after host input closed.' }
    if ($process.ExitCode -ne 1) { throw 'Worker did not report an unsuccessful cancelled job.' }
    if (Test-Path -LiteralPath $destination) { throw 'The worker unexpectedly created a backup destination.' }
    $process.Dispose()
    $process = Start-Worker 'restore'
    $process.StandardInput.Write("{`"VidPid`":`"0000:0000`",`"Before`":[],`"ReaderPath`":`"/not-a-reader`",`"UsbAddress`":`"1:2`",`"DiskPath`":`"/not-a-disk`",`"DiskSize`":1,`"PartitionTable`":`"dos`",`"ExistingPartitions`":[],`"Partitions`":[]}`n")
    $process.StandardInput.Flush()
    if (-not $process.WaitForExit(30000)) { throw 'Restore worker did not reject the request.' }
    $errorText = $process.StandardError.ReadToEnd()
    if ($process.ExitCode -ne 1 -or $errorText -notmatch 'at least one distinct partition image') {
        throw "Unexpected restore worker result: $($process.ExitCode) $errorText"
    }
    'Backup and restore worker handshake and disconnect tests passed.'
}
finally {
    if ($null -ne $process) {
        if (-not $process.HasExited) {
            $process.StandardInput.Close()
            if (-not $process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
        }
        $process.Dispose()
    }
}

param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$Distro
)

$ErrorActionPreference = 'Stop'
$id = [Guid]::NewGuid().ToString('N')
$directory = Join-Path ([IO.Path]::GetTempPath()) "piwinimage-instance-$id"
$linuxHome = "/tmp/piwinimage-instance-$id"
$source = (Resolve-Path (Join-Path $PSScriptRoot '..\artifacts\linux-x64')).Path
$instances = [Collections.Generic.List[object]]::new()

function Start-TestService {
    param([switch]$ExpectLockFailure)
    $token = [Guid]::NewGuid().ToString('N')
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = 'wsl.exe'
    $info.Arguments = "-d $Distro -- sh -s"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $binary = Join-Path $directory 'PiWinImage.Linux'
    $info.EnvironmentVariables['PIWINIMAGE_LINUX_APP'] = $binary
    $info.EnvironmentVariables['PIWINIMAGE_COORDINATOR'] = (Join-Path $directory 'PiWinImage.Start')
    $info.EnvironmentVariables['PIWINIMAGE_PUBLISHED_APP'] = if ($ExpectLockFailure) { "$binary-other" } else { $binary }
    $info.EnvironmentVariables['PIWINIMAGE_DEPLOYMENT_ROOT'] = $directory
    $info.EnvironmentVariables['PIWINIMAGE_TEST_HOME'] = $linuxHome
    $info.EnvironmentVariables['PIWINIMAGE_TOKEN'] = $token
    $wslEnv = $info.EnvironmentVariables['WSLENV']
    $info.EnvironmentVariables['WSLENV'] = "$wslEnv`:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_COORDINATOR/p:PIWINIMAGE_PUBLISHED_APP/p:PIWINIMAGE_DEPLOYMENT_ROOT/p:PIWINIMAGE_TEST_HOME:PIWINIMAGE_TOKEN".TrimStart(':')
    $process = [Diagnostics.Process]::Start($info)
    $instance = [PSCustomObject]@{
        Process = $process
        Token = $token
        Port = 0
        LinuxPid = 0
        Error = $process.StandardError.ReadToEndAsync()
    }
    $instances.Add($instance)
    $process.StandardInput.Write("HOME=`"`$PIWINIMAGE_TEST_HOME`" exec `"`$PIWINIMAGE_COORDINATOR`" --start-service`n")
    $process.StandardInput.Flush()
    while ($true) {
        $read = $process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait(45000)) { throw 'Linux service did not start within 45 seconds.' }
        $line = $read.Result
        if ($null -eq $line) {
            $errorText = $instance.Error.Result
            if ($ExpectLockFailure -and $errorText -match 'Another PiWinImage service is still running') { return $instance }
            throw "Linux service exited: $errorText"
        }
        if ($line -match '^PIWINIMAGE_PROCESS:(\d+)$') { $instance.LinuxPid = [int]$Matches[1] }
        if ($line -match '^PIWINIMAGE_READY:(\d+)$') {
            $instance.Port = [int]$Matches[1]
            if ($ExpectLockFailure) { throw 'A second service started while the running lock was held.' }
            break
        }
    }
    $null = $process.StandardOutput.ReadToEndAsync()
    return $instance
}

function Stop-TestService($instance) {
    if ($instance.Port -eq 0) { return }
    try {
        $headers = @{ 'X-PiWinImage-Token' = $instance.Token }
        Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:$($instance.Port)/shutdown" -Headers $headers -TimeoutSec 3 | Out-Null
    }
    catch [Net.WebException] { }
}

try {
    Copy-Item -LiteralPath $source -Destination $directory -Recurse
    Copy-Item -LiteralPath (Join-Path $directory 'PiWinImage.Linux') -Destination (Join-Path $directory 'PiWinImage.Start')
    wsl.exe -d $Distro -- mkdir -p $linuxHome
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the isolated Linux test directory.' }

    $first = Start-TestService
    $second = Start-TestService
    if (-not $first.Process.WaitForExit(15000)) { throw 'The previous Linux service was not stopped.' }
    if ($first.LinuxPid -eq 0 -or $second.LinuxPid -eq 0 -or $first.LinuxPid -eq $second.LinuxPid) {
        throw 'Service process identities were not reported correctly.'
    }
    $headers = @{ 'X-PiWinImage-Token' = $second.Token }
    $response = Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$($second.Port)/" -Headers $headers -TimeoutSec 5
    if ($response.StatusCode -ne 200) { throw 'The replacement service is not responsive.' }
    $null = Start-TestService -ExpectLockFailure
    if ($second.Process.HasExited) { throw 'The running service exited during the lock test.' }

    Stop-Process -Id $second.Process.Id -Force
    $second.Process.WaitForExit()
    $exited = $false
    for ($i = 0; $i -lt 40; $i++) {
        wsl.exe -d $Distro -- test -e "/proc/$($second.LinuxPid)/exe"
        if ($LASTEXITCODE -ne 0) { $exited = $true; break }
        Start-Sleep -Milliseconds 250
    }
    if (-not $exited) {
        $replacement = Start-TestService
        Stop-TestService $replacement
        if (-not $replacement.Process.WaitForExit(15000)) { throw 'Test cleanup service did not exit.' }
        throw 'The Linux service did not exit after its Windows host connection closed.'
    }
    Write-Output 'Linux instance replacement and host-liveness tests passed.'
}
finally {
    foreach ($instance in $instances) {
        Stop-TestService $instance
        if (-not $instance.Process.HasExited) {
            if (-not $instance.Process.WaitForExit(5000)) { Stop-Process -Id $instance.Process.Id -Force }
        }
        $instance.Process.Dispose()
    }
    wsl.exe -d $Distro -- rm -f "$linuxHome/.cache/piwinimage/startup.lock" "$linuxHome/.cache/piwinimage/running.lock"
    wsl.exe -d $Distro -- test -d "$linuxHome/.aspnet/DataProtection-Keys"
    if ($LASTEXITCODE -eq 0) {
        wsl.exe -d $Distro -- find "$linuxHome/.aspnet/DataProtection-Keys" -maxdepth 1 -type f -delete
        wsl.exe -d $Distro -- rmdir "$linuxHome/.aspnet/DataProtection-Keys" "$linuxHome/.aspnet"
    }
    wsl.exe -d $Distro -- rmdir "$linuxHome/.cache/piwinimage" "$linuxHome/.cache" $linuxHome
    if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force }
}

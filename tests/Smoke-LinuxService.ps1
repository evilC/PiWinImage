param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$Distro
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$binary = (Resolve-Path (Join-Path $PSScriptRoot '..\artifacts\linux-x64\PiWinImage.Linux')).Path
$token = [Guid]::NewGuid().ToString('N')
$info = [Diagnostics.ProcessStartInfo]::new()
$info.FileName = 'wsl.exe'
$info.Arguments = "-d $Distro -- sh -s"
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.EnvironmentVariables['PIWINIMAGE_LINUX_APP'] = $binary
$info.EnvironmentVariables['PIWINIMAGE_TOKEN'] = $token
$wslEnv = $info.EnvironmentVariables['WSLENV']
$info.EnvironmentVariables['WSLENV'] = "$wslEnv`:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_TOKEN".TrimStart(':')
$process = [Diagnostics.Process]::Start($info)
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(2)
$port = 0
$serviceOutput = $null
$testPassed = $false

try {
    $process.StandardInput.Write("PATH=/nonexistent exec `"`$PIWINIMAGE_LINUX_APP`"`n")
    $process.StandardInput.Close()
    $errorOutput = $process.StandardError.ReadToEndAsync()
    $outputLines = [Collections.Generic.List[string]]::new()
    while ($true) {
        $read = $process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait(45000)) { throw 'Linux service did not start within 45 seconds.' }
        $line = $read.Result
        if ($null -eq $line) {
            $process.WaitForExit()
            throw "Linux service exited ($($process.ExitCode)): $($errorOutput.Result) $($outputLines -join ' ')"
        }
        $outputLines.Add($line)
        if ($line -match '^PIWINIMAGE_READY:(\d+)$') {
            $port = [int]$Matches[1]
            break
        }
    }

    $serviceOutput = $process.StandardOutput.ReadToEndAsync()
    $base = "http://127.0.0.1:$port"
    $response = $null
    for ($i = 0; $i -lt 100; $i++) {
        try {
            $response = $client.GetAsync("$base/").GetAwaiter().GetResult()
            break
        }
        catch [Net.Http.HttpRequestException] {
            Start-Sleep -Milliseconds 250
        }
    }
    if ($null -eq $response -or [int]$response.StatusCode -ne 401) {
        throw 'Unauthenticated request was not rejected with 401.'
    }
    $response.Dispose()

    $response = $client.GetAsync("$base/prerequisites").GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 401) { throw 'Unauthenticated prerequisites were not rejected with 401.' }
    $response.Dispose()

    $response = $client.PostAsync("$base/shutdown", $null).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 401) { throw 'Unauthenticated shutdown was not rejected with 401.' }
    $response.Dispose()

    $browser = [Net.Http.HttpClient]::new()
    try {
        $response = $browser.GetAsync("$base/connect?token=$token").GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 200) { throw 'Browser token exchange failed.' }
        $cardHtml = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $response.Dispose()
        if ($cardHtml -notmatch 'Card information' -or $cardHtml -match 'Linux prerequisites') {
            throw 'The main page must show card information without the prerequisite list.'
        }
        $response = $browser.GetAsync("$base/connect?token=$token&view=prerequisites").GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 200 -or $response.RequestMessage.RequestUri.AbsolutePath -ne '/prerequisites') {
            throw 'Browser token exchange did not reach the prerequisites page.'
        }
        $prerequisiteHtml = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $response.Dispose()
        if ($prerequisiteHtml -notmatch 'Linux prerequisites' -or $prerequisiteHtml -match 'Card information') {
            throw 'The prerequisites page must not show card information.'
        }
        foreach ($tool in @('partclone.ext4', 'partclone.vfat', 'zstd', 'sfdisk', 'lsblk', 'blkid', 'udevadm')) {
            if ($prerequisiteHtml -notmatch ([regex]::Escape($tool) + '</code>:\s*Missing')) {
                throw "Expected $tool to be reported missing with an empty PATH."
            }
        }
        $response = $browser.GetAsync("$base/api/usb-devices").GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 401) { throw 'Cookie-only USB discovery was not rejected.' }
        $response.Dispose()
    }
    finally {
        $browser.Dispose()
    }

    $client.DefaultRequestHeaders.Add('X-PiWinImage-Token', $token)
    $response = $client.GetAsync("$base/").GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 200) { throw "Authenticated request failed: $($response.StatusCode)" }
    $response.Dispose()

    $response = $client.GetAsync("$base/api/usb-devices").GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 200) {
        throw "Authenticated USB discovery failed ($([int]$response.StatusCode)): $($response.Content.ReadAsStringAsync().GetAwaiter().GetResult())"
    }
    $response.Dispose()
    $response = $client.PostAsync("$base/api/card/publish", $null).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 409) { throw 'Publishing without an inspection must fail.' }
    $response.Dispose()
    $content = [Net.Http.StringContent]::new('{"vidPid":"invalid","before":[]}', [Text.Encoding]::UTF8, 'application/json')
    $response = $client.PostAsync("$base/api/card/inspect", $content).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 400) { throw 'An invalid reader identity must be rejected.' }
    $response.Dispose()
    $content.Dispose()

    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, "$base/")
    $request.Headers.Host = 'example.com'
    $response = $client.SendAsync($request).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 403) { throw 'Foreign Host header was not rejected with 403.' }
    $response.Dispose()
    $request.Dispose()
    $testPassed = $true
    Write-Output 'Linux service smoke test passed.'
}
finally {
    if ($port -ne 0 -and -not $process.HasExited) {
        try {
            if (-not $client.DefaultRequestHeaders.Contains('X-PiWinImage-Token')) {
                $client.DefaultRequestHeaders.Add('X-PiWinImage-Token', $token)
            }
            $response = $client.PostAsync("http://127.0.0.1:$port/shutdown", $null).GetAwaiter().GetResult()
            $response.EnsureSuccessStatusCode() | Out-Null
            $response.Dispose()
        }
        catch {
            Write-Warning "Could not stop the Linux service cleanly: $_"
        }
    }
    if (-not $process.WaitForExit(5000)) { $process.Kill() }
    if (-not $testPassed -and $null -ne $serviceOutput) {
        Write-Warning "Linux service output: $($serviceOutput.GetAwaiter().GetResult().Replace($token, '[redacted]'))"
    }
    $process.Dispose()
    $client.Dispose()
}

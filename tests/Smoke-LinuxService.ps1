param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._-]+$')]
    [string]$Distro,
    [string]$BinaryPath = (Join-Path $PSScriptRoot '..\artifacts\linux-x64\PiWinImage.Linux')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$publishedBinary = (Resolve-Path -LiteralPath $BinaryPath).Path
$smokeDirectory = Join-Path ([IO.Path]::GetTempPath()) ("piwinimage-smoke-" + [Guid]::NewGuid().ToString('N'))
try {
    Copy-Item -LiteralPath ([IO.Path]::GetDirectoryName($publishedBinary)) -Destination $smokeDirectory -Recurse
}
catch {
    if (Test-Path -LiteralPath $smokeDirectory) { Remove-Item -LiteralPath $smokeDirectory -Recurse -Force }
    throw
}
$binary = Join-Path $smokeDirectory ([IO.Path]::GetFileName($publishedBinary))
$fixture = Join-Path $smokeDirectory 'restore fixture'
New-Item -ItemType Directory -Path $fixture | Out-Null
[IO.File]::WriteAllText((Join-Path $fixture 'manifest.txt'), "p1|vfat|boot|boot.img|partclone.vfat`n")
[IO.File]::WriteAllText((Join-Path $fixture 'partitions.sfdisk'), "/dev/sda1 : start= 2048, size= 2097152, type=c`n/dev/sda2 : start= 2099200, size= 4194304, type=83`n")
[IO.File]::WriteAllText((Join-Path $fixture 'SHA256SUMS'), '')
[IO.File]::WriteAllText((Join-Path $fixture 'boot.img'), 'fixture')
$translate = [Diagnostics.ProcessStartInfo]::new()
$translate.FileName = 'wsl.exe'
$translate.Arguments = '-d ' + $Distro + ' -- sh -c "printf ''%s'' \"$PIWINIMAGE_RESTORE_PATH\""'
$translate.UseShellExecute = $false
$translate.CreateNoWindow = $true
$translate.RedirectStandardOutput = $true
$translate.RedirectStandardError = $true
$translate.StandardOutputEncoding = [Text.Encoding]::UTF8
$translate.EnvironmentVariables['PIWINIMAGE_RESTORE_PATH'] = $fixture
$translate.EnvironmentVariables['WSLENV'] = ($translate.EnvironmentVariables['WSLENV'] + ':PIWINIMAGE_RESTORE_PATH/p').TrimStart(':')
$translateProcess = [Diagnostics.Process]::Start($translate)
$linuxFixture = $translateProcess.StandardOutput.ReadToEnd()
$translateError = $translateProcess.StandardError.ReadToEnd()
$translateProcess.WaitForExit()
if ($translateProcess.ExitCode -ne 0 -or -not $linuxFixture.StartsWith('/')) {
    throw "Could not translate the restore fixture path: $translateError"
}
$translateProcess.Dispose()
$coordinator = Join-Path $smokeDirectory 'PiWinImage.Start'
Copy-Item -LiteralPath $binary -Destination $coordinator
$testHome = '/tmp/piwinimage-smoke-' + [Guid]::NewGuid().ToString('N')
wsl.exe -d $Distro -- mkdir -p $testHome
if ($LASTEXITCODE -ne 0) { throw 'Could not create the isolated Linux test directory.' }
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
$info.EnvironmentVariables['PIWINIMAGE_COORDINATOR'] = $coordinator
$info.EnvironmentVariables['PIWINIMAGE_PUBLISHED_APP'] = $binary
$info.EnvironmentVariables['PIWINIMAGE_DEPLOYMENT_ROOT'] = $smokeDirectory
$info.EnvironmentVariables['PIWINIMAGE_TEST_HOME'] = $testHome
$info.EnvironmentVariables['PIWINIMAGE_TOKEN'] = $token
$wslEnv = $info.EnvironmentVariables['WSLENV']
$info.EnvironmentVariables['WSLENV'] = "$wslEnv`:PIWINIMAGE_LINUX_APP/p:PIWINIMAGE_COORDINATOR/p:PIWINIMAGE_PUBLISHED_APP/p:PIWINIMAGE_DEPLOYMENT_ROOT/p:PIWINIMAGE_TEST_HOME:PIWINIMAGE_TOKEN".TrimStart(':')
try {
    $process = [Diagnostics.Process]::Start($info)
}
catch {
    Remove-Item -LiteralPath $smokeDirectory -Recurse -Force
    throw
}
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(2)
$port = 0
$serviceOutput = $null
$testPassed = $false

try {
    $process.StandardInput.Write("HOME=`"`$PIWINIMAGE_TEST_HOME`" PATH=/nonexistent exec `"`$PIWINIMAGE_COORDINATOR`" --start-service`n")
    $process.StandardInput.Flush()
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
        $body = [regex]::Match($cardHtml, '(?s)<body[^>]*>(.*?)</body>')
        if (-not $body.Success) { throw 'The card page did not contain a body.' }
        $visibleText = [regex]::Replace($body.Groups[1].Value, '(?s)<script\b[^>]*>.*?</script>|<!--.*?-->|<[^>]+>', '')
        if (-not [string]::IsNullOrWhiteSpace([Net.WebUtility]::HtmlDecode($visibleText)) -or $cardHtml -match '<table') {
            throw 'The card page must be blank until a card snapshot is available.'
        }
        $styleLink = [regex]::Match($cardHtml, 'href="([^"]*app(?:\.[^"/]+)?\.css)"')
        if (-not $styleLink.Success) { throw 'The card page did not reference its stylesheet.' }
        $response = $browser.GetAsync("$base/$($styleLink.Groups[1].Value.TrimStart('/'))").GetAwaiter().GetResult()
        $stylesheet = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 200 -or $stylesheet -notmatch '(?s)\.card-table th,\s*\.card-table td\s*\{[^}]*border:\s*1px solid') {
            throw "Card table borders are not available in the served stylesheet ($([int]$response.StatusCode))."
        }
        $response.Dispose()
        $response = $browser.GetAsync("$base/connect?token=$token&view=prerequisites").GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 200 -or $response.RequestMessage.RequestUri.AbsolutePath -ne '/prerequisites') {
            throw 'Browser token exchange did not reach the prerequisites page.'
        }
        $prerequisiteHtml = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $response.Dispose()
        if ($prerequisiteHtml -notmatch 'Linux prerequisites' -or $prerequisiteHtml -match 'Card information') {
            throw 'The prerequisites page must not show card information.'
        }
        foreach ($tool in @('partclone.ext4', 'partclone.vfat', 'zstd', 'sfdisk', 'lsblk', 'blkid', 'blockdev', 'partprobe', 'udevadm', 'sync')) {
            if ($prerequisiteHtml -notmatch ([regex]::Escape($tool) + '</code>:\s*Missing')) {
                throw "Expected $tool to be reported missing with an empty PATH."
            }
        }
        $response = $browser.GetAsync("$base/api/usb-devices").GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 401) { throw 'Cookie-only USB discovery was not rejected.' }
        $response.Dispose()
        $content = [Net.Http.StringContent]::new((ConvertTo-Json @{ path = $linuxFixture }), [Text.Encoding]::UTF8, 'application/json')
        $response = $browser.PutAsync("$base/api/restore/preview", $content).GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne 401) { throw 'Cookie-only restore preview update was not rejected.' }
        $response.Dispose()
        $content.Dispose()
    }
    finally {
        $browser.Dispose()
    }

    $client.DefaultRequestHeaders.Add('X-PiWinImage-Token', $token)
    $content = [Net.Http.StringContent]::new((ConvertTo-Json @{ path = $linuxFixture }), [Text.Encoding]::UTF8, 'application/json')
    $response = $client.PutAsync("$base/api/restore/preview", $content).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 204) { throw "Restore preview update failed: $($response.StatusCode)" }
    $response.Dispose()
    $content.Dispose()
    $response = $client.GetAsync("$base/restore").GetAwaiter().GetResult()
    $restoreHtml = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 200 -or $restoreHtml -notmatch 'boot' -or
        $restoreHtml -notmatch 'value="2"[^>]*disabled' -or $restoreHtml -notmatch 'not yet been verified') {
        throw 'Restore preview did not display available and missing images.'
    }
    $response.Dispose()
    $content = [Net.Http.StringContent]::new((ConvertTo-Json @{ path = "$linuxFixture/missing" }), [Text.Encoding]::UTF8, 'application/json')
    $response = $client.PutAsync("$base/api/restore/preview", $content).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 204) { throw 'Restore preview error could not be published.' }
    $response.Dispose()
    $content.Dispose()
    $response = $client.GetAsync("$base/restore").GetAwaiter().GetResult()
    $restoreHtml = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if ($restoreHtml -notmatch 'Could not inspect the backup' -or $restoreHtml -match 'name="restore-partition"') {
        throw 'An invalid backup must replace the previous preview with an error.'
    }
    $response.Dispose()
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
    wsl.exe -d $Distro -- rm -f "$testHome/.cache/piwinimage/startup.lock" "$testHome/.cache/piwinimage/running.lock"
    wsl.exe -d $Distro -- test -d "$testHome/.aspnet/DataProtection-Keys"
    if ($LASTEXITCODE -eq 0) {
        wsl.exe -d $Distro -- find "$testHome/.aspnet/DataProtection-Keys" -maxdepth 1 -type f -delete
        wsl.exe -d $Distro -- rmdir "$testHome/.aspnet/DataProtection-Keys" "$testHome/.aspnet"
    }
    wsl.exe -d $Distro -- rmdir "$testHome/.cache/piwinimage" "$testHome/.cache" $testHome
    Remove-Item -LiteralPath $smokeDirectory -Recurse -Force
}

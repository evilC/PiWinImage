$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$id = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $artifacts "release-staging-$id"
$release = Join-Path $artifacts 'release'
$previous = Join-Path $artifacts "release-previous-$id"

New-Item -ItemType Directory -Path $staging -Force | Out-Null
try {
    dotnet publish (Join-Path $root 'src\PiWinImage.Windows\PiWinImage.Windows.csproj') `
        --configuration Release --runtime win-x64 --self-contained true `
        -p:Platform=x64 -p:PublishTrimmed=false --output $staging
    if ($LASTEXITCODE -ne 0) { throw "Windows publish failed with exit code $LASTEXITCODE." }

    dotnet publish (Join-Path $root 'src\PiWinImage.Linux\PiWinImage.Linux.csproj') `
        --configuration Release --runtime linux-x64 --self-contained true `
        --output (Join-Path $staging 'linux-x64')
    if ($LASTEXITCODE -ne 0) { throw "Linux publish failed with exit code $LASTEXITCODE." }

    $hadPrevious = Test-Path -LiteralPath $release
    if ($hadPrevious) { Move-Item -LiteralPath $release -Destination $previous }
    try {
        Move-Item -LiteralPath $staging -Destination $release
    }
    catch {
        if ($hadPrevious) {
            try { Move-Item -LiteralPath $previous -Destination $release }
            catch { throw "Could not install the new release or restore the previous release at $previous. $($_.Exception.Message)" }
        }
        throw
    }
    Write-Output "Release ready: $(Join-Path $release 'PiWinImage.exe')"
    if ($hadPrevious) { Write-Output "Previous release retained at: $previous" }
}
finally {
    if (Test-Path -LiteralPath $staging) {
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
}

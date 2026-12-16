$ErrorActionPreference = 'Stop'
$forwardedArguments = [System.Collections.Generic.List[string]]::new()
for ($index = 0; $index -lt $args.Count; $index++) {
    if ($args[$index] -match '^-{1,2}[^:]+:$' -and $index + 1 -lt $args.Count) {
        $forwardedArguments.Add($args[$index] + $args[$index + 1])
        $index++
    }
    else {
        $forwardedArguments.Add($args[$index])
    }
}

function Test-DotnetSdk11([string]$Executable) {
    if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) {
        return $false
    }

    $installedSdks = & $Executable --list-sdks 2>$null
    if ($LASTEXITCODE -ne 0) {
        return $false
    }

    foreach ($sdk in $installedSdks) {
        if ($sdk -match '^\s*(?<version>11\.\d+\.\d+)(?:-[^\s]+)?\s+\[' -and
            [version]$Matches.version -ge [version]'11.0.100') {
            return $true
        }
    }

    return $false
}

$candidates = [System.Collections.Generic.List[string]]::new()
$pathCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
if ($pathCommand) {
    $candidates.Add($pathCommand.Source)
}

if ($env:LOCALAPPDATA) {
    $sdkRoots = Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Microsoft') `
        -Directory -Filter 'dotnet-sdk-11.*' -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Name -replace '^dotnet-sdk-', '') } -Descending
    foreach ($sdkRoot in $sdkRoots) {
        $candidates.Add((Join-Path $sdkRoot.FullName 'dotnet.exe'))
    }
}

$dotnetExecutable = $candidates |
    Select-Object -Unique |
    Where-Object { Test-DotnetSdk11 $_ } |
    Select-Object -First 1

if (-not $dotnetExecutable) {
    throw 'A .NET SDK 11 installation was not found on PATH or under %LOCALAPPDATA%\Microsoft\dotnet-sdk-11.*.'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$previousDotnetRoot = $env:DOTNET_ROOT
$env:DOTNET_ROOT = Split-Path -Parent $dotnetExecutable
Push-Location $repoRoot
try {
    & $dotnetExecutable @forwardedArguments
    $dotnetExitCode = $LASTEXITCODE
}
finally {
    Pop-Location
    $env:DOTNET_ROOT = $previousDotnetRoot
}

$global:LASTEXITCODE = $dotnetExitCode

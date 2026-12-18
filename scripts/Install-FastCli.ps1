[CmdletBinding()]
param([switch]$NoRestore)

$ErrorActionPreference = 'Stop'
$managed = (Get-Command excelcli.exe -CommandType Application -ErrorAction Stop).Source
$runtime = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
$project = Join-Path $PSScriptRoot '..\src\ExcelMcp.CLI.Native'
$options = @()
if ($NoRestore) { $options += '--no-restore' }
& "$PSScriptRoot\dotnet11.ps1" publish $project -c Release -r $runtime -nr:false @options
if ($LASTEXITCODE) { throw "NativeAOT publish failed ($LASTEXITCODE)." }
Copy-Item -LiteralPath "$project\bin\Release\net10.0-windows\$runtime\publish\excelcli-fast.exe" `
    -Destination (Split-Path -Parent $managed) -Force -PassThru

param(
    [string] $Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$dotnetExe = (Get-Command $Dotnet -CommandType Application).Source
$sdkRoot = Split-Path -Parent $dotnetExe
$project = Join-Path $PSScriptRoot 'CodexSshProxy.csproj'
$destination = Join-Path $PSScriptRoot 'dist'
$base = Join-Path $sdkRoot 'shared'
$desktop = Join-Path $base 'Microsoft.WindowsDesktop.App'
$core = Join-Path $base 'Microsoft.NETCore.App'
$desktopVersion = Get-ChildItem -LiteralPath $desktop -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+$' -and (Test-Path -LiteralPath (Join-Path $core $_.Name)) } |
    Sort-Object { [version] $_.Name } -Descending |
    Select-Object -First 1
if (!$desktopVersion) {
    throw 'A Windows x64 .NET 10 SDK with its desktop runtime is required.'
}

$publishArgs = @(
    'publish', $project, '-c', 'Release', '--self-contained', 'false',
    '-p:AppHostDotNetSearch=AppRelative', '-p:AppHostRelativeDotNet=runtime',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $destination
)
& $dotnetExe @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

$runtime = New-Item -ItemType Directory -Force (Join-Path $destination 'runtime')
Copy-Item -LiteralPath (Join-Path $sdkRoot 'host') -Destination $runtime.FullName -Recurse -Force
foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')) {
    $target = New-Item -ItemType Directory -Force (Join-Path $runtime.FullName "shared/$framework")
    Copy-Item -LiteralPath (Join-Path $base "$framework/$($desktopVersion.Name)") -Destination $target.FullName -Recurse -Force
}
Write-Output (Join-Path $destination 'CodexSshProxy.exe')

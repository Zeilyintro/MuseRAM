[CmdletBinding()]
param(
    [string]$Output = 'artifacts/publish',
    [string]$ToolchainRoot = '../MuseRAM-DevTools/aot-toolchain',
    [switch]$Jit
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
function Resolve-RepoPath([string]$Path) {
    if ([IO.Path]::IsPathRooted($Path)) { return [IO.Path]::GetFullPath($Path) }
    return [IO.Path]::GetFullPath((Join-Path $repoRoot $Path))
}
$destination = Resolve-RepoPath $Output
$toolchain = Resolve-RepoPath $ToolchainRoot
$work = Join-Path $repoRoot ('artifacts/pack/' + [Guid]::NewGuid().ToString('N'))
$uiOutput = Join-Path $work 'ui'
$engineOutput = Join-Path $work 'engine'
$payload = Join-Path $work 'payload'
$buildId = [Guid]::NewGuid().ToString('N')
$dotnet = if ($env:DOTNET_ROOT) { Join-Path $env:DOTNET_ROOT 'dotnet.exe' } else { 'dotnet' }
if (!$env:NUGET_PACKAGES) { throw 'Set NUGET_PACKAGES to the offline package cache before publishing.' }
if (Test-Path -LiteralPath $destination) {
    if (@(Get-ChildItem -LiteralPath $destination -Force).Count -ne 0) {
        throw 'Output must be an empty directory; existing files will not be removed.'
    }
}
New-Item -ItemType Directory -Path $destination, $payload -Force | Out-Null
function Invoke-Dotnet([string[]]$Arguments) {
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE" }
}
$common = @('-c', 'Release', '-r', 'win-x64', '-m:1', '-p:UseSharedCompilation=false',
    '-p:NuGetAudit=false', "-p:RestoreSources=$env:NUGET_PACKAGES", "-p:MuseBuildId=$buildId")
$originalPath = $env:PATH
$originalLib = $env:LIB
try {
    Write-Output "BuildId=$buildId; Jit=$Jit"
    Invoke-Dotnet (@('publish', (Join-Path $repoRoot 'src/MuseRAM.App/MuseRAM.App.csproj')) + $common +
        @('--self-contained', 'false', '-p:PublishSingleFile=true', '-o', $uiOutput))
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ui = Join-Path $uiOutput 'MuseRAM.UI.exe'
    $manifest = [ordered]@{
        Format = 1
        Files = @([ordered]@{
            Path = 'MuseRAM.UI.exe'
            Length = (Get-Item -LiteralPath $ui).Length
            Sha256 = (Get-FileHash -LiteralPath $ui -Algorithm SHA256).Hash
        })
    }
    [IO.File]::WriteAllText((Join-Path $payload 'manifest.json'),
        (($manifest | ConvertTo-Json -Depth 5) -replace "`r`n", "`n"), [Text.UTF8Encoding]::new($false))
    $archive = [IO.Compression.ZipFile]::Open((Join-Path $payload 'interface.zip'), [IO.Compression.ZipArchiveMode]::Create)
    try {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $ui, 'MuseRAM.UI.exe',
            [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    finally { $archive.Dispose() }
    $engineArgs = @('publish', (Join-Path $repoRoot 'src/MuseRAM.EngineHost/MuseRAM.EngineHost.csproj')) + $common +
        @("-p:InterfacePayload=$payload", '-o', $engineOutput)
    if ($Jit) {
        $engineArgs += @('--self-contained', 'false', '-p:PublishAot=false', '-p:PublishSingleFile=true')
    }
    else {
        $engineArgs += @('-p:PublishAot=true')
        if (Test-Path -LiteralPath $toolchain -PathType Container) {
            $env:PATH = (Join-Path $toolchain 'linkbin') + [IO.Path]::PathSeparator + $env:PATH
            $env:LIB = @(
                (Join-Path $toolchain 'msvccrt/Contents/VC/Tools/MSVC/14.44.35207/lib/x64'),
                (Join-Path $toolchain 'winsdk/c/ucrt/x64'),
                (Join-Path $toolchain 'winsdk/c/um/x64')
            ) -join [IO.Path]::PathSeparator
            $engineArgs += "-p:CustomAfterMicrosoftCommonTargets=$(Join-Path $PSScriptRoot 'aot/lld-link.targets')"
        }
    }
    Invoke-Dotnet $engineArgs
    $exe = Join-Path $engineOutput 'MuseRAM.exe'
    Copy-Item -LiteralPath $exe -Destination (Join-Path $destination 'MuseRAM.exe')
    $symbols = Join-Path $destination 'symbols'
    New-Item -ItemType Directory -Path $symbols -Force | Out-Null
    Get-ChildItem -LiteralPath $engineOutput -Filter '*.pdb' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $symbols
    }
    Get-ChildItem -LiteralPath $uiOutput -Filter '*.pdb' -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $symbols
    }
    Write-Output "Output=$(Join-Path $destination 'MuseRAM.exe')"
    Write-Output "Size=$((Get-Item -LiteralPath $exe).Length) bytes"
    Write-Output "SHA256=$((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash)"
    Write-Output "Build intermediates=$work"
}
finally {
    $env:PATH = $originalPath
    $env:LIB = $originalLib
}

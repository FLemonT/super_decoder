# Compiles the native DSP and FTX DLLs for the requested Windows architectures.
# Standalone: requires clang.exe and lld-link.exe on PATH, and project-local Zig for FTX.
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86', 'arm64', 'all')]
    [string]$Arch = 'all'
)

$ErrorActionPreference = 'Stop'

$requested = $Arch.ToLowerInvariant()
if ($requested -eq 'all') {
    $architectures = @('x64', 'x86', 'arm64')
} else {
    $architectures = @($requested)
}

$targets = @{
    x64   = @{ Triple = 'x86_64-pc-windows-msvc';  Machine = 'x64';   ZigTarget = 'x86_64-windows-gnu' }
    x86   = @{ Triple = 'i686-pc-windows-msvc';    Machine = 'x86';   ZigTarget = 'x86-windows-gnu' }
    arm64 = @{ Triple = 'aarch64-pc-windows-msvc'; Machine = 'arm64'; ZigTarget = 'aarch64-windows-gnu' }
}

$clangCommand = Get-Command -Name 'clang.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $clangCommand) { throw 'clang.exe was not found on PATH.' }
$lldLinkCommand = Get-Command -Name 'lld-link.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $lldLinkCommand) { throw 'lld-link.exe was not found on PATH.' }
$clang = $clangCommand.Source
$lldLink = $lldLinkCommand.Source

$root = $PSScriptRoot
$nativeDir = Join-Path $root 'native'
if (-not (Test-Path -LiteralPath $nativeDir -PathType Container)) {
    throw "Native source directory not found: $nativeDir"
}
$sources = @(Get-ChildItem -LiteralPath $nativeDir -Filter '*.c' -File | Sort-Object Name)
if ($sources.Count -eq 0) { throw "No native C sources found in $nativeDir." }
if (@($sources | Where-Object { $_.Name -ieq 'runtime.c' }).Count -eq 0) {
    throw 'native\runtime.c is required.'
}

$zig = Join-Path $root '.local\zig-x86_64-windows-0.14.1\zig.exe'
if (-not (Test-Path -LiteralPath $zig -PathType Leaf)) {
    $zigCommand = Get-Command -Name 'zig.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($zigCommand) {
        $zig = $zigCommand.Source
    } else {
        throw "Zig compiler not found (expected project-local $zig or zig.exe on PATH)."
    }
}
$ftxAdapter = Join-Path $nativeDir 'ftx\adapter.c'
if (-not (Test-Path -LiteralPath $ftxAdapter -PathType Leaf)) {
    throw "FTX adapter source not found: $ftxAdapter"
}
$ft8LibDir = Join-Path $root 'third_party\ft8_lib'
$ft8SrcDir = Join-Path $ft8LibDir 'ft8'
$fftSrcDir = Join-Path $ft8LibDir 'fft'
$monitorSrc = Join-Path $ft8LibDir 'common\monitor.c'
if (-not (Test-Path -LiteralPath $ft8SrcDir -PathType Container)) {
    throw "ft8_lib ft8 source directory not found: $ft8SrcDir"
}
if (-not (Test-Path -LiteralPath $fftSrcDir -PathType Container)) {
    throw "ft8_lib fft source directory not found: $fftSrcDir"
}
if (-not (Test-Path -LiteralPath $monitorSrc -PathType Leaf)) {
    throw "ft8_lib monitor.c not found: $monitorSrc"
}
$ft8Sources = @(Get-ChildItem -LiteralPath $ft8SrcDir -Filter '*.c' -File | Sort-Object Name)
$fftSources = @(Get-ChildItem -LiteralPath $fftSrcDir -Filter '*.c' -File | Sort-Object Name)
if ($ft8Sources.Count -eq 0) { throw "No C sources found in $ft8SrcDir." }
if ($fftSources.Count -eq 0) { throw "No C sources found in $fftSrcDir." }
$ftxSources = @($ftxAdapter) +
    @($ft8Sources | ForEach-Object { $_.FullName }) +
    @($fftSources | ForEach-Object { $_.FullName }) +
    @($monitorSrc)

$zigGlobalCache = Join-Path $root '.local\zig-global-cache'
$zigLocalCache = Join-Path $root '.local\zig-local-cache'
New-Item -ItemType Directory -Force -Path $zigGlobalCache | Out-Null
New-Item -ItemType Directory -Force -Path $zigLocalCache | Out-Null

$prevZigGlobalCache = $env:ZIG_GLOBAL_CACHE_DIR
$prevZigLocalCache = $env:ZIG_LOCAL_CACHE_DIR
try {
    $env:ZIG_GLOBAL_CACHE_DIR = $zigGlobalCache
    $env:ZIG_LOCAL_CACHE_DIR = $zigLocalCache

    foreach ($archName in $architectures) {
        $target = $targets[$archName]
        $outDir = Join-Path $root ".local\native\win-$archName"
        if (-not (Test-Path -LiteralPath $outDir -PathType Container)) {
            New-Item -ItemType Directory -Force -Path $outDir | Out-Null
        }

        $objects = @()
        foreach ($source in $sources) {
            $objectPath = Join-Path $outDir ([IO.Path]::ChangeExtension($source.Name, '.obj'))
            $compileArgs = @(
                '-O3',
                '-ffreestanding',
                '-fno-builtin',
                '-fno-stack-protector',
                '-fno-math-errno',
                '-nostdlib',
                '-std=c11',
                ('--target=' + $target.Triple),
                '-I', $nativeDir,
                '-c', $source.FullName,
                '-o', $objectPath
            )
            & $clang @compileArgs
            if ($LASTEXITCODE -ne 0) {
                throw ("clang failed for native/{0} ({1}): exit code {2}" -f $source.Name, $archName, $LASTEXITCODE)
            }
            $objects += $objectPath
        }

        $dllPath = Join-Path $outDir 'SuperDecoder.Dsp.dll'
        if (Test-Path -LiteralPath $dllPath) { Remove-Item -LiteralPath $dllPath -Force }
        $linkArgs = @(
            '/dll',
            '/noentry',
            '/nodefaultlib',
            '/brepro',
            ('/machine:' + $target.Machine),
            ('/out:' + $dllPath)
        ) + $objects
        & $lldLink @linkArgs
        if ($LASTEXITCODE -ne 0) {
            throw ("lld-link failed for win-{0}: exit code {1}" -f $archName, $LASTEXITCODE)
        }
        if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
            throw "Native link did not produce $dllPath"
        }
        Write-Host "Native win-$archName -> $dllPath"

        $ftxDllPath = Join-Path $outDir 'SuperDecoder.Ftx.dll'
        if (Test-Path -LiteralPath $ftxDllPath) { Remove-Item -LiteralPath $ftxDllPath -Force }
        $zigArgs = @(
            'cc',
            '-shared',
            '-O3',
            '-std=gnu11',
            '-target', $target.ZigTarget,
            '-I', $ft8LibDir,
            '-o', $ftxDllPath
        ) + $ftxSources
        & $zig @zigArgs
        if ($LASTEXITCODE -ne 0) {
            throw ("zig cc failed for SuperDecoder.Ftx.dll ({0}): exit code {1}" -f $archName, $LASTEXITCODE)
        }
        if (-not (Test-Path -LiteralPath $ftxDllPath -PathType Leaf)) {
            throw "Zig build did not produce $ftxDllPath"
        }
        Write-Host "Native win-$archName -> $ftxDllPath"
    }
} finally {
    if ($null -eq $prevZigGlobalCache) {
        Remove-Item Env:ZIG_GLOBAL_CACHE_DIR -ErrorAction SilentlyContinue
    } else {
        $env:ZIG_GLOBAL_CACHE_DIR = $prevZigGlobalCache
    }
    if ($null -eq $prevZigLocalCache) {
        Remove-Item Env:ZIG_LOCAL_CACHE_DIR -ErrorAction SilentlyContinue
    } else {
        $env:ZIG_LOCAL_CACHE_DIR = $prevZigLocalCache
    }
}

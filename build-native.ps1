# Compiles the freestanding native DSP DLL for the requested Windows architectures.
# Standalone: requires clang.exe and lld-link.exe on PATH.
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
    x64   = @{ Triple = 'x86_64-pc-windows-msvc';  Machine = 'x64' }
    x86   = @{ Triple = 'i686-pc-windows-msvc';    Machine = 'x86' }
    arm64 = @{ Triple = 'aarch64-pc-windows-msvc'; Machine = 'arm64' }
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
}

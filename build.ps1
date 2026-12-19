# Builds native DSP, managed bridge, checks, and per-architecture Windows ZIP packages.
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [ValidateSet('x64', 'x86', 'arm64', 'all')]
    [string]$Arch = 'all'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'local.ps1')

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-ExitCode {
    param([int]$Code, [string]$Step)
    if ($Code -ne 0) { throw ("{0} failed with exit code {1}." -f $Step, $Code) }
}

function Assert-File {
    param([string]$Path, [string]$Label)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw ("{0} not found: {1}" -f $Label, $Path)
    }
}

function Write-AsciiFile {
    param([string]$Path, [string]$Text)
    [IO.File]::WriteAllText($Path, $Text, [Text.Encoding]::ASCII)
}

function Remove-StagingFolder {
    param([string]$Path)
    $stagingRoot = [IO.Path]::GetFullPath((Join-Path $root '.local\staging'))
    $separator = [IO.Path]::DirectorySeparatorChar.ToString()
    if (-not $stagingRoot.EndsWith($separator)) { $stagingRoot += $separator }
    $fullPath = [IO.Path]::GetFullPath($Path)
    if ($fullPath.StartsWith($stagingRoot, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $fullPath)) {
        Remove-Item -LiteralPath $fullPath -Recurse -Force
    }
}

$requested = $Arch.ToLowerInvariant()
if ($requested -eq 'all') {
    $architectures = @('x64', 'x86', 'arm64')
} else {
    $architectures = @($requested)
}

function Write-Utf8File {
    param([string]$Path, [string]$Text)
    $utf8 = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false
    [IO.File]::WriteAllText($Path, $Text, $utf8)
}

function Assert-SafeRelativePath {
    param([string]$RelativePath)
    if ([string]::IsNullOrWhiteSpace($RelativePath)) { throw 'Empty relative path in App manifest.' }
    if ($RelativePath.Contains('\') -or $RelativePath.Contains(':')) {
        throw ("Invalid relative path in App manifest: {0}" -f $RelativePath)
    }
    if ($RelativePath.StartsWith('/') -or $RelativePath.EndsWith('/') -or $RelativePath.Contains('//') -or [IO.Path]::IsPathRooted($RelativePath)) {
        throw ("Rooted or malformed path in App manifest: {0}" -f $RelativePath)
    }
    foreach ($segment in $RelativePath.Split('/')) {
        if ([string]::IsNullOrEmpty($segment) -or $segment -eq '.' -or $segment -eq '..') {
            throw ("Traversal segment in App manifest: {0}" -f $RelativePath)
        }
    }
}

$allowedRootEntries = @(
    'App.sha256',
    'Install.cmd',
    'Install.ps1',
    'Update.cmd',
    'SDRSharp.SuperDecoderConnector.dll',
    'SDRSharp.SuperDecoderConnector.dll.sha256'
)

Push-Location $root
try {
    # Tests resolve native DLLs by the current process architecture and may
    # launch the x86 sender through the installed runtime, so build all arches.
    if (-not $SkipTests) {
        & (Join-Path $root 'build-native.ps1') -Arch all
    } else {
        & (Join-Path $root 'build-native.ps1') -Arch $Arch
    }

    & $dotnet build bridge -c Release -f net8.0-windows
    Assert-ExitCode $LASTEXITCODE 'Bridge build'

    & $dotnet build tests -c Release
    Assert-ExitCode $LASTEXITCODE 'Tests build'

    if (-not $SkipTests) {
        $checksDll = Join-Path $root 'tests\bin\Release\net8.0-windows\Checks.dll'
        Assert-File $checksDll 'Checks assembly'
        & $dotnet $checksDll
        Assert-ExitCode $LASTEXITCODE 'Checks'
    }

    $bridgeDll = Join-Path $root 'bridge\bin\Release\net8.0-windows\SDRSharp.SuperDecoderConnector.dll'
    Assert-File $bridgeDll 'Bridge assembly'
    $installPs1 = Join-Path $root 'installer\Install.ps1'
    $installCmd = Join-Path $root 'installer\Install.cmd'
    $updateCmd = Join-Path $root 'installer\Update.cmd'
    Assert-File $installPs1 'Installer script'
    Assert-File $installCmd 'Installer command'
    Assert-File $updateCmd 'Updater command'

    $stagingRoot = Join-Path $root '.local\staging'
    New-Item -ItemType Directory -Force -Path $stagingRoot | Out-Null
    $artifactsDir = Join-Path $root 'artifacts'
    New-Item -ItemType Directory -Force -Path $artifactsDir | Out-Null

    foreach ($archName in $architectures) {
        $rid = "win-$archName"
        $stage = Join-Path $stagingRoot ($rid + '-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        try {
            $appDir = Join-Path $stage 'App'
            New-Item -ItemType Directory -Path $appDir | Out-Null

            & $dotnet publish (Join-Path $root 'src\SuperDecoder.csproj') -c Release -r $rid --self-contained true '-p:PublishSingleFile=false' -o $appDir
            Assert-ExitCode $LASTEXITCODE "Publish $rid"

            foreach ($requiredAppFile in @(
                'SuperDecoder.exe',
                'SuperDecoder.dll',
                'SuperDecoder.Dsp.dll',
                'SuperDecoder.Ftx.dll',
                'coreclr.dll',
                'LICENSE',
                'THIRD_PARTY_NOTICES.md',
                'NOTICE.txt',
                'licenses\ft8_lib-LICENSE.txt',
                'licenses\ft8_lib-PATCHES.md',
                'licenses\kissfft-BSD-3-Clause.txt'
            )) {
                Assert-File (Join-Path $appDir $requiredAppFile) ("Published {0} ({1})" -f $requiredAppFile, $rid)
            }
            foreach ($nativeName in @('SuperDecoder.Dsp.dll', 'SuperDecoder.Ftx.dll')) {
                $nativeDll = Join-Path $root ".local\native\$rid\$nativeName"
                Assert-File $nativeDll "Native DLL $nativeName ($rid)"
                $nativeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $nativeDll).Hash
                $publishedNativeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appDir $nativeName)).Hash
                if ($nativeHash -ne $publishedNativeHash) {
                    throw "Published $nativeName does not match the native build for $rid."
                }
            }
            $licenseChecks = @(
                @{ Source = (Join-Path $root 'LICENSE'); AppRel = 'LICENSE' },
                @{ Source = (Join-Path $root 'THIRD_PARTY_NOTICES.md'); AppRel = 'THIRD_PARTY_NOTICES.md' },
                @{ Source = (Join-Path $root 'third_party\NOTICE.txt'); AppRel = 'NOTICE.txt' },
                @{ Source = (Join-Path $root 'third_party\ft8_lib\LICENSE'); AppRel = 'licenses\ft8_lib-LICENSE.txt' },
                @{ Source = (Join-Path $root 'third_party\ft8_lib\PATCHES.md'); AppRel = 'licenses\ft8_lib-PATCHES.md' },
                @{ Source = (Join-Path $root 'third_party\ft8_lib\fft\BSD-3-Clause.txt'); AppRel = 'licenses\kissfft-BSD-3-Clause.txt' }
            )
            foreach ($lic in $licenseChecks) {
                Assert-File $lic.Source ("License source ({0})" -f $lic.AppRel)
                $srcHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $lic.Source).Hash
                $pubHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appDir $lic.AppRel)).Hash
                if ($srcHash -ne $pubHash) {
                    throw ("Published {0} does not match {1} for {2}." -f $lic.AppRel, $lic.Source, $rid)
                }
            }

            Copy-Item -LiteralPath $installPs1 -Destination (Join-Path $stage 'Install.ps1')
            Copy-Item -LiteralPath $installCmd -Destination (Join-Path $stage 'Install.cmd')
            Copy-Item -LiteralPath $updateCmd -Destination (Join-Path $stage 'Update.cmd')
            $stagedPlugin = Join-Path $stage 'SDRSharp.SuperDecoderConnector.dll'
            Copy-Item -LiteralPath $bridgeDll -Destination $stagedPlugin
            $pluginHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $stagedPlugin).Hash
            Write-AsciiFile -Path (Join-Path $stage 'SDRSharp.SuperDecoderConnector.dll.sha256') -Text $pluginHash

            # Remove symbols and any SDR# host/compat assemblies copied into the app folder.
            $appPrefix = [IO.Path]::GetFullPath($appDir)
            if (-not $appPrefix.EndsWith([IO.Path]::DirectorySeparatorChar.ToString())) {
                $appPrefix += [IO.Path]::DirectorySeparatorChar
            }
            $stagedFiles = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force)
            foreach ($file in $stagedFiles) {
                $fullName = [IO.Path]::GetFullPath($file.FullName)
                $inApp = $fullName.StartsWith($appPrefix, [StringComparison]::OrdinalIgnoreCase)
                if (($file.Extension -ieq '.pdb') -or ($inApp -and ($file.Name -like 'SDRSharp*'))) {
                    Remove-Item -LiteralPath $file.FullName -Force
                }
            }
            $leaked = @(Get-ChildItem -LiteralPath $appDir -Recurse -File -Force | Where-Object { $_.Name -like 'SDRSharp*' })
            if ($leaked.Count -gt 0) {
                throw ("Unexpected SDR# artifact in App for {0}: {1}" -f $rid, (($leaked | ForEach-Object { $_.Name }) -join ', '))
            }
            $leftoverPdb = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Where-Object { $_.Extension -ieq '.pdb' })
            if ($leftoverPdb.Count -gt 0) { throw "Debug symbols remain in staging for $rid." }

            $appFiles = @(Get-ChildItem -LiteralPath $appDir -Recurse -File -Force)
            if ($appFiles.Count -eq 0) { throw "No published App files found for $rid." }
            $seenRelPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
            $manifestEntries = New-Object 'System.Collections.Generic.List[object]'
            foreach ($file in $appFiles) {
                $fullName = [IO.Path]::GetFullPath($file.FullName)
                if (-not $fullName.StartsWith($appPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Refusing to hash a file outside App: $fullName"
                }
                $relPath = $fullName.Substring($appPrefix.Length).Replace('\', '/')
                Assert-SafeRelativePath $relPath
                if (-not $seenRelPaths.Add($relPath)) {
                    throw ("Duplicate relative path in App manifest: {0}" -f $relPath)
                }
                $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $fullName).Hash.ToLowerInvariant()
                $manifestEntries.Add([PSCustomObject]@{ Path = $relPath; Line = "$hash  $relPath" }) | Out-Null
            }
            $manifestLines = @($manifestEntries | Sort-Object -Property Path | ForEach-Object { $_.Line })
            Write-Utf8File -Path (Join-Path $stage 'App.sha256') -Text (($manifestLines -join [Environment]::NewLine) + [Environment]::NewLine)

            $zipPath = Join-Path $artifactsDir ("SuperDecoder-Windows-$archName.zip")
            if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
            $stageFull = [IO.Path]::GetFullPath($stage)
            $stagePrefix = $stageFull
            if (-not $stagePrefix.EndsWith([IO.Path]::DirectorySeparatorChar.ToString())) {
                $stagePrefix += [IO.Path]::DirectorySeparatorChar
            }
            $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $filesToZip = @(Get-ChildItem -LiteralPath $stageFull -Recurse -File -Force | Sort-Object FullName)
                foreach ($file in $filesToZip) {
                    $fullName = [IO.Path]::GetFullPath($file.FullName)
                    if (-not $fullName.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
                        throw "Refusing to package a file outside the staging folder: $fullName"
                    }
                    $entryName = $fullName.Substring($stagePrefix.Length).Replace('\', '/')
                    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $fullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
                }
            } finally {
                $archive.Dispose()
            }

            $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
            try {
                $entries = @($zip.Entries | ForEach-Object { $_.FullName })
            } finally {
                $zip.Dispose()
            }
            $requiredEntries = @(
                'App/SuperDecoder.exe',
                'App/SuperDecoder.dll',
                'App/SuperDecoder.Dsp.dll',
                'App/SuperDecoder.Ftx.dll',
                'App/coreclr.dll',
                'App/LICENSE',
                'App/THIRD_PARTY_NOTICES.md',
                'App/NOTICE.txt',
                'App/licenses/ft8_lib-LICENSE.txt',
                'App/licenses/ft8_lib-PATCHES.md',
                'App/licenses/kissfft-BSD-3-Clause.txt',
                'App.sha256',
                'Install.cmd',
                'Install.ps1',
                'Update.cmd',
                'SDRSharp.SuperDecoderConnector.dll',
                'SDRSharp.SuperDecoderConnector.dll.sha256'
            )
            foreach ($requiredEntry in $requiredEntries) {
                if ($entries -notcontains $requiredEntry) {
                    throw ("ZIP is missing {0}: {1}" -f $requiredEntry, $zipPath)
                }
            }
            foreach ($entry in $entries) {
                if ($entry -match '\.pdb$') { throw ("ZIP contains debug symbols: {0}" -f $entry) }
                if ($entry.StartsWith('App/', [StringComparison]::OrdinalIgnoreCase)) {
                    $leaf = $entry.Substring($entry.LastIndexOf('/') + 1)
                    if ($leaf -like 'SDRSharp*') {
                        throw ("ZIP App contains an SDR# host/compat artifact: {0}" -f $entry)
                    }
                } elseif ($allowedRootEntries -notcontains $entry) {
                    throw ("Unexpected root entry in ZIP: {0}" -f $entry)
                }
            }

            $zipHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
            $sidecarText = $zipHash + '  ' + (Split-Path -Leaf $zipPath) + [Environment]::NewLine
            Write-AsciiFile -Path ($zipPath + '.sha256') -Text $sidecarText
            Write-Host ("Packaged {0}" -f $zipPath)
        } finally {
            Remove-StagingFolder -Path $stage
        }
    }
} finally {
    Pop-Location
}

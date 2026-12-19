<#
.SYNOPSIS
Installs, upgrades, or removes Super Decoder for SDR#.

.DESCRIPTION
Installs the self-contained app under LocalAppData\SuperDecoder\App and,
unless -AppOnly is used, installs the AnyCPU Super Decoder Connector plugin
beside SDR# as SDRSharp.SuperDecoderConnector.dll. Upgrades are staged and
rolled back on failure. Per-user only; no registry or network access. Cards
and settings are preserved.

.PARAMETER SdrSharp
Path to SDRSharp.exe (build 1921 or newer) for the Super Decoder Connector
plugin. If omitted in interactive mode, a file picker is shown.

.PARAMETER AppOnly
Install, or with -Uninstall remove, only the app. SDR# is not needed and the
Super Decoder Connector plugin is not touched.

.PARAMETER Uninstall
Remove the app and the Super Decoder Connector plugin. User data is preserved.
Our desktop shortcut is removed unless -Quiet is used without -DesktopShortcut.

.PARAMETER Quiet
Do not show dialogs. Write the result to the console and fail with an error.
Never changes desktop shortcuts unless -DesktopShortcut is also specified.

.PARAMETER InstallRoot
Override the parent directory of App (default: LocalAppData\SuperDecoder).
Intended for isolated tests.

.PARAMETER DesktopShortcut
Create or update a per-user desktop shortcut to Super Decoder. With
-Uninstall -Quiet, explicitly opt in to removing our shortcut.

.PARAMETER UpdateOnly
Upgrade an existing Super Decoder installation only. Fails if no marked
installation exists, and cannot be combined with -Uninstall.

.PARAMETER AllowDowngrade
Allow replacing a newer installed version of Super Decoder with an older
package version.

.EXAMPLE
.\Install.cmd

.EXAMPLE
.\Install.cmd -SdrSharp "C:\SDRSharp\SDRSharp.exe" -DesktopShortcut

.EXAMPLE
.\Install.cmd -AppOnly -Quiet -InstallRoot "D:\Temp\SuperDecoderTest"

.EXAMPLE
.\Install.cmd -Uninstall
#>
[CmdletBinding()]
param(
    [string]$SdrSharp,
    [switch]$Uninstall,
    [switch]$Quiet,
    [switch]$AppOnly,
    [string]$InstallRoot,
    [switch]$DesktopShortcut,
    [switch]$UpdateOnly,
    [switch]$AllowDowngrade,
    [Alias('h', '?')]
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
$zh = (Get-UICulture).Name -like 'zh*'
$script:MarkerName = '.superdecoder-install'
$script:MarkerText = 'SuperDecoder App v2'
$script:ShortcutName = 'Super Decoder.lnk'
$script:MandatoryAppFiles = @(
    'SuperDecoder.exe',
    'SuperDecoder.dll',
    'SuperDecoder.Dsp.dll',
    'SuperDecoder.Ftx.dll',
    'coreclr.dll',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md',
    'NOTICE.txt',
    'licenses/ft8_lib-LICENSE.txt',
    'licenses/ft8_lib-PATCHES.md',
    'licenses/kissfft-BSD-3-Clause.txt'
)

function Localize-Message {
    param([string]$en, [string]$cn)
    if ($zh) { $cn } else { $en }
}

if ($Help) {
    $lines = if ($zh) {
        @(
            '用法：Install.cmd [选项]'
            '  （无选项）              选择 SDR#，安装应用和 Super Decoder Connector 插件'
            '  -SdrSharp <路径>        直接指定 SDR#，不显示文件选择框'
            '  -AppOnly                仅安装或卸载应用（不需要 SDR# 或插件）'
            '  -UpdateOnly             仅升级已安装的 Super Decoder（未安装时报错）'
            '  -AllowDowngrade         允许用旧版本安装包替换已安装的较新版本'
            '  -DesktopShortcut        创建或更新桌面快捷方式'
            '  -Uninstall              卸载应用、Super Decoder Connector 插件和本安装器创建的快捷方式'
            '  -Quiet                  不显示对话框，仅输出结果；不改动开始菜单快捷方式，桌面快捷方式仅在指定 -DesktopShortcut 时改动'
            '  -InstallRoot <目录>     覆盖 App 的父目录（默认 LocalAppData\SuperDecoder）'
        )
    } else {
        @(
            'Usage: Install.cmd [options]'
            '  (no options)            Choose SDR# and install app + Super Decoder Connector plugin'
            '  -SdrSharp <path>        Use this SDR# executable without a file picker'
            '  -AppOnly                Install or remove only the app (no SDR# or plugin)'
            '  -UpdateOnly             Upgrade an existing Super Decoder install only (fail if not installed)'
            '  -AllowDowngrade         Allow replacing a newer installed version with an older package'
            '  -DesktopShortcut        Create or update the desktop shortcut'
            '  -Uninstall              Remove the app, Super Decoder Connector plugin, and our shortcuts'
            '  -Quiet                  No dialogs; print the result; never touch Start menu, touch desktop only with -DesktopShortcut'
            '  -InstallRoot <dir>      Override parent of App (default: LocalAppData\SuperDecoder)'
        )
    }
    Write-Output ($lines -join [Environment]::NewLine)
    return
}

if (-not $Quiet) { Add-Type -AssemblyName System.Windows.Forms }

function ConvertTo-ArchitectureName {
    param([string]$Name)
    if ([string]::IsNullOrWhiteSpace($Name)) { return $null }
    switch ($Name.Trim().ToUpperInvariant()) {
        'X86' { return 'x86' }
        'X64' { return 'x64' }
        'AMD64' { return 'x64' }
        'ARM64' { return 'arm64' }
    }
    return $null
}

function Get-OsArchitecture {
    try {
        $name = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        $arch = ConvertTo-ArchitectureName $name
        if ($arch) { return $arch }
    } catch {
        try {
            Add-Type -AssemblyName System.Runtime.InteropServices.RuntimeInformation -ErrorAction Stop
            $name = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
            $arch = ConvertTo-ArchitectureName $name
            if ($arch) { return $arch }
        } catch { }
    }
    foreach ($name in @($env:PROCESSOR_ARCHITEW6432, $env:PROCESSOR_ARCHITECTURE)) {
        $arch = ConvertTo-ArchitectureName $name
        if ($arch) { return $arch }
    }
    throw (Localize-Message 'Unsupported Windows architecture.' '不支持的 Windows 架构。')
}

function Get-PeArchitecture {
    param([string]$Path)
    $stream = [IO.File]::Open(
        $Path,
        [IO.FileMode]::Open,
        [IO.FileAccess]::Read,
        [IO.FileShare]::ReadWrite)
    try {
        if ($stream.Length -lt 64) { throw 'Invalid PE file' }
        $reader = New-Object -TypeName System.IO.BinaryReader -ArgumentList $stream
        try {
            $stream.Position = 60
            $peOffset = [int64]$reader.ReadUInt32()
            if ($peOffset + 6 -gt $stream.Length) { throw 'Invalid PE file' }
            $stream.Position = $peOffset
            if ($reader.ReadUInt32() -ne 17744) { throw 'Invalid PE file' }
            $machine = $reader.ReadUInt16()
        } finally {
            $reader.Dispose()
        }
    } finally {
        $stream.Dispose()
    }
    switch ($machine) {
        0x014c { return 'x86' }
        0x8664 { return 'x64' }
        0xAA64 { return 'arm64' }
    }
    return $null
}

function Assert-AppArchitectureCompatible {
    param([string]$AppArch, [string]$OsArch)
    if ($OsArch -eq 'x86' -and $AppArch -eq 'x86') { return }
    if ($OsArch -eq 'x64' -and ($AppArch -eq 'x64' -or $AppArch -eq 'x86')) { return }
    if ($OsArch -eq 'arm64') {
        # Native ARM64, emulated x86 (Windows 10/11), and emulated x64 (Windows 11).
        if ($AppArch -eq 'arm64' -or $AppArch -eq 'x86') { return }
        if ($AppArch -eq 'x64') {
            if ([Environment]::OSVersion.Version.Build -ge 22000) { return }
            throw (Localize-Message 'An x64 app requires Windows 11 on ARM64.' 'ARM64 上运行 x64 应用需要 Windows 11。')
        }
    }
    throw (Localize-Message "The app package architecture ($AppArch) is not compatible with $OsArch Windows." "应用包架构（$AppArch）与 $OsArch Windows 不兼容。")
}

function Test-AppInstallation {
    param([string]$Directory)
    if (-not [IO.Directory]::Exists($Directory)) { return $false }
    $marker = [IO.Path]::Combine($Directory, $script:MarkerName)
    if (-not [IO.File]::Exists($marker)) { return $false }
    try {
        return ([IO.File]::ReadAllText($marker).Trim() -eq $script:MarkerText)
    } catch {
        return $false
    }
}

function Get-AppDirectoryState {
    param([string]$Directory)
    if ([IO.File]::Exists($Directory)) {
        throw (Localize-Message "The App path is a file and was left untouched: $Directory" "App 路径是一个文件，已保持原样：$Directory")
    }
    if (-not [IO.Directory]::Exists($Directory)) { return 'Missing' }
    $attributes = [IO.File]::GetAttributes($Directory)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw (Localize-Message "Refusing to touch a linked App directory: $Directory" "拒绝操作链接形式的 App 目录：$Directory")
    }
    if (-not (Test-AppInstallation $Directory)) {
        throw (Localize-Message "App already exists but was not installed by Super Decoder; left untouched: $Directory" "App 已存在但不是由 Super Decoder 安装的，已保持原样：$Directory")
    }
    Assert-NoReparsePointsInTree $Directory
    return 'Ours'
}

function Test-IsReparsePoint {
    param([string]$Path)
    try {
        $attrs = [IO.File]::GetAttributes($Path)
        return (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0)
    } catch {
        return $false
    }
}

function Assert-NotReparsePoint {
    param([string]$Path, [string]$LabelEn, [string]$LabelCn)
    if (([IO.File]::Exists($Path) -or [IO.Directory]::Exists($Path)) -and (Test-IsReparsePoint $Path)) {
        throw (Localize-Message "Refusing to touch a linked ${LabelEn}: $Path" "拒绝操作链接形式的${LabelCn}：$Path")
    }
}

function Assert-NoReparsePointsInTree {
    param([string]$RootDir)
    Assert-NotReparsePoint $RootDir 'directory' '目录'
    $stack = New-Object 'System.Collections.Generic.Stack[string]'
    $stack.Push($RootDir)
    while ($stack.Count -gt 0) {
        $dir = $stack.Pop()
        foreach ($subDir in [IO.Directory]::GetDirectories($dir)) {
            Assert-NotReparsePoint $subDir 'directory' '目录'
            $stack.Push($subDir)
        }
        foreach ($file in [IO.Directory]::GetFiles($dir)) {
            Assert-NotReparsePoint $file 'file' '文件'
        }
    }
}

function Resolve-InstallRoot {
    param([string]$Override)
    if (-not [string]::IsNullOrWhiteSpace($Override)) {
        $root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Override)
        $root = [IO.Path]::GetFullPath($root)
    } else {
        $base = [Environment]::GetFolderPath('LocalApplicationData')
        if ([string]::IsNullOrWhiteSpace($base)) {
            throw (Localize-Message 'Cannot locate the local application data folder.' '无法定位本地应用数据文件夹。')
        }
        $root = [IO.Path]::GetFullPath([IO.Path]::Combine($base, 'SuperDecoder'))
    }
    if ([IO.File]::Exists($root)) {
        throw (Localize-Message "Install root is a file: $root" "安装根目录是一个文件：$root")
    }
    Assert-NotReparsePoint $root 'install root' '安装根目录'
    return $root
}

function Select-SdrSharpExecutable {
    $picker = New-Object System.Windows.Forms.OpenFileDialog
    try {
        $picker.Title = Localize-Message 'Select the SDR# executable' '请选择 SDR# 主程序'
        $picker.Filter = 'SDR# (SDRSharp*.exe)|SDRSharp*.exe'
        if ($picker.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return $null }
        return $picker.FileName
    } finally {
        $picker.Dispose()
    }
}

function Assert-SdrSharpNotRunning {
    param([string]$ExePath)
    $baseName = [IO.Path]::GetFileNameWithoutExtension($ExePath)
    foreach ($process in @(Get-Process -Name $baseName -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $process.Path } catch { }
        if ($path -and [StringComparer]::OrdinalIgnoreCase.Equals($path, $ExePath)) {
            throw (Localize-Message 'Close SDR# before continuing.' '请先关闭 SDR# 再继续。')
        }
    }
}

function Assert-AppNotRunning {
    param([string]$AppDirectory)
    $prefix = $AppDirectory.TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar
    foreach ($process in @(Get-Process -Name 'SuperDecoder' -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $process.Path } catch { }
        if (-not $path) { continue }
        try { $path = [IO.Path]::GetFullPath($path) } catch { continue }
        if ($path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw (Localize-Message 'Close Super Decoder before continuing.' '请先关闭 Super Decoder 再继续。')
        }
    }
}

function Get-PluginDirectory {
    param([string]$ExePath)
    $folder = 'Plugins'
    $exeDir = [IO.Path]::GetDirectoryName($ExePath)
    $configPath = [IO.Path]::Combine($exeDir, 'SDRSharp.config')
    if ([IO.File]::Exists($configPath)) {
        $config = New-Object System.Xml.XmlDocument
        $config.XmlResolver = $null
        $config.Load($configPath)
        $setting = $config.SelectSingleNode("//add[@key='core.pluginsDirectory']")
        if ($setting) {
            $value = $setting.GetAttribute('value')
            if (-not [string]::IsNullOrWhiteSpace($value)) { $folder = $value }
        }
    }
    if (-not [IO.Path]::IsPathRooted($folder)) {
        $folder = [IO.Path]::Combine($exeDir, $folder)
    }
    return [IO.Path]::GetFullPath($folder)
}

function Get-Sha256Hex {
    param([string]$Path)
    $sha256 = $null
    $stream = $null
    try {
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        $stream = [IO.File]::OpenRead($Path)
        $bytes = $sha256.ComputeHash($stream)
        return [BitConverter]::ToString($bytes).Replace('-', '')
    } finally {
        if ($stream) { $stream.Dispose() }
        if ($sha256) { $sha256.Dispose() }
    }
}

function Get-VerifiedBridgeHash {
    param([string]$Payload)
    if (-not [IO.File]::Exists($Payload)) {
        throw (Localize-Message "Super Decoder Connector package is missing: $Payload" "缺少 Super Decoder Connector 插件包：$Payload")
    }
    $hashFile = "$Payload.sha256"
    if (-not [IO.File]::Exists($hashFile)) {
        throw (Localize-Message "Super Decoder Connector checksum is missing: $hashFile" "缺少 Super Decoder Connector 插件校验文件：$hashFile")
    }
    $raw = [IO.File]::ReadAllText($hashFile).Trim()
    $match = [regex]::Match($raw, '^([0-9A-Fa-f]{64})(?:\s|$)')
    if (-not $match.Success) {
        throw (Localize-Message "Invalid SHA-256 file: $hashFile" "无效的 SHA-256 文件：$hashFile")
    }
    $expected = $match.Groups[1].Value
    $actual = Get-Sha256Hex $Payload
    if ($actual -ne $expected) { throw 'SHA-256 mismatch' }
    return $expected
}

function Read-AppManifest {
    param([string]$ManifestPath)
    if (-not [IO.File]::Exists($ManifestPath)) {
        throw (Localize-Message "App checksum manifest is missing: $ManifestPath" "缺少应用校验清单：$ManifestPath")
    }
    Assert-NotReparsePoint $ManifestPath 'manifest file' '校验清单文件'
    $lines = [IO.File]::ReadAllLines($ManifestPath, [System.Text.Encoding]::UTF8)
    $manifest = New-Object 'System.Collections.Generic.Dictionary[string, string]' ([StringComparer]::OrdinalIgnoreCase)
    $lineNo = 0
    foreach ($line in $lines) {
        $lineNo++
        $match = [regex]::Match($line, '^([0-9A-Fa-f]{64})  (.+)$')
        if (-not $match.Success) {
            throw (Localize-Message "Invalid App.sha256 entry at line ${lineNo}: $ManifestPath" "App.sha256 第 $lineNo 行格式无效：$ManifestPath")
        }
        $hash = $match.Groups[1].Value.ToLowerInvariant()
        $relPath = $match.Groups[2].Value
        if ([string]::IsNullOrWhiteSpace($relPath) -or
            $relPath.Contains('\') -or
            $relPath.Contains(':') -or
            $relPath.StartsWith('/') -or
            $relPath.EndsWith('/') -or
            $relPath.Contains('//') -or
            [IO.Path]::IsPathRooted($relPath)) {
            throw (Localize-Message "Invalid relative path in App.sha256 at line ${lineNo}: $relPath" "App.sha256 第 $lineNo 行包含无效相对路径：$relPath")
        }
        foreach ($segment in $relPath.Split('/')) {
            if ([string]::IsNullOrEmpty($segment) -or $segment -eq '.' -or $segment -eq '..') {
                throw (Localize-Message "Path traversal is not allowed in App.sha256 at line ${lineNo}: $relPath" "App.sha256 第 $lineNo 行不允许路径穿越：$relPath")
            }
        }
        if ([StringComparer]::OrdinalIgnoreCase.Equals($relPath, $script:MarkerName)) {
            throw (Localize-Message "Reserved marker file is not allowed in App.sha256: $relPath" "App.sha256 不允许包含保留标记文件：$relPath")
        }
        if ($manifest.ContainsKey($relPath)) {
            throw (Localize-Message "Duplicate entry in App.sha256: $relPath" "App.sha256 包含重复条目：$relPath")
        }
        $manifest.Add($relPath, $hash)
    }
    if ($manifest.Count -eq 0) {
        throw (Localize-Message "App checksum manifest is empty: $ManifestPath" "应用校验清单为空：$ManifestPath")
    }
    foreach ($requiredFile in $script:MandatoryAppFiles) {
        if (-not $manifest.ContainsKey($requiredFile)) {
            throw (Localize-Message "App manifest is missing required file: $requiredFile" "应用校验清单缺少必需文件：$requiredFile")
        }
    }
    return ,$manifest
}

function Assert-StagedAppValid {
    param(
        [string]$StageDir,
        [System.Collections.Generic.Dictionary[string, string]]$Manifest
    )
    Assert-NoReparsePointsInTree $StageDir
    $stagePrefix = [IO.Path]::GetFullPath($StageDir)
    if (-not $stagePrefix.EndsWith([IO.Path]::DirectorySeparatorChar.ToString())) {
        $stagePrefix += [IO.Path]::DirectorySeparatorChar
    }
    foreach ($entry in $Manifest.GetEnumerator()) {
        $relPath = $entry.Key
        $expectedHash = $entry.Value
        $fullPath = [IO.Path]::GetFullPath([IO.Path]::Combine($StageDir, $relPath.Replace('/', '\')))
        if (-not $fullPath.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw (Localize-Message "Staged file resolves outside staging directory: $relPath" "暂存文件路径超出暂存目录：$relPath")
        }
        if (-not [IO.File]::Exists($fullPath)) {
            throw (Localize-Message "Staged app is missing file: $relPath" "暂存应用缺少文件：$relPath")
        }
        $actualHash = (Get-Sha256Hex $fullPath).ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw (Localize-Message "SHA-256 mismatch for staged file: $relPath" "暂存文件 SHA-256 校验不匹配：$relPath")
        }
    }
    foreach ($file in @(Get-ChildItem -LiteralPath $StageDir -Recurse -File -Force)) {
        $fullPath = [IO.Path]::GetFullPath($file.FullName)
        if (-not $fullPath.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw (Localize-Message "Unexpected file outside staging directory: $fullPath" "暂存目录外存在意外文件：$fullPath")
        }
        $relPath = $fullPath.Substring($stagePrefix.Length).Replace('\', '/')
        if (-not $Manifest.ContainsKey($relPath)) {
            throw (Localize-Message "Unexpected unlisted file in app package: $relPath" "应用包中包含清单外的意外文件：$relPath")
        }
    }
}

function Assert-StagedArchitecture {
    param([string]$StageDir, [string]$OsArch)
    $exePath = [IO.Path]::Combine($StageDir, 'SuperDecoder.exe')
    try {
        $appArch = Get-PeArchitecture $exePath
    } catch {
        throw (Localize-Message "Invalid app executable in package: $exePath" "应用包中的可执行文件无效：$exePath")
    }
    if (-not $appArch) {
        throw (Localize-Message 'Unsupported app architecture. Use an x86, x64, or ARM64 package.' '不支持的应用架构。请使用 x86、x64 或 ARM64 安装包。')
    }
    foreach ($nativeName in @('SuperDecoder.Dsp.dll', 'SuperDecoder.Ftx.dll', 'coreclr.dll')) {
        $nativePath = [IO.Path]::Combine($StageDir, $nativeName)
        try {
            $nativeArch = Get-PeArchitecture $nativePath
        } catch {
            throw (Localize-Message "Invalid binary in package: $nativeName" "应用包中的二进制文件无效：$nativeName")
        }
        if ($nativeArch -ne $appArch) {
            throw (Localize-Message "Architecture mismatch in package: $nativeName ($nativeArch) does not match SuperDecoder.exe ($appArch)." "应用包架构不匹配：$nativeName（$nativeArch）与 SuperDecoder.exe（$appArch）不一致。")
        }
    }
    Assert-AppArchitectureCompatible $appArch $OsArch
    return $appArch
}

function ConvertTo-AppVersion {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    $trimmed = $Text.Trim()
    $plus = $trimmed.IndexOf('+')
    $core = if ($plus -ge 0) { $trimmed.Substring(0, $plus) } else { $trimmed }
    $match = [regex]::Match($core, '^(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?$')
    if (-not $match.Success) { return $null }
    $major = 0; $minor = 0; $patch = 0; $rev = 0
    if (-not [int]::TryParse($match.Groups[1].Value, [ref]$major)) { return $null }
    if (-not [int]::TryParse($match.Groups[2].Value, [ref]$minor)) { return $null }
    if ($match.Groups[3].Success -and -not [int]::TryParse($match.Groups[3].Value, [ref]$patch)) { return $null }
    if ($match.Groups[4].Success -and -not [int]::TryParse($match.Groups[4].Value, [ref]$rev)) { return $null }
    $pre = if ($match.Groups[5].Success) { $match.Groups[5].Value } else { $null }
    return [PSCustomObject]@{
        Major = $major
        Minor = $minor
        Patch = $patch
        Revision = $rev
        PreRelease = $pre
        Display = $core
    }
}

function Get-AppVersion {
    param([string]$AssemblyPath)
    if (-not [IO.File]::Exists($AssemblyPath)) { return $null }
    try {
        $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($AssemblyPath)
    } catch {
        return $null
    }
    $ver = ConvertTo-AppVersion $info.ProductVersion
    if ($ver) { return $ver }
    return (ConvertTo-AppVersion $info.FileVersion)
}

function Compare-AppVersion {
    param($Left, $Right)
    foreach ($prop in @('Major', 'Minor', 'Patch', 'Revision')) {
        $diff = $Left.$prop.CompareTo($Right.$prop)
        if ($diff -ne 0) { return $diff }
    }
    $leftPre = $Left.PreRelease
    $rightPre = $Right.PreRelease
    if ([string]::IsNullOrEmpty($leftPre) -and [string]::IsNullOrEmpty($rightPre)) { return 0 }
    if ([string]::IsNullOrEmpty($leftPre)) { return 1 }
    if ([string]::IsNullOrEmpty($rightPre)) { return -1 }
    $leftParts = $leftPre.Split('.')
    $rightParts = $rightPre.Split('.')
    $count = [Math]::Min($leftParts.Length, $rightParts.Length)
    for ($i = 0; $i -lt $count; $i++) {
        $lNum = 0; $rNum = 0
        $lIsNum = ($leftParts[$i] -match '^\d+$') -and [int]::TryParse($leftParts[$i], [ref]$lNum)
        $rIsNum = ($rightParts[$i] -match '^\d+$') -and [int]::TryParse($rightParts[$i], [ref]$rNum)
        if ($lIsNum -and $rIsNum) {
            $diff = $lNum.CompareTo($rNum)
            if ($diff -ne 0) { return $diff }
        } elseif ($lIsNum) {
            return -1
        } elseif ($rIsNum) {
            return 1
        } else {
            $diff = [StringComparer]::Ordinal.Compare($leftParts[$i], $rightParts[$i])
            if ($diff -ne 0) { return $diff }
        }
    }
    return $leftParts.Length.CompareTo($rightParts.Length)
}

function Assert-NotDowngrade {
    param([string]$InstalledAppDir, [string]$StageDir, [bool]$AllowDowngradeFlag)
    $stagedDll = [IO.Path]::Combine($StageDir, 'SuperDecoder.dll')
    $stagedVer = Get-AppVersion $stagedDll
    if (-not $stagedVer) {
        throw (Localize-Message "Cannot determine version of staged SuperDecoder.dll: $stagedDll" "无法读取暂存 SuperDecoder.dll 的版本号：$stagedDll")
    }
    if ([string]::IsNullOrEmpty($InstalledAppDir)) { return }
    $installedDll = [IO.Path]::Combine($InstalledAppDir, 'SuperDecoder.dll')
    $installedVer = Get-AppVersion $installedDll
    if (-not $installedVer) { return }
    if ((Compare-AppVersion $stagedVer $installedVer) -lt 0 -and -not $AllowDowngradeFlag) {
        throw (Localize-Message ("Refusing to downgrade Super Decoder from {0} to {1}. Pass -AllowDowngrade to override." -f $installedVer.Display, $stagedVer.Display) ("拒绝将 Super Decoder 从 {0} 降级到 {1}。如需强制降级，请传入 -AllowDowngrade。" -f $installedVer.Display, $stagedVer.Display))
    }
}

function Invoke-StagedSelfTest {
    param([string]$StageDir, [int]$TimeoutMs = 15000)
    $stagedExe = [IO.Path]::Combine($StageDir, 'SuperDecoder.exe')
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $stagedExe
    $psi.Arguments = '--self-test'
    $psi.WorkingDirectory = $StageDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $proc = $null
    try {
        $proc = [System.Diagnostics.Process]::Start($psi)
        if (-not $proc) {
            throw (Localize-Message 'Failed to start staged SuperDecoder.exe --self-test.' '无法启动暂存的 SuperDecoder.exe --self-test。')
        }
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($TimeoutMs)) {
            try { $proc.Kill() } catch { }
            try { $proc.WaitForExit(3000) | Out-Null } catch { }
            throw (Localize-Message ("Staged app self-test timed out after {0}s." -f [int]($TimeoutMs / 1000)) ("暂存应用自检超时（超过 {0} 秒）。" -f [int]($TimeoutMs / 1000)))
        }
        $exitCode = $proc.ExitCode
        $stderr = ''
        try {
            if ($errTask.Wait(1000)) { $stderr = $errTask.Result.Trim() }
        } catch { }
        try { $outTask.Wait(1000) | Out-Null } catch { }
        if ($exitCode -ne 0) {
            if ($stderr) {
                throw (Localize-Message "Staged app self-test failed (exit code $exitCode): $stderr" "暂存应用自检失败（退出码 $exitCode）：$stderr")
            }
            throw (Localize-Message "Staged app self-test failed with exit code $exitCode." "暂存应用自检失败，退出码：$exitCode。")
        }
    } finally {
        if ($proc) { $proc.Dispose() }
    }
}

function Copy-DirectoryTree {
    param([string]$Source, [string]$Destination)
    foreach ($item in @(Get-ChildItem -LiteralPath $Source -Force)) {
        Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force
    }
}

function Get-DesktopFolder {
    $desktop = [Environment]::GetFolderPath('Desktop')
    if ([string]::IsNullOrWhiteSpace($desktop) -or -not [IO.Directory]::Exists($desktop)) {
        throw (Localize-Message 'The desktop folder is unavailable.' '无法访问桌面文件夹。')
    }
    return $desktop
}

function Get-StartMenuProgramsFolder {
    $programs = [Environment]::GetFolderPath('Programs')
    if ([string]::IsNullOrWhiteSpace($programs) -or -not [IO.Directory]::Exists($programs)) {
        return $null
    }
    return $programs
}

function New-AppShortcut {
    param([string]$AppExe, [string]$Folder)
    $shell = $null
    $shortcut = $null
    try {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut([IO.Path]::Combine($Folder, $script:ShortcutName))
        $shortcut.TargetPath = $AppExe
        $shortcut.WorkingDirectory = [IO.Path]::GetDirectoryName($AppExe)
        $shortcut.IconLocation = "$AppExe,0"
        $shortcut.Description = 'Super Decoder'
        $shortcut.Save()
    } finally {
        try { if ($shortcut) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) } } catch { }
        try { if ($shell) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) } } catch { }
    }
}

function Get-ShortcutTarget {
    param([string]$ShortcutPath)
    $shell = $null
    $shortcut = $null
    try {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($ShortcutPath)
        return $shortcut.TargetPath
    } catch {
        return $null
    } finally {
        try { if ($shortcut) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) } } catch { }
        try { if ($shell) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) } } catch { }
    }
}

function Remove-AppShortcut {
    param([string]$Folder, [string]$AppExe)
    if ([string]::IsNullOrWhiteSpace($Folder)) { return }
    $shortcutPath = [IO.Path]::Combine($Folder, $script:ShortcutName)
    if (-not [IO.File]::Exists($shortcutPath)) { return }
    $target = Get-ShortcutTarget $shortcutPath
    if (-not $target) { return }
    try {
        $target = [IO.Path]::GetFullPath($target)
        $expected = [IO.Path]::GetFullPath($AppExe)
    } catch {
        return
    }
    if ([StringComparer]::OrdinalIgnoreCase.Equals($target, $expected)) {
        try { [IO.File]::Delete($shortcutPath) } catch { }
    }
}

try {
    if ($UpdateOnly -and $Uninstall) {
        throw (Localize-Message '-UpdateOnly cannot be used with -Uninstall. Use Install.cmd -Uninstall to remove Super Decoder.' '-UpdateOnly 不能与 -Uninstall 同时使用。如需卸载请运行 Install.cmd -Uninstall。')
    }
    $isInteractiveDefault = (-not $Quiet) -and ([string]::IsNullOrWhiteSpace($InstallRoot))
    $root = Resolve-InstallRoot $InstallRoot
    $appDir = [IO.Path]::Combine($root, 'App')
    $appExe = [IO.Path]::Combine($appDir, 'SuperDecoder.exe')
    $appState = Get-AppDirectoryState $appDir

    $pluginDestination = $null
    $pluginFolder = $null
    $sdrArch = $null

    if (-not $AppOnly) {
        if (-not $SdrSharp) {
            if ($Quiet) { throw (Localize-Message 'Missing -SdrSharp path' '缺少 -SdrSharp 路径') }
            $SdrSharp = Select-SdrSharpExecutable
            if (-not $SdrSharp) { return }
        }
        $exe = Get-Item -LiteralPath $SdrSharp -ErrorAction Stop
        if ($exe.PSIsContainer -or
            $exe.Name -notmatch '^SDRSharp(\.dotnet(8|9|10))?\.exe$' -or
            $exe.VersionInfo.FilePrivatePart -lt 1921) {
            throw (Localize-Message 'Select SDR# build 1921 or newer.' '请选择 1921 或更新版的 SDR#。')
        }
        $sdrArch = Get-PeArchitecture $exe.FullName
        if (-not $sdrArch) { throw 'Unsupported SDR# architecture' }
        Assert-SdrSharpNotRunning $exe.FullName
        $pluginFolder = Get-PluginDirectory $exe.FullName
        if ([IO.File]::Exists($pluginFolder)) {
            throw (Localize-Message "Plugin folder is a file: $pluginFolder" "插件目录是一个文件：$pluginFolder")
        }
        $pluginDestination = [IO.Path]::Combine($pluginFolder, 'SDRSharp.SuperDecoderConnector.dll')
        if ([IO.Directory]::Exists($pluginDestination)) {
            throw (Localize-Message "Plugin destination is a directory: $pluginDestination" "插件目标是目录：$pluginDestination")
        }
    }

    if ($Uninstall) {
        if ($appState -eq 'Ours') { Assert-AppNotRunning $appDir }
        if (-not $AppOnly -and [IO.File]::Exists($pluginDestination)) {
            Remove-Item -LiteralPath $pluginDestination -Force -ErrorAction Stop
        }
        if ($appState -eq 'Ours') {
            Remove-Item -LiteralPath $appDir -Recurse -Force -ErrorAction Stop
        }
        if (-not $Quiet -or $DesktopShortcut) {
            Remove-AppShortcut -Folder ([Environment]::GetFolderPath('Desktop')) -AppExe $appExe
        }
        if ($isInteractiveDefault) {
            Remove-AppShortcut -Folder ([Environment]::GetFolderPath('Programs')) -AppExe $appExe
        }

        if ($AppOnly) {
            $message = Localize-Message 'Super Decoder app removed. Cards and settings preserved.' 'Super Decoder 应用已卸载，接收卡片和设置已保留。'
            $outputPath = $appDir
        } else {
            $message = Localize-Message 'Super Decoder and Super Decoder Connector removed. Cards preserved; settings untouched.' 'Super Decoder 和 Super Decoder Connector 已卸载，接收卡片已保留，设置未改动。'
            $outputPath = $pluginDestination
        }
        if ($Quiet) { Write-Output "$message $outputPath" }
        else { [System.Windows.Forms.MessageBox]::Show($message, 'Super Decoder') | Out-Null }
        return
    }

    if ($UpdateOnly -and $appState -ne 'Ours') {
        throw (Localize-Message "No existing Super Decoder installation was found at $appDir. Run Install.cmd to install first." "在 $appDir 未找到现有的 Super Decoder 安装。请先运行 Install.cmd 进行安装。")
    }

    $appSource = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, 'App'))
    if ([StringComparer]::OrdinalIgnoreCase.Equals($appSource, $appDir)) {
        throw (Localize-Message 'InstallRoot cannot be the package directory.' '安装根目录不能是安装包目录。')
    }
    if (-not [IO.Directory]::Exists($appSource)) {
        throw (Localize-Message "App package folder is missing: $appSource" "缺少 App 应用包目录：$appSource")
    }
    Assert-NoReparsePointsInTree $appSource
    $manifestPath = [IO.Path]::Combine($PSScriptRoot, 'App.sha256')
    $manifest = Read-AppManifest $manifestPath
    $osArch = Get-OsArchitecture

    $bridgeSource = [IO.Path]::Combine($PSScriptRoot, 'SDRSharp.SuperDecoderConnector.dll')
    $expectedHash = $null
    if (-not $AppOnly) { $expectedHash = Get-VerifiedBridgeHash $bridgeSource }

    if ($appState -eq 'Ours') { Assert-AppNotRunning $appDir }
    $desktop = $null
    if ($DesktopShortcut) { $desktop = Get-DesktopFolder }
    $startMenu = $null
    if ($isInteractiveDefault) { $startMenu = Get-StartMenuProgramsFolder }

    if (-not [IO.Directory]::Exists($root)) {
        [IO.Directory]::CreateDirectory($root) | Out-Null
    }

    $appArch = $null
    $appStage = $null
    $pluginStage = $null
    $appBackup = $null
    $pluginBackup = $null
    $appCommitted = $false
    $pluginCommitted = $false
    $committed = $false

    try {
        # Stage and fully validate everything before touching an existing installation.
        $appStage = [IO.Path]::Combine($root, '.superdecoder-app-stage-' + [Guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory($appStage) | Out-Null
        Copy-DirectoryTree $appSource $appStage
        Assert-StagedAppValid -StageDir $appStage -Manifest $manifest
        $appArch = Assert-StagedArchitecture -StageDir $appStage -OsArch $osArch
        $existingAppForVersion = if ($appState -eq 'Ours') { $appDir } else { $null }
        Assert-NotDowngrade -InstalledAppDir $existingAppForVersion -StageDir $appStage -AllowDowngradeFlag ([bool]$AllowDowngrade)
        Invoke-StagedSelfTest -StageDir $appStage
        $utf8 = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false
        [IO.File]::WriteAllText([IO.Path]::Combine($appStage, $script:MarkerName), $script:MarkerText, $utf8)

        if (-not $AppOnly) {
            [IO.Directory]::CreateDirectory($pluginFolder) | Out-Null
            $pluginStage = [IO.Path]::Combine($pluginFolder, '.superdecoder-bridge-' + [Guid]::NewGuid().ToString('N') + '.tmp')
            [IO.File]::Copy($bridgeSource, $pluginStage, $false)
            if ((Get-Sha256Hex $pluginStage) -ne $expectedHash) {
                throw 'SHA-256 mismatch'
            }
        }

        # Swap in the app, keeping the previous marked installation as a backup.
        if ($appState -eq 'Ours') {
            $appBackup = [IO.Path]::Combine($root, '.superdecoder-app-backup-' + [Guid]::NewGuid().ToString('N'))
            [IO.Directory]::Move($appDir, $appBackup)
        }
        try {
            [IO.Directory]::Move($appStage, $appDir)
            $appStage = $null
            $appCommitted = $true
        } catch {
            if ($appBackup -and [IO.Directory]::Exists($appBackup) -and -not [IO.Directory]::Exists($appDir)) {
                try {
                    [IO.Directory]::Move($appBackup, $appDir)
                    $appBackup = $null
                } catch { }
            }
            throw
        }

        # Replace any prior Super Decoder Connector plugin; never touch the legacy plugin.
        if (-not $AppOnly) {
            if ([IO.File]::Exists($pluginDestination)) {
                $backupCandidate = [IO.Path]::Combine($pluginFolder, '.superdecoder-bridge-' + [Guid]::NewGuid().ToString('N') + '.bak')
                [IO.File]::Move($pluginDestination, $backupCandidate)
                $pluginBackup = $backupCandidate
            }
            try {
                [IO.File]::Move($pluginStage, $pluginDestination)
                $pluginStage = $null
                $pluginCommitted = $true
            } catch {
                if ($pluginBackup -and [IO.File]::Exists($pluginBackup) -and -not [IO.File]::Exists($pluginDestination)) {
                    try {
                        [IO.File]::Move($pluginBackup, $pluginDestination)
                        $pluginBackup = $null
                    } catch { }
                }
                throw
            }
        }

        if ($DesktopShortcut) { New-AppShortcut -AppExe $appExe -Folder $desktop }
        if ($isInteractiveDefault -and $startMenu) { New-AppShortcut -AppExe $appExe -Folder $startMenu }
        $committed = $true

        # Best-effort cleanup of our own backups only; never touch user data.
        if ($appBackup -and [IO.Directory]::Exists($appBackup)) {
            try { Remove-Item -LiteralPath $appBackup -Recurse -Force -ErrorAction Stop } catch { }
        }
        if ($pluginBackup -and [IO.File]::Exists($pluginBackup)) {
            try { Remove-Item -LiteralPath $pluginBackup -Force -ErrorAction Stop } catch { }
        }
        $appBackup = $null
        $pluginBackup = $null
    } catch {
        $failure = $_
        $rollbackErrors = @()
        if (-not $committed) {
            if ($pluginBackup -or $pluginCommitted) {
                try {
                    if ($pluginBackup -and [IO.File]::Exists($pluginBackup)) {
                        if ([IO.File]::Exists($pluginDestination)) { [IO.File]::Delete($pluginDestination) }
                        [IO.File]::Move($pluginBackup, $pluginDestination)
                        $pluginBackup = $null
                    } elseif ($pluginCommitted -and [IO.File]::Exists($pluginDestination)) {
                        [IO.File]::Delete($pluginDestination)
                    }
                    $pluginCommitted = $false
                } catch {
                    $rollbackErrors += $_.Exception.Message
                }
            }
            if ($appBackup -or $appCommitted) {
                try {
                    if ($appBackup -and [IO.Directory]::Exists($appBackup)) {
                        if ([IO.Directory]::Exists($appDir)) {
                            if (Test-AppInstallation $appDir) {
                                Remove-Item -LiteralPath $appDir -Recurse -Force -ErrorAction Stop
                            } else {
                                throw "App directory is not ours: $appDir"
                            }
                        }
                        [IO.Directory]::Move($appBackup, $appDir)
                        $appBackup = $null
                    } elseif ($appCommitted -and [IO.Directory]::Exists($appDir)) {
                        if (Test-AppInstallation $appDir) {
                            Remove-Item -LiteralPath $appDir -Recurse -Force -ErrorAction Stop
                        } else {
                            throw "App directory is not ours: $appDir"
                        }
                    }
                    $appCommitted = $false
                } catch {
                    $rollbackErrors += $_.Exception.Message
                }
            }
        }
        if ($rollbackErrors.Count -gt 0) {
            $detail = $rollbackErrors -join '; '
            throw (Localize-Message ("{0} Rollback problem: {1}" -f $failure.Exception.Message, $detail) ("{0} 回滚问题：{1}" -f $failure.Exception.Message, $detail))
        }
        throw
    } finally {
        if ($appStage -and [IO.Directory]::Exists($appStage)) {
            try { Remove-Item -LiteralPath $appStage -Recurse -Force -ErrorAction Stop } catch { }
        }
        if ($pluginStage -and [IO.File]::Exists($pluginStage)) {
            try { Remove-Item -LiteralPath $pluginStage -Force -ErrorAction Stop } catch { }
        }
    }

    if ($UpdateOnly) {
        $message = Localize-Message "Super Decoder app updated for $appArch. Connector was not updated; close SDR# and run Install.cmd if upgrading from 2.0.0 or using analog TV." "已为 $appArch 更新 Super Decoder 应用。未更新 Connector 插件；如从 2.0.0 升级或需使用模拟电视，请先关闭 SDR# 后运行 Install.cmd。"
        $outputPath = $appExe
    } elseif ($AppOnly) {
        $message = Localize-Message "Super Decoder app installed for $appArch." "已为 $appArch 安装 Super Decoder 应用。"
        $outputPath = $appExe
    } else {
        $message = Localize-Message "Super Decoder Connector installed for $appArch. Open Super Decoder Connector in the SDR# plugins menu." "已为 $appArch 安装 Super Decoder Connector。请在 SDR# 插件菜单打开 Super Decoder Connector。"
        $outputPath = $pluginDestination
    }
    if ($Quiet) { Write-Output "$message $outputPath" }
    else { [System.Windows.Forms.MessageBox]::Show($message, 'Super Decoder') | Out-Null }
} catch {
    if (-not $Quiet) { [System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'Super Decoder') | Out-Null }
    throw
}

<#
.SYNOPSIS
Acceptance checks for packaged Windows Super Decoder ZIP artifacts.

.DESCRIPTION
Extracts artifacts/SuperDecoder-Windows-<Arch>.zip into an isolated unique
folder with spaces under .local and verifies Install.cmd and Update.cmd
using -InstallRoot and -Quiet without touching user data, shortcuts, or
system settings.
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86')]
    [string]$Arch = 'x64'
)

$ErrorActionPreference = 'Stop'
$zh = (Get-UICulture).Name -like 'zh*'

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Localize-Message {
    param([string]$En, [string]$Cn)
    if ($zh) { $Cn } else { $En }
}

function Write-Pass {
    param([string]$En, [string]$Cn)
    $prefix = Localize-Message '[PASS]' '[通过]'
    Write-Host ("{0} {1}" -f $prefix, (Localize-Message $En $Cn))
}

function Write-Utf8File {
    param([string]$Path, [string]$Text)
    $utf8 = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false
    [IO.File]::WriteAllText($Path, $Text, $utf8)
}

function Assert-Condition {
    param([bool]$Condition, [string]$En, [string]$Cn)
    if (-not $Condition) {
        throw (Localize-Message $En $Cn)
    }
}

function Get-Sha256Lower {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Invoke-WrappedCmd {
    param(
        [string]$CmdPath,
        [string[]]$Arguments
    )
    $prevPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $global:LASTEXITCODE = 0
        $output = @(& $CmdPath @Arguments 2>&1 | ForEach-Object { $_.ToString() })
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevPreference
    }
    return [PSCustomObject]@{
        ExitCode = $exitCode
        Output   = ($output -join [Environment]::NewLine)
    }
}

function New-StubSdrSharpExecutable {
    param(
        [string]$DestinationPath,
        [string]$TargetArch,
        [string]$TempDirectory
    )
    $source = @'
using System.Reflection;
[assembly: AssemblyFileVersion("1.0.0.1921")]
internal static class StubSdrSharp
{
    public static void Main() { }
}
'@
    [IO.Directory]::CreateDirectory($TempDirectory) | Out-Null
    $provider = New-Object Microsoft.CSharp.CSharpCodeProvider
    try {
        $params = New-Object System.CodeDom.Compiler.CompilerParameters
        $params.GenerateExecutable = $true
        $params.GenerateInMemory = $false
        $params.OutputAssembly = $DestinationPath
        $params.CompilerOptions = "/platform:$TargetArch"
        $params.TempFiles = New-Object System.CodeDom.Compiler.TempFileCollection($TempDirectory, $false)
        $result = $provider.CompileAssemblyFromSource($params, $source)
        if ($result.Errors.HasErrors) {
            $details = @($result.Errors | ForEach-Object { $_.ToString() }) -join '; '
            throw (Localize-Message "Failed to build stub SDRSharp.dotnet8.exe: $details" "生成占位 SDRSharp.dotnet8.exe 失败：$details")
        }
    } finally {
        $provider.Dispose()
    }
    $stubItem = Get-Item -LiteralPath $DestinationPath -ErrorAction Stop
    Assert-Condition ($stubItem.VersionInfo.FilePrivatePart -ge 1921) `
        "Stub SDR# FilePrivatePart must be >= 1921 (actual: $($stubItem.VersionInfo.FilePrivatePart))." `
        "占位 SDR# 的 FilePrivatePart 必须 >= 1921（实际：$($stubItem.VersionInfo.FilePrivatePart)）。"
}

function Copy-PackageCopy {
    param([string]$SourceDir, [string]$DestinationDir)
    [IO.Directory]::CreateDirectory($DestinationDir) | Out-Null
    foreach ($item in @(Get-ChildItem -LiteralPath $SourceDir -Force)) {
        Copy-Item -LiteralPath $item.FullName -Destination $DestinationDir -Recurse -Force
    }
}

function Remove-TreeNoReparse {
    param([string]$Directory)
    if (-not [IO.Directory]::Exists($Directory)) { return }
    $attrs = [IO.File]::GetAttributes($Directory)
    if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        [IO.Directory]::Delete($Directory, $false)
        return
    }
    foreach ($file in [IO.Directory]::GetFiles($Directory)) {
        $fileAttrs = [IO.File]::GetAttributes($file)
        if (($fileAttrs -band [IO.FileAttributes]::ReadOnly) -ne 0) {
            [IO.File]::SetAttributes($file, ($fileAttrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
        }
        [IO.File]::Delete($file)
    }
    foreach ($subDir in [IO.Directory]::GetDirectories($Directory)) {
        Remove-TreeNoReparse -Directory $subDir
    }
    if (($attrs -band [IO.FileAttributes]::ReadOnly) -ne 0) {
        [IO.File]::SetAttributes($Directory, ($attrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
    }
    [IO.Directory]::Delete($Directory, $false)
}

function Remove-TestSandbox {
    param(
        [string]$SandboxPath,
        [string]$ExpectedSandboxPath,
        [string]$LocalRoot
    )
    if ([string]::IsNullOrWhiteSpace($SandboxPath) -or [string]::IsNullOrWhiteSpace($ExpectedSandboxPath)) { return }
    $fullSandbox = [IO.Path]::GetFullPath($SandboxPath)
    $fullExpected = [IO.Path]::GetFullPath($ExpectedSandboxPath)
    $fullLocal = [IO.Path]::GetFullPath($LocalRoot)
    $localPrefix = $fullLocal.TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar

    if (-not [StringComparer]::OrdinalIgnoreCase.Equals($fullSandbox, $fullExpected)) {
        throw (Localize-Message "Refusing to clean unexpected path: $fullSandbox" "拒绝清理非预期路径：$fullSandbox")
    }
    if (-not $fullSandbox.StartsWith($localPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw (Localize-Message "Refusing to clean path outside .local: $fullSandbox" "拒绝清理 .local 之外的路径：$fullSandbox")
    }
    $leaf = [IO.Path]::GetFileName($fullSandbox.TrimEnd([char[]]@('\', '/')))
    if (-not $leaf.StartsWith('package checks ', [StringComparison]::OrdinalIgnoreCase)) {
        throw (Localize-Message "Refusing to clean unrecognized sandbox folder: $fullSandbox" "拒绝清理未识别的测试沙箱目录：$fullSandbox")
    }
    if ([IO.Directory]::Exists($fullLocal) -and (([IO.File]::GetAttributes($fullLocal) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
        throw (Localize-Message "Refusing to traverse reparse point: $fullLocal" "拒绝遍历链接目录：$fullLocal")
    }
    Remove-TreeNoReparse -Directory $fullSandbox
}

$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$zipPath = Join-Path $repoRoot ("artifacts\SuperDecoder-Windows-{0}.zip" -f $Arch)
Assert-Condition ([IO.File]::Exists($zipPath)) `
    "Package archive not found: $zipPath" `
    "未找到安装包压缩文件：$zipPath"

$localRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot '.local'))
$sandboxId = [Guid]::NewGuid().ToString('N')
$sandboxPath = [IO.Path]::GetFullPath((Join-Path $localRoot ("package checks $Arch $sandboxId")))
$expectedSandboxPath = $sandboxPath

try {
    [IO.Directory]::CreateDirectory($sandboxPath) | Out-Null

    $cleanPkgDir = Join-Path $sandboxPath 'extracted package'
    $installRoot = Join-Path $sandboxPath 'install root'
    $appDir = Join-Path $installRoot 'App'
    $sdrDir = Join-Path $sandboxPath 'SDRSharp Host'
    $pluginsDir = Join-Path $sdrDir 'Plugins'
    $stubExe = Join-Path $sdrDir 'SDRSharp.dotnet8.exe'
    $compilerTemp = Join-Path $sandboxPath 'compiler temp'

    [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $cleanPkgDir)

    $installCmd = Join-Path $cleanPkgDir 'Install.cmd'
    $updateCmd = Join-Path $cleanPkgDir 'Update.cmd'
    $pkgConnector = Join-Path $cleanPkgDir 'SDRSharp.SuperDecoderConnector.dll'
    $pkgManifest = Join-Path $cleanPkgDir 'App.sha256'
    foreach ($required in @($installCmd, $updateCmd, $pkgConnector, $pkgManifest, (Join-Path $cleanPkgDir 'App\SuperDecoder.exe'))) {
        Assert-Condition ([IO.File]::Exists($required)) `
            "Extracted package is missing: $required" `
            "解压后的安装包缺少文件：$required"
    }

    # 1. Update.cmd must reject a missing installation.
    $res = Invoke-WrappedCmd -CmdPath $updateCmd -Arguments @('-Quiet', '-InstallRoot', $installRoot)
    Assert-Condition ($res.ExitCode -ne 0) `
        "Update.cmd should fail when no app is installed. Output: $($res.Output)" `
        "未安装应用时 Update.cmd 应失败。输出：$($res.Output)"
    Assert-Condition (-not [IO.Directory]::Exists($appDir)) `
        "Update.cmd must not create App directory when missing install is rejected: $appDir" `
        "Update.cmd 拒绝未安装目标时不应创建 App 目录：$appDir"
    Write-Pass 'Update.cmd rejected missing installation' 'Update.cmd 已拒绝未安装的目标'

    # 2. Install.cmd with isolated stub SDRSharp.dotnet8.exe and legacy plugin sentinel.
    [IO.Directory]::CreateDirectory($pluginsDir) | Out-Null
    New-StubSdrSharpExecutable -DestinationPath $stubExe -TargetArch $Arch -TempDirectory $compilerTemp

    $legacyPluginPath = Join-Path $pluginsDir 'SDRSharp.SuperDecoder.dll'
    $legacyContent = "legacy-plugin-sentinel-$sandboxId"
    Write-Utf8File -Path $legacyPluginPath -Text $legacyContent
    $legacyHash = Get-Sha256Lower -Path $legacyPluginPath

    $res = Invoke-WrappedCmd -CmdPath $installCmd -Arguments @('-SdrSharp', $stubExe, '-Quiet', '-InstallRoot', $installRoot)
    Assert-Condition ($res.ExitCode -eq 0) `
        "Install.cmd failed with exit code $($res.ExitCode). Output: $($res.Output)" `
        "Install.cmd 失败，退出码 $($res.ExitCode)。输出：$($res.Output)"

    $installedExe = Join-Path $appDir 'SuperDecoder.exe'
    $installedConnector = Join-Path $pluginsDir 'SDRSharp.SuperDecoderConnector.dll'
    Assert-Condition ([IO.File]::Exists($installedExe)) `
        "Installed SuperDecoder.exe missing: $installedExe" `
        "未找到已安装的 SuperDecoder.exe：$installedExe"
    Assert-Condition ([IO.File]::Exists($installedConnector)) `
        "Installed connector missing: $installedConnector" `
        "未找到已安装的连接器：$installedConnector"

    $expectedConnectorHash = Get-Sha256Lower -Path $pkgConnector
    $actualConnectorHash = Get-Sha256Lower -Path $installedConnector
    Assert-Condition ($actualConnectorHash -eq $expectedConnectorHash) `
        "Connector hash mismatch: expected $expectedConnectorHash, got $actualConnectorHash" `
        "连接器哈希不匹配：预期 $expectedConnectorHash，实际 $actualConnectorHash"
    Assert-Condition ([IO.File]::Exists($legacyPluginPath) -and ((Get-Sha256Lower -Path $legacyPluginPath) -eq $legacyHash)) `
        'Legacy plugin sentinel was modified or removed during install.' `
        '安装过程中旧版插件哨兵被修改或删除。'
    Write-Pass 'Install.cmd installed app and connector, preserving legacy plugin' 'Install.cmd 已安装应用与连接器，并保留旧版插件'

    # 3. Update.cmd app-only success preserving settings/cards sentinels and connector timestamp.
    $settingsPath = Join-Path $installRoot 'studio-settings.json'
    $cardsDir = Join-Path $installRoot 'Cards'
    $cardPath = Join-Path $cardsDir 'sentinel-card.html'
    [IO.Directory]::CreateDirectory($cardsDir) | Out-Null
    $settingsContent = '{"sentinel":"keep-settings"}'
    $cardContent = '<html><body>keep-card</body></html>'
    Write-Utf8File -Path $settingsPath -Text $settingsContent
    Write-Utf8File -Path $cardPath -Text $cardContent

    $fixedConnectorTime = New-Object System.DateTime(2024, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)
    [IO.File]::SetLastWriteTimeUtc($installedConnector, $fixedConnectorTime)
    $preUpdateSentinel = Join-Path $appDir 'pre-update-sentinel.txt'
    Write-Utf8File -Path $preUpdateSentinel -Text 'replace-me'

    $res = Invoke-WrappedCmd -CmdPath $updateCmd -Arguments @('-Quiet', '-InstallRoot', $installRoot)
    Assert-Condition ($res.ExitCode -eq 0) `
        "Update.cmd failed with exit code $($res.ExitCode). Output: $($res.Output)" `
        "Update.cmd 失败，退出码 $($res.ExitCode)。输出：$($res.Output)"
    Assert-Condition (-not [IO.File]::Exists($preUpdateSentinel)) `
        'Update.cmd did not replace the installed App directory.' `
        'Update.cmd 未替换已安装的 App 目录。'
    Assert-Condition ([IO.File]::Exists($settingsPath) -and ([IO.File]::ReadAllText($settingsPath) -eq $settingsContent)) `
        'Update.cmd did not preserve settings sentinel.' `
        'Update.cmd 未保留设置哨兵文件。'
    Assert-Condition ([IO.File]::Exists($cardPath) -and ([IO.File]::ReadAllText($cardPath) -eq $cardContent)) `
        'Update.cmd did not preserve cards sentinel.' `
        'Update.cmd 未保留卡片哨兵文件。'
    $connectorTimeAfter = [IO.File]::GetLastWriteTimeUtc($installedConnector)
    Assert-Condition ($connectorTimeAfter -eq $fixedConnectorTime -and ((Get-Sha256Lower -Path $installedConnector) -eq $expectedConnectorHash)) `
        "Update.cmd touched connector plugin (timestamp before: $fixedConnectorTime, after: $connectorTimeAfter)." `
        "Update.cmd 改动了连接器插件（原时间戳：$fixedConnectorTime，更新后：$connectorTimeAfter）。"
    Write-Pass 'Update.cmd updated app only, preserving user data and connector timestamp' 'Update.cmd 仅更新应用，并保留用户数据与连接器时间戳'

    # 4. Integrity & traversal failures must fail and preserve the installed App sentinel.
    $installedAppSentinel = Join-Path $appDir 'installed-app-sentinel.txt'
    $installedAppSentinelContent = "preserve-installed-app-$sandboxId"
    Write-Utf8File -Path $installedAppSentinel -Text $installedAppSentinelContent

    $failureCases = @(
        @{
            Name   = 'missing runtime'
            En     = 'Update.cmd rejected missing runtime file and preserved installed app'
            Cn     = 'Update.cmd 已拒绝缺少运行时文件的包并保留已安装应用'
            Tamper = {
                param($pkgDir)
                $target = Join-Path $pkgDir 'App\coreclr.dll'
                Assert-Condition ([IO.File]::Exists($target)) "Missing expected runtime file: $target" "缺少预期运行时文件：$target"
                [IO.File]::Delete($target)
            }
        },
        @{
            Name   = 'modified runtime'
            En     = 'Update.cmd rejected modified runtime file and preserved installed app'
            Cn     = 'Update.cmd 已拒绝被修改运行时文件的包并保留已安装应用'
            Tamper = {
                param($pkgDir)
                $target = Join-Path $pkgDir 'App\coreclr.dll'
                Assert-Condition ([IO.File]::Exists($target)) "Missing expected runtime file: $target" "缺少预期运行时文件：$target"
                $fs = [IO.File]::Open($target, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try { $fs.WriteByte(0) } finally { $fs.Dispose() }
            }
        },
        @{
            Name   = 'extra runtime'
            En     = 'Update.cmd rejected extra runtime file and preserved installed app'
            Cn     = 'Update.cmd 已拒绝多余运行时文件的包并保留已安装应用'
            Tamper = {
                param($pkgDir)
                Write-Utf8File -Path (Join-Path $pkgDir 'App\unexpected-extra.dll') -Text 'unexpected'
            }
        },
        @{
            Name   = 'manifest traversal'
            En     = 'Update.cmd rejected manifest traversal and preserved installed app'
            Cn     = 'Update.cmd 已拒绝清单路径穿越并保留已安装应用'
            Tamper = {
                param($pkgDir)
                $outsideFile = Join-Path $pkgDir 'Install.ps1'
                $outsideHash = Get-Sha256Lower -Path $outsideFile
                $manifestPath = Join-Path $pkgDir 'App.sha256'
                $existing = [IO.File]::ReadAllText($manifestPath)
                if (-not $existing.EndsWith("`n")) { $existing += [Environment]::NewLine }
                Write-Utf8File -Path $manifestPath -Text ($existing + "$outsideHash  ../Install.ps1" + [Environment]::NewLine)
            }
        }
    )

    foreach ($case in $failureCases) {
        $tamperedDir = Join-Path $sandboxPath ("tampered " + $case.Name)
        Copy-PackageCopy -SourceDir $cleanPkgDir -DestinationDir $tamperedDir
        & $case.Tamper $tamperedDir

        $tamperedUpdateCmd = Join-Path $tamperedDir 'Update.cmd'
        $res = Invoke-WrappedCmd -CmdPath $tamperedUpdateCmd -Arguments @('-Quiet', '-InstallRoot', $installRoot)
        Assert-Condition ($res.ExitCode -ne 0) `
            "Update.cmd unexpectedly succeeded for '$($case.Name)'. Output: $($res.Output)" `
            "Update.cmd 在“$($case.Name)”用例下意外成功。输出：$($res.Output)"
        Assert-Condition ([IO.File]::Exists($installedAppSentinel) -and ([IO.File]::ReadAllText($installedAppSentinel) -eq $installedAppSentinelContent)) `
            "Installed app sentinel was lost after failed update '$($case.Name)'." `
            "失败更新“$($case.Name)”后已安装应用哨兵丢失。"
        Assert-Condition ([IO.File]::Exists($settingsPath) -and ([IO.File]::ReadAllText($settingsPath) -eq $settingsContent)) `
            "Settings sentinel was lost after failed update '$($case.Name)'." `
            "失败更新“$($case.Name)”后设置哨兵丢失。"
        Assert-Condition ([IO.File]::Exists($cardPath) -and ([IO.File]::ReadAllText($cardPath) -eq $cardContent)) `
            "Cards sentinel was lost after failed update '$($case.Name)'." `
            "失败更新“$($case.Name)”后卡片哨兵丢失。"
        Write-Pass $case.En $case.Cn
    }

    # 5. Uninstall must remove app and connector while preserving user data and legacy plugin.
    $res = Invoke-WrappedCmd -CmdPath $installCmd -Arguments @('-Uninstall', '-SdrSharp', $stubExe, '-Quiet', '-InstallRoot', $installRoot)
    Assert-Condition ($res.ExitCode -eq 0) `
        "Install.cmd -Uninstall failed with exit code $($res.ExitCode). Output: $($res.Output)" `
        "Install.cmd -Uninstall 失败，退出码 $($res.ExitCode)。输出：$($res.Output)"
    Assert-Condition (-not [IO.Directory]::Exists($appDir)) `
        "App directory still exists after uninstall: $appDir" `
        "卸载后 App 目录仍存在：$appDir"
    Assert-Condition (-not [IO.File]::Exists($installedConnector)) `
        "Connector plugin still exists after uninstall: $installedConnector" `
        "卸载后连接器插件仍存在：$installedConnector"
    Assert-Condition ([IO.File]::Exists($settingsPath) -and ([IO.File]::ReadAllText($settingsPath) -eq $settingsContent)) `
        'Uninstall did not preserve settings sentinel.' `
        '卸载未保留设置哨兵文件。'
    Assert-Condition ([IO.File]::Exists($cardPath) -and ([IO.File]::ReadAllText($cardPath) -eq $cardContent)) `
        'Uninstall did not preserve cards sentinel.' `
        '卸载未保留卡片哨兵文件。'
    Assert-Condition ([IO.File]::Exists($legacyPluginPath) -and ((Get-Sha256Lower -Path $legacyPluginPath) -eq $legacyHash)) `
        'Uninstall modified or removed legacy plugin sentinel.' `
        '卸载修改或删除了旧版插件哨兵。'
    Write-Pass 'Install.cmd -Uninstall removed app and connector, preserving user data and legacy plugin' 'Install.cmd -Uninstall 已卸载应用与连接器，并保留用户数据与旧版插件'

    Write-Host (Localize-Message "All package checks passed ($Arch)." "全部安装包验收检查通过（$Arch）。")
} finally {
    Remove-TestSandbox -SandboxPath $sandboxPath -ExpectedSandboxPath $expectedSandboxPath -LocalRoot $localRoot
}

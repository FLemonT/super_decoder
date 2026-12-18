param([string]$SdrSharp, [switch]$Uninstall, [switch]$Quiet)
$ErrorActionPreference = 'Stop'
$zh = (Get-UICulture).Name -like 'zh*'
function Localize-Message($en, $cn) { if ($zh) { $cn } else { $en } }
if (!$Quiet) { Add-Type -AssemblyName System.Windows.Forms }
try {
    if (!$SdrSharp) {
        if ($Quiet) { throw 'Missing -SdrSharp path' }
        $picker = New-Object System.Windows.Forms.OpenFileDialog
        $picker.Title = Localize-Message 'Select the SDR# executable' '请选择 SDR# 主程序'
        $picker.Filter = 'SDR# (SDRSharp*.exe)|SDRSharp*.exe'
        if ($picker.ShowDialog() -ne 'OK') { return }
        $SdrSharp = $picker.FileName
        $picker.Dispose()
    }
    $exe = Get-Item -LiteralPath $SdrSharp
    if ($exe.Name -notmatch '^SDRSharp(\.dotnet(8|9|10))?\.exe$' -or $exe.VersionInfo.FilePrivatePart -lt 1921) {
        throw (Localize-Message 'Select SDR# build 1921 or newer.' '请选择 1921 或更新版的 SDR#。')
    }
    $reader = New-Object IO.BinaryReader([IO.File]::OpenRead($exe.FullName))
    try {
        $reader.BaseStream.Position = 60
        $reader.BaseStream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 17744) { throw 'Invalid PE file' }
        $arch = switch ($reader.ReadUInt16()) {
            332 { 'x86' }
            34404 { 'x64' }
            43620 { 'ARM64' }
            default { throw 'Unsupported SDR# architecture' }
        }
    } finally { $reader.Dispose() }
    if (Get-Process -Name $exe.BaseName -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe.FullName }) {
        throw (Localize-Message 'Close SDR# before continuing.' '请先关闭 SDR# 再继续。')
    }
    $folder = 'Plugins'
    $cfg = Join-Path $exe.DirectoryName 'SDRSharp.config'
    if (Test-Path -LiteralPath $cfg) {
        $config = New-Object Xml.XmlDocument
        $config.XmlResolver = $null
        $config.Load($cfg)
        $setting = $config.SelectSingleNode("//add[@key='core.pluginsDirectory']")
        if ($setting -and $setting.value) { $folder = $setting.value }
    }
    if (![IO.Path]::IsPathRooted($folder)) { $folder = Join-Path $exe.DirectoryName $folder }
    $folder = [IO.Path]::GetFullPath($folder)
    $name = 'SDRSharp.SuperDecoder.dll'
    $destination = Join-Path $folder $name
    if ($Uninstall) {
        if (Test-Path -LiteralPath $destination -PathType Leaf) { Remove-Item -LiteralPath $destination }
        $message = Localize-Message 'Plugin removed. Cards preserved.' '插件已卸载，接收卡片已保留。'
    } else {
        $payload = Join-Path $PSScriptRoot $name
        $expected = (Get-Content -LiteralPath "$payload.sha256" -Raw).Trim()
        if ((Get-FileHash -LiteralPath $payload).Hash -ne $expected) { throw 'SHA-256 mismatch' }
        [IO.Directory]::CreateDirectory($folder) | Out-Null
        $stage = Join-Path $folder ([IO.Path]::GetRandomFileName())
        try {
            [IO.File]::Copy($payload, $stage)
            if ([IO.File]::Exists($destination)) { [IO.File]::Replace($stage, $destination, "$destination.bak") }
            else { [IO.File]::Move($stage, $destination) }
        } finally { if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage } }
        $message = Localize-Message "Installed for $arch. Open Super Decoder in the SDR# plugins menu." "已为 $arch 安装。请在 SDR# 插件菜单打开 Super Decoder。"
    }
    if ($Quiet) { Write-Output "$message $destination" }
    else { [Windows.Forms.MessageBox]::Show($message, 'Super Decoder') | Out-Null }
} catch {
    if (!$Quiet) { [Windows.Forms.MessageBox]::Show($_.Exception.Message, 'Super Decoder') | Out-Null }
    throw
}

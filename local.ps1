# Dot source this in a build shell. All tool caches stay inside the checkout.
$localRoot = Join-Path $PSScriptRoot '.local'
$env:DOTNET_CLI_HOME = $localRoot
$env:NUGET_PACKAGES = Join-Path $localRoot 'packages'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:TEMP = Join-Path $localRoot 'tmp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force $env:TEMP | Out-Null
$dotnet = Join-Path $localRoot 'dotnet8\dotnet.exe'
if (!(Test-Path $dotnet)) { $dotnet = 'dotnet' }

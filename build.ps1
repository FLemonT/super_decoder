param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\local.ps1"
Push-Location $PSScriptRoot
try {
    & $dotnet build src -c Release
    if ($LASTEXITCODE) { throw "Build failed" }
    if (!$SkipTests) {
        & $dotnet run --project tests -c Release
        if ($LASTEXITCODE) { throw "Tests failed" }
    }
    $destination = 'installer\SDRSharp.SuperDecoder.dll'
    Copy-Item src\bin\Release\net8.0-windows\SDRSharp.SuperDecoder.dll $destination
    (Get-FileHash $destination).Hash | Set-Content "$destination.sha256" -Encoding ASCII
    New-Item -ItemType Directory -Force artifacts | Out-Null
    $package = 'artifacts\SuperDecoder-Windows-AnyCPU.zip'
    Compress-Archive -LiteralPath @('installer\Install.cmd','installer\Install.ps1',$destination,"$destination.sha256") -DestinationPath $package -Force
    "$((Get-FileHash $package).Hash.ToLowerInvariant())  $(Split-Path $package -Leaf)" |
        Set-Content "$package.sha256" -Encoding ASCII
} finally { Pop-Location }

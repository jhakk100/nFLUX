param([ValidateSet("win-x64","win-arm64")][string]$Runtime="win-x64")
$ErrorActionPreference = "Stop"
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    [xml]$Project = Get-Content src/Flux.Desktop/Flux.Desktop.csproj
    $Version = [string]$Project.Project.PropertyGroup.Version
    if ($Version -notmatch '^[a-zA-Z0-9.-]+$') { throw "Invalid project version" }
    $Tag = "v$Version-" + [DateTime]::UtcNow.ToString("yyyyMMddTHHmmssZ")
    $Base = "artifacts/$Tag"
    if (Test-Path $Base) { throw "Build path already exists; preserving it." }
    New-Item -ItemType Directory -Path $Base | Out-Null
    $Out = "$Base/$Runtime"
    dotnet publish src/Flux.Desktop/Flux.Desktop.csproj -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false -nodeReuse:false -m:1 -o $Out
    if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
    foreach ($Doc in @("QUICKSTART.md","RELEASE_V06.md")) { if (Test-Path $Doc) { Copy-Item $Doc $Out } }
    $Archive = "$Base/nflux-$Runtime.zip"
    Compress-Archive -Path "$Out/*" -DestinationPath $Archive
    Get-FileHash $Archive -Algorithm SHA256
} finally { Pop-Location }

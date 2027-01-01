<#
.SYNOPSIS
    发布上位机和模拟储能柜为 win-x64 自包含单文件 exe，并打成 zip。

.EXAMPLE
    ./scripts/publish.ps1                 # 版本号 0.0.0-local
    ./scripts/publish.ps1 -Version 1.0.0  # 指定版本号
#>
param(
    [string]$Version = "0.0.0-local",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "artifacts"
$stage = Join-Path $out "EssMonitor-$Runtime"

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $stage | Out-Null

$common = @(
    "-c", "Release",
    "-r", $Runtime,
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",  # SQLite、SkiaSharp 的原生库打进 exe
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=None",
    "-p:Version=$Version",
    "-o", $stage
)

foreach ($project in "src/EssMonitor.App", "src/EssMonitor.Simulator") {
    Write-Host "发布 $project ..."
    dotnet publish (Join-Path $root $project) @common
    if ($LASTEXITCODE -ne 0) { throw "发布 $project 失败" }
}

Copy-Item (Join-Path $root "README.md") $stage
Copy-Item (Join-Path $root "docs/protocol.md") $stage
Copy-Item (Join-Path $root "docs/maps") $stage -Recurse
Copy-Item (Join-Path $root "src/EssMonitor.Protocol/Pcs/pcs.json") (Join-Path $stage "maps/pcs-builtin.json")
Copy-Item (Join-Path $root "src/EssMonitor.Protocol/Meter/meter.json") (Join-Path $stage "maps/meter-builtin.json")

$zip = Join-Path $out "EssMonitor-$Runtime.zip"
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
Write-Host "完成：$zip"
Get-ChildItem $stage | Format-Table Name, @{ Name = "Size(MB)"; Expression = { [math]::Round($_.Length / 1MB, 1) } }

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "src\BG3ModpackTools.App\BG3ModpackTools.App.csproj"
$outDir = Join-Path $root "dist"
$stageDir = Join-Path $outDir "release"

if (Test-Path $stageDir) {
    Remove-Item -Path $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host "Publishing portable multi-file BG3ModpackTools to $stageDir..."
dotnet publish $proj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $stageDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $stageDir "BG3ModpackTools.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected executable not found at $exePath"
}

# Copy runtime binaries into dist\ (preserving existing dist\data and dist\Vault)
$publishedFiles = Get-ChildItem -Path $stageDir -File
foreach ($file in $publishedFiles) {
    Copy-Item -Path $file.FullName -Destination (Join-Path $outDir $file.Name) -Force
}

$zipPath = Join-Path $outDir "BG3ModpackTools.zip"
if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -Force
if (-not (Test-Path $zipPath)) {
    throw "Expected zip archive not found at $zipPath"
}

Remove-Item -Path $stageDir -Recurse -Force

Write-Host "Published portable files to: $outDir"
Write-Host "Packaged archive (upload to NexusMods / GitHub Releases): $zipPath"

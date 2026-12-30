#requires -Version 7.0
# 默认生成两个独立下载项。网盘合包另附同一份使用说明。
param(
    [string] $BuildDir = (Join-Path $PSScriptRoot '..\.scratch\dist'),
    [string] $ReleaseDir = (Join-Path $PSScriptRoot '..\release'),
    [switch] $Bundle
)

$ErrorActionPreference = 'Stop'
$BuildDir = (Get-Item -LiteralPath $BuildDir).FullName
$ReleaseDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReleaseDir)
$plugin = Join-Path $BuildDir 'plugin\FMTextureOptimizer'
$converter = Join-Path $BuildDir 'converter'
$dll = Get-Item -LiteralPath (Join-Path $plugin 'FMTextureOptimizer.dll')
$exe = Get-Item -LiteralPath (Join-Path $converter 'FMTextureOptimizer.Converter.exe')
$version = $dll.VersionInfo.ProductVersion.Split('+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $exe.VersionInfo.ProductVersion.Split('+')[0] -ne $version) {
    throw 'The plugin and converter must have the same release version.'
}

$directory = Join-Path $ReleaseDir "v$version"
if ($Bundle) {
    $guide = Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\使用说明.txt')
    if (!$guide.Length -or $guide.PSIsContainer) { throw 'Invalid player guide.' }
    $directory = Join-Path $ReleaseDir "FMTextureOptimizer-$version-win-x64"
    if ((Test-Path -LiteralPath $directory) -or (Test-Path -LiteralPath "$directory.zip")) {
        throw "Bundle already exists: $directory"
    }
}
$zip = Join-Path $directory 'FMTextureOptimizer.Plugin.zip'
$app = Join-Path $directory $exe.Name
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $app)) {
    throw "Release already exists: $directory"
}

# ZIP 保留从游戏根目录起的完整路径，不包含游戏程序集和开发机配置。
$target = 'BepInEx/plugins/FMTextureOptimizer'
$files = [ordered]@{}
foreach ($name in 'FMTextureOptimizer.dll', 'native/libzstd.dll', 'native/LICENSE.zstd.txt',
         'native/fmtocrunch.dll', 'native/LICENSE.crunch.txt') {
    $files["$target/$name"] = Join-Path $plugin $name
}
foreach ($lib in 'BepInEx','Il2CppInterop','HarmonyX','Harmony') {
    $name = "LICENSE.$lib.txt"
    $files["$target/licenses/$name"] = Join-Path $PSScriptRoot "player-licenses/$name"
}
foreach ($notice in 'LICENSE.zstd', 'LICENSE.webp', 'PATENTS.webp', 'LICENSE.imazen',
         'LICENSE.BCnEncoder', 'LICENSE.CommunityToolkit',
         'LICENSE.dotnet', 'LICENSE.WindowsDesktop', 'THIRD-PARTY-NOTICES.dotnet',
         'THIRD-PARTY-NOTICES.CommunityToolkit', 'THIRD-PARTY-NOTICES.winforms', 'THIRD-PARTY-NOTICES.wpf') {
    $files["$target/licenses/converter/$notice.txt"] = Join-Path $converter "licenses/$notice.txt"
}
foreach ($file in $files.Values) {
    $source = Get-Item -LiteralPath $file
    if (!$source.Length -or $source.PSIsContainer) { throw "Invalid release file: $file" }
}

function New-ReleaseZip([string] $Path, [Collections.IDictionary] $Entries) {
    $archive = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $Entries.GetEnumerator()) {
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $entry.Value, $entry.Key, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }
}

$null = [IO.Directory]::CreateDirectory($directory)
New-ReleaseZip -Path $zip -Entries $files
[IO.File]::Copy($exe.FullName, $app, $false)
Write-Output "Plugin: $zip"
Write-Output "Converter: $app"
if ($Bundle) {
    $guidePath = Join-Path $directory $guide.Name
    [IO.File]::Copy($guide.FullName, $guidePath, $false)
    $items = [ordered]@{}
    foreach ($path in $zip, $app, $guidePath) {
        $items[[IO.Path]::GetFileName($path)] = $path
    }
    New-ReleaseZip -Path "$directory.zip" -Entries $items
    Write-Output "Bundle: $directory.zip"
}

#requires -Version 7.0
# 两个下载项独立发布，版本号均来自实际二进制文件。
param(
    [string] $BuildDir = (Join-Path $PSScriptRoot '..\.scratch\dist'),
    [string] $ReleaseDir = (Join-Path $PSScriptRoot '..\release')
)

$ErrorActionPreference = 'Stop'
$plugin = Join-Path $BuildDir 'plugin\FMTextureOptimizer'
$converter = Join-Path $BuildDir 'converter'
$dll = Get-Item -LiteralPath (Join-Path $plugin 'FMTextureOptimizer.dll')
$exe = Get-Item -LiteralPath (Join-Path $converter 'FMTextureOptimizer.Converter.exe')
$version = $dll.VersionInfo.ProductVersion.Split('+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $exe.VersionInfo.ProductVersion.Split('+')[0] -ne $version) {
    throw 'The plugin and converter must have the same release version.'
}

$directory = Join-Path $ReleaseDir "v$version"
$zip = Join-Path $directory 'FMTextureOptimizer.Plugin.zip'
$app = Join-Path $directory $exe.Name
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $app)) {
    throw "Release already exists: $directory"
}

# ZIP 保留从游戏根目录起的完整路径，不包含游戏程序集和开发机配置。
$target = 'BepInEx/plugins/FMTextureOptimizer'
$files = [ordered]@{}
foreach ($name in 'FMTextureOptimizer.dll', 'native/libzstd.dll', 'native/LICENSE.zstd.txt') {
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

$null = [IO.Directory]::CreateDirectory($directory)
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files.GetEnumerator()) {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive, $file.Value, $file.Key, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }
[IO.File]::Copy($exe.FullName, $app, $false)
Write-Output "Plugin: $zip"
Write-Output "Converter: $app"

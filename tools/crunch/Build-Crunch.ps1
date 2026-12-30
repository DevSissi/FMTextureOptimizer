#requires -Version 7.3
# 使用 Visual Studio 的 x64 C++ 工具和 Windows SDK。离线构建可用 -Archive 指定同一份 tar.gz。
param([string] $Proxy, [string] $Archive)

$ErrorActionPreference = 'Stop'
$revision = '8708900eca8ec609d279270e72936258f81ddfb7'
$digest = '93068C7A541532B5CE4568CCAC945E7CF43C2AC5A01D6A98B8C64AE53175CEBF'
$uri = "https://codeload.github.com/Unity-Technologies/crunch/tar.gz/$revision"
$root = (Get-Item -LiteralPath "$PSScriptRoot/../..").FullName
$dest = Join-Path $root 'plugin/native'
$work = Join-Path $root ".scratch/crunch-$([guid]::NewGuid().ToString('N'))"

$where = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (!(Test-Path -LiteralPath $where)) { throw 'Visual Studio Installer (vswhere) not found.' }
$vs = & $where -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Visual Studio C++ x64 tools not found.' }
& "$vs\Common7\Tools\Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation -NoLogo

if ($Archive) { $Archive = (Get-Item -LiteralPath $Archive).FullName }
$null = New-Item -ItemType Directory -Path $work
Push-Location -LiteralPath $work
try {
    if (!$Archive) {
        $download = @{ TimeoutSec = 90 }
        if ($Proxy) { $download.Proxy = $Proxy }
        $Archive = Join-Path $work 'crunch.tar.gz'
        Invoke-WebRequest -Uri $uri -OutFile $Archive @download
    }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $digest) {
        throw "Crunch source digest mismatch: $Archive"
    }
    tar.exe -xzf $Archive --strip-components 1 "crunch-$revision/crnlib" "crunch-$revision/inc" "crunch-$revision/license.txt"
    if ($LASTEXITCODE) { throw 'Could not extract Crunch sources.' }

    # 只取上游 Windows 工程中的编译单元，不依赖该工程使用的老工具集。
    $project = [xml](Get-Content -LiteralPath crnlib/crnlib.2010.vcxproj -Raw)
    $sources = $project.Project.ItemGroup.ClCompile.Include | Where-Object { $_ } | ForEach-Object { "crnlib\$_" }
    $flags = @('/nologo', '/std:c++17', '/MT', '/O2', '/Gy', '/Gw', '/utf-8', '/DNDEBUG', '/DWIN32', '/Iinc', '/Icrnlib')
    cl.exe @flags /EHsc /w /MP /c @sources
    if ($LASTEXITCODE) { throw 'Could not compile Crunch.' }
    # 封装层用 /EHa 将库的 Windows 结构化异常转换为失败返回值。
    cl.exe @flags /EHa /LD "$PSScriptRoot/Crunch.cpp" *.obj /link /OUT:fmtocrunch.dll /OPT:REF /OPT:ICF
    if ($LASTEXITCODE) { throw 'Could not build fmtocrunch.dll.' }

    $null = [IO.Directory]::CreateDirectory($dest)
    Copy-Item -LiteralPath license.txt -Destination "$dest/LICENSE.crunch.txt" -Force
    Copy-Item -LiteralPath fmtocrunch.dll -Destination $dest -Force
    Write-Output "Built $dest/fmtocrunch.dll"
} finally {
    Pop-Location
    Remove-Item -LiteralPath $work -Recurse -Force
}

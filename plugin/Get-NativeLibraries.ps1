param([string] $Proxy)

$ErrorActionPreference = 'Stop'
$download = @{ TimeoutSec = 60 }
if ($Proxy) { $download.Proxy = $Proxy }
$dest = Join-Path $PSScriptRoot 'native'
$null = New-Item -ItemType Directory -Path $dest -Force

function Get-VerifiedLibraryFiles([string] $Uri, [string] $Digest, [string[]] $Members) {
    $data = (Invoke-WebRequest -Uri $Uri @download).Content
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$data)) -ne $Digest) {
        throw "Archive digest mismatch: $Uri"
    }
    $stream = [IO.MemoryStream]::new([byte[]]$data)
    $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        foreach ($name in $Members) {
            $member = $zip.GetEntry($name)
            if (!$member) { throw "Missing file: $name" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($member, (Join-Path $dest $member.Name), $true)
        }
    } finally {
        $zip.Dispose()
        $stream.Dispose()
    }
}

# 固定官方发布包与已核对 NuGet 目录摘要的运行时包，仅提取运行所需的三份 x64 库。
Get-VerifiedLibraryFiles 'https://github.com/meta/zstd/releases/download/v1.6.0/zstd-v1.6.0-win64.zip' 'D1B4337932739F4DCA65C9E98517D1DC6724D6F378DFFF2EBB0EAD81B9E6D4F2' @('zstd-v1.6.0-win64/dll/libzstd.dll')
Get-VerifiedLibraryFiles 'https://api.nuget.org/v3-flatcontainer/imazen.webp.nativeruntime.win-x64/1.6.1/imazen.webp.nativeruntime.win-x64.1.6.1.nupkg' '32DF07F31F18B5F4E35409A73621D776D97761F4B601CBBBDC4EFBACB6AB62F6' @('runtimes/win-x64/native/libwebp.dll', 'runtimes/win-x64/native/libsharpyuv.dll')

$notices = @{
    'LICENSE.zstd.txt' = 'https://raw.githubusercontent.com/meta/zstd/v1.6.0/LICENSE'
    'LICENSE.webp.txt' = 'https://raw.githubusercontent.com/webmproject/libwebp/v1.6.0/COPYING'
    'PATENTS.webp.txt' = 'https://raw.githubusercontent.com/webmproject/libwebp/v1.6.0/PATENTS'
    'LICENSE.imazen.txt' = 'https://raw.githubusercontent.com/imazen/libwebp-net/main/LICENSE.txt'
}
foreach ($notice in $notices.GetEnumerator()) {
    Invoke-WebRequest -Uri $notice.Value @download -OutFile (Join-Path $dest $notice.Key)
}

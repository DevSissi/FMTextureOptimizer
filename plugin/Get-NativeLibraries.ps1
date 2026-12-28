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

# 固定 Zstd 官方发布包，校验归档后只提取 Windows x64 的运行库。
Get-VerifiedLibraryFiles 'https://github.com/meta/zstd/releases/download/v1.6.0/zstd-v1.6.0-win64.zip' 'D1B4337932739F4DCA65C9E98517D1DC6724D6F378DFFF2EBB0EAD81B9E6D4F2' @('zstd-v1.6.0-win64/dll/libzstd.dll')
Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/meta/zstd/v1.6.0/LICENSE' @download -OutFile (Join-Path $dest 'LICENSE.zstd.txt')

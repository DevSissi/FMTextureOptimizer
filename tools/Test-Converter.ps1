#requires -Version 7.3
# 在独立的临时图包里验证发布程序，尤其是重新选择范围和恢复时的文件边界。
param(
    [Parameter(Mandatory)][string] $Converter,
    [Parameter(Mandatory)][string] $SamplePng,
    [string] $SampleJpeg,
    [string] $SampleWebP
)
$ErrorActionPreference = 'Stop'
$app = (Get-Item -LiteralPath $Converter).FullName
$source = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $SamplePng).FullName)
$temp = [IO.Directory]::CreateTempSubdirectory('FMTextureOptimizer-')
$folder = Join-Path $temp.FullName '图包 27\graphics'
$legacy = [IO.Path]::GetFileName($app) -eq 'FacePackLab.Converter.exe'
$pack = Join-Path $folder $(if ($legacy) { 'FacePackLab.cache' } else { 'FMTextureOptimizer' })

function Invoke-ConverterTest([string[]] $Options, [int] $Expected = 0) {
    $info = [Diagnostics.ProcessStartInfo]::new($app)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($option in $Options) { $info.ArgumentList.Add($option) }
    $child = [Diagnostics.Process]::Start($info)
    try {
        $message = $child.StandardOutput.ReadToEndAsync()
        $failure = $child.StandardError.ReadToEndAsync()
        $child.WaitForExit()
        if ($child.ExitCode -ne $Expected) {
            throw "Unexpected exit $($child.ExitCode) for $Options. $($failure.Result) $($message.Result)"
        }
    } finally { $child.Dispose() }
}

function Assert-ConvertedSet([string[]] $Expected) {
    $rows = @(Import-Csv -LiteralPath "$pack\index.tsv" -Delimiter ([char]9))
    if (!$legacy) {
        $files = @(Get-ChildItem -LiteralPath $pack -Force | Select-Object -ExpandProperty Name)
        $required = 'index.tsv', 'textures.bin', 'mappings.tsv', 'manifest.json'
        if (Compare-Object $files $required -CaseSensitive) { throw "Unexpected texture pack files: $files" }
        $metadata = Get-Content -LiteralPath "$pack\manifest.json" -Raw | ConvertFrom-Json
        if ($metadata.format -cne 'FMTextureOptimizer' -or $metadata.imageCount -ne $Expected.Length) {
            throw 'Unexpected texture manifest.'
        }
    }
    if ($rows.Count -ne $Expected.Length -or
        (Compare-Object -ReferenceObject $Expected -DifferenceObject $rows.path -CaseSensitive)) {
        throw "Wrong paths in index: $($rows.path -join ', ')"
    }
    Invoke-ConverterTest @('--verify', $folder)
}

try {
    $names = @('根目录.PNG', 'faces/01GUNZO/101.png', 'faces/02need/102.png',
               'logos/101.png', '球衣 26-27/主场/103.png')
    foreach ($name in $names) {
        $path = Join-Path $folder $name
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllBytes($path, $source)
    }
    $xml = '<record><list id="maps"><record from="101" to="graphics/pictures/person/101/portrait"/></list></record>'
    $config = "$folder\faces\01GUNZO\config.xml"
    [IO.File]::WriteAllText($config, $xml)
    $logoConfig = "$folder\logos\config.xml"
    [IO.File]::WriteAllText($logoConfig, $xml.Replace('person/101/portrait', 'club/101/logo'))
    Invoke-ConverterTest @('--convert', $folder, '--only', 'faces', '--only', '球衣 26-27')
    Assert-ConvertedSet $names[1, 2, 4]
    Invoke-ConverterTest @('--convert', $folder, '--only', '.')
    Assert-ConvertedSet @($names[0])
    Invoke-ConverterTest @('--convert', $folder)
    Assert-ConvertedSet $names
    foreach ($name in $names) {
        if (![Linq.Enumerable]::SequenceEqual[byte]($source, [IO.File]::ReadAllBytes((Join-Path $folder $name)))) {
            throw "Converting must preserve originals: $name"
        }
    }
    if ([IO.File]::ReadAllText($config) -cne $xml) { throw 'Conversion changed a configuration.' }

    if (!$legacy -and (Get-Content -LiteralPath "$pack\manifest.json" -Raw | ConvertFrom-Json).version -eq 2) {
        # 两个文件的基本名相同，但其子目录和所属的 FM 资源都不同。
        function Assert-IndependentMappings {
            $ids = [Collections.Generic.List[string]]::new()
            $maps = @{}
            foreach ($line in [IO.File]::ReadLines("$pack\mappings.tsv")) {
                $parts = $line.Split([char]9)
                if ($parts[0] -eq 'image') { $ids.Add($parts[1]) }
                if ($parts[0] -eq 'map') { $maps[$parts[2]] = $ids[[int]$parts[1]] }
            }
            if ($maps['graphics/pictures/person/101/portrait'] -cne $names[1] -or
                $maps['graphics/pictures/club/101/logo'] -cne $names[3]) { throw 'Same-name mappings were lost.' }
        }
        Assert-IndependentMappings
        [IO.File]::Move($config, "$config.hold")
        Invoke-ConverterTest @('--restore', $folder) 1
        Invoke-ConverterTest @('--verify', $folder)
        foreach ($name in $names[1, 2]) { [IO.File]::Move("$folder\$name", "$folder\$name.hold") }
        Invoke-ConverterTest @('--convert', $folder)
        Assert-ConvertedSet $names
        Assert-IndependentMappings
        Invoke-ConverterTest @('--restore', $folder) 1
        foreach ($name in $names[1, 2]) { [IO.File]::Move("$folder\$name.hold", "$folder\$name") }
        [IO.File]::Move("$config.hold", $config)
    }

    # 原图缺失时移除纹理包会导致游戏再也找不到图片。
    $sample = Join-Path $folder $names[1]
    [IO.File]::Move($sample, "$sample.hold")
    Invoke-ConverterTest @('--restore', $folder) 1
    [IO.File]::Move("$sample.hold", $sample)
    Assert-ConvertedSet $names
    $unknown = Join-Path $pack 'approved.tsv'
    [IO.File]::WriteAllText($unknown, 'Preserve this file')
    Invoke-ConverterTest @('--restore', $folder) 1
    Invoke-ConverterTest @('--convert', $folder) 1
    if ([IO.File]::ReadAllText($unknown) -cne 'Preserve this file') { throw 'Foreign file changed.' }
    Remove-Item -LiteralPath $unknown
    Assert-ConvertedSet $names

    Invoke-ConverterTest @('--restore', $folder)
    if (Test-Path -LiteralPath $pack) { throw 'Texture pack was not removed.' }
    if ([IO.File]::ReadAllText($config) -cne $xml) { throw 'Original XML changed.' }
    foreach ($name in $names) {
        $current = [IO.File]::ReadAllBytes((Join-Path $folder $name))
        if (![Linq.Enumerable]::SequenceEqual[byte]($source, $current)) { throw "Original changed: $name" }
    }
    if ($SampleJpeg -and $SampleWebP) {
        $mixed = Join-Path $folder 'pictures'
        $null = [IO.Directory]::CreateDirectory($mixed)
        $originals = @{'1.jpg'=$SampleJpeg; '2.JPEG'=$SampleJpeg; '3.jfif'=$SampleJpeg;
            '4.webp'=$SampleWebP; '5.png'=$SampleWebP; '6.png'=$SamplePng}
        $content = '<record><list id="maps">'
        foreach ($name in $originals.Keys) {
            $id = [IO.Path]::GetFileNameWithoutExtension($name)
            [IO.File]::Copy((Get-Item -LiteralPath $originals[$name]).FullName, "$mixed\$name")
            $content += ('<record from="{0}" to="graphics/pictures/club/{0}/logo"/>' -f $id)
        }
        $content += '</list></record>'
        [IO.File]::WriteAllText("$mixed\config.xml", $content)
        Invoke-ConverterTest @('--convert', $folder, '--only', 'pictures')
        Assert-ConvertedSet @($originals.Keys | ForEach-Object { "pictures/$_" })
        if ((Select-String -LiteralPath "$pack\mappings.tsv" -Pattern '^map\s').Count -ne $originals.Count) {
            throw 'Missing image mappings for mixed input.'
        }
        Invoke-ConverterTest @('--restore', $folder)
        foreach ($name in $originals.Keys) {
            $before = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $originals[$name]).FullName)
            $after = [IO.File]::ReadAllBytes("$mixed\$name")
            if (![Linq.Enumerable]::SequenceEqual[byte]($before, $after)) { throw "Original changed: $name" }
        }
        if ([IO.File]::ReadAllText("$mixed\config.xml") -cne $content) { throw 'Mixed XML changed.' }
    }
    if (!$legacy) {
        # 实际球衣包中有扩展名前带空格的文件，XML 的 from 也保留这个空格。
        $kits = Join-Path $folder 'kits'
        $null = [IO.Directory]::CreateDirectory($kits)
        [IO.File]::WriteAllBytes("$kits\team away .png", $source)
        [IO.File]::WriteAllText("$kits\config.xml",
            '<record><list id="maps"><record from="team away " to="graphics/pictures/team/1/kits/away"/></list></record>')
        $invalid = Join-Path $folder 'broken'
        $null = [IO.Directory]::CreateDirectory($invalid)
        [IO.File]::WriteAllBytes("$invalid\bad.webp", [byte[]](1, 2, 3))
        Invoke-ConverterTest @('--convert', $folder, '--only', 'kits', '--only', 'broken') 2
        Assert-ConvertedSet @('kits/team away .png')
        if ('broken' -in (Get-Content -LiteralPath "$pack\manifest.json" -Raw | ConvertFrom-Json).selection) {
            throw 'An empty source group was included in the manifest.'
        }
        if (!(Select-String -LiteralPath "$pack\mappings.tsv" -Pattern 'graphics/pictures/team/1/kits/away' -Quiet)) {
            throw 'A space before the file extension was lost.'
        }
        Invoke-ConverterTest @('--restore', $folder)
    }
    'PASS: selection, rebuild, texture pack verification, restore and preservation of originals.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp.FullName).ProviderPath
    if ($resolved -ne $temp.FullName -or $temp.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        !$temp.Name.StartsWith('FMTextureOptimizer-') -or ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected temporary directory: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

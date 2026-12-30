#requires -Version 7.3
# 使用发布程序和隔离的原件副本，覆盖图包选择、永久合并和恢复的文件边界。
param(
    [Parameter(Mandatory)][string] $Converter,
    [Parameter(Mandatory)][string] $SamplePng,
    [string] $SampleJpeg,
    [string] $SampleWebP,
    [string] $LegacyConverter,
    [string] $V2Converter
)
$ErrorActionPreference = 'Stop'
$app = (Get-Item -LiteralPath $Converter).FullName
$source = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $SamplePng).FullName)
$temp = [IO.Directory]::CreateTempSubdirectory('FMTextureOptimizer-')
$folder = Join-Path $temp.FullName '图包 27\graphics'
$pack = Join-Path $folder 'FMTextureOptimizer'
$exports = Join-Path $temp.FullName '导出 27'

function Invoke-ConverterTest([string[]] $Options, [int] $Expected = 0, [string] $Executable = $app) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($option in $Options) { $info.ArgumentList.Add($option) }
    $child = [Diagnostics.Process]::Start($info)
    try {
        $message = $child.StandardOutput.ReadToEndAsync()
        $failure = $child.StandardError.ReadToEndAsync()
        $child.WaitForExit()
        if ($child.ExitCode -ne $Expected) {
            throw "Unexpected exit $($child.ExitCode) for $Options. $($failure.Result) $($message.Result)"
        }
        if ($Expected -ne 1 -and $message.Result) { $message.Result | ConvertFrom-Json }
    } finally { $child.Dispose() }
}

function Write-Sample([string] $Path, [byte[]] $Bytes) {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllBytes($Path, $Bytes)
}

function Assert-Unchanged([string] $Path, [byte[]] $Bytes) {
    if (![Linq.Enumerable]::SequenceEqual[byte]($Bytes, [IO.File]::ReadAllBytes($Path))) {
        throw "Unexpected file change: $Path"
    }
}

function Assert-Pack([string] $Path, [string[]] $Images, [hashtable] $Mappings = @{}) {
    $index = Invoke-ConverterTest @('--inspect', $Path, '--list')
    if ($index.Count -ne $Images.Length -or (Compare-Object $Images $index.Images.Path -CaseSensitive)) {
        throw "Wrong image paths in $Path : $($index.Images.Path -join ', ')"
    }
    if ($index.Mappings -ne $Mappings.Count -or
        ($Mappings.Count -gt 0 -and (Compare-Object @($Mappings.Keys) $index.Resources.Target -CaseSensitive))) {
        throw "Wrong resource targets in $Path : $($index.Resources.Target -join ', ')"
    }
    foreach ($map in $index.Resources) {
        if ($index.Images[$map.Image].Path -cne $Mappings[$map.Target]) {
            throw "Wrong mapping in $Path for $($map.Target)"
        }
    }
    return $index
}

function Assert-Frame([byte[]] $Before, $Old, [byte[]] $After, $New) {
    $left = [ArraySegment[byte]]::new($Before, $Old.Offset, $Old.Length)
    $right = [ArraySegment[byte]]::new($After, $New.Offset, $New.Length)
    if (![Linq.Enumerable]::SequenceEqual[byte]($left, $right)) {
        throw "Compressed frame changed: $($Old.Path)"
    }
}

function Assert-CodecPack([string] $Path, [hashtable] $Expected) {
    $index = Assert-Pack $Path @($Expected.Keys)
    $bytes = [IO.File]::ReadAllBytes($Path)
    foreach ($image in $index.Images) {
        $original = $Expected[$image.Path]
        if ($image.Codec -cne $original.Codec -or $image.Width -ne 92 -or $image.Height -ne 76 -or $image.MipCount -ne 7) {
            throw "Unexpected codec or mip layout in $Path for $($image.Path): $($image.Codec)"
        }
        Assert-Frame $original.Bytes $original.Image $bytes $image
    }
    $null = Invoke-ConverterTest @('--verify', $Path)
}

try {
    # 让会被覆盖的队徽独占一帧，使只删除映射但仍保留旧纹理的回归可观测。
    $bitmap = [Drawing.Bitmap]::new(92, 76)
    $memory = [IO.MemoryStream]::new()
    try {
        for ($x = 0; $x -lt $bitmap.Width; $x++) {
            for ($y = 0; $y -lt $bitmap.Height; $y++) {
                $bitmap.SetPixel($x, $y, [Drawing.Color]::FromArgb(255, ($x * 11) % 256, ($y * 29) % 256, ($x * $y) % 256))
            }
        }
        $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
        $oldLogo = $memory.ToArray()
        # 同尺寸的 PNG 仅改最后一个像素，检查是否扫描了整张图的透明度。
        $bitmap.SetPixel(91, 75, [Drawing.Color]::FromArgb(128, $bitmap.GetPixel(91, 75)))
        $memory.SetLength(0)
        $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
        $alphaLogo = $memory.ToArray()
    } finally { $memory.Dispose(); $bitmap.Dispose() }

    $club = 'graphics/pictures/club/676/logo'
    $maps = @{
        'graphics/pictures/person/676/portrait'       = 'faces/图包/676.png'
        'graphics/pictures/person/r-676/portrait'     = 'faces/神童/r-676.png'
        $club                                        = 'pictures/Logos/676.png'
        'graphics/pictures/comp/676/logo'             = 'pictures/赛事/676.png'
        'graphics/pictures/comp/676/trophy'           = 'pictures/奖杯/676.png'
        'graphics/pictures/team/676/kits/home'        = 'pictures/2d/home.png'
        'graphics/pictures/team/676/kits/away'        = 'pictures/2d/away .png'
        'graphics/pictures/team/676/kits/third'       = 'pictures/2d/third.png'
        'graphics/pictures/team/676/kits/gk_home'     = 'pictures/2d/gk.png'
        'graphics/pictures/team/676/kit_textures/gk_home' = 'pictures/3d/gk.png'
    }
    $images = @($maps.Values) + 'pictures/备用图.png'
    $originals = @{ '根目录.PNG' = $source }
    foreach ($name in $images) { $originals[$name] = $source }
    $originals[$maps[$club]] = $oldLogo
    foreach ($group in ($maps.GetEnumerator() | Group-Object { [IO.Path]::GetDirectoryName($_.Value) })) {
        $xml = '<record><list id="maps">'
        foreach ($row in $group.Group) {
            $xml += '<record from="{0}" to="{1}"/>' -f [IO.Path]::GetFileNameWithoutExtension($row.Value), $row.Key
        }
        $originals["$($group.Name)\config.xml"] = [Text.Encoding]::UTF8.GetBytes($xml + '</list></record>')
    }
    foreach ($name in $originals.Keys) { Write-Sample "$folder\$name" $originals[$name] }
    $null = [IO.Directory]::CreateDirectory($exports)

    $codecRoot = Join-Path $temp.FullName '编码对照'
    $codecs = [ordered]@{ performance = 'Zstd'; space = 'Crunch' }
    $inputs = @()
    $frames = @{}
    foreach ($mode in $codecs.Keys) {
        $opaque = "$mode/opaque.png"
        $alpha = "$mode/alpha.png"
        Write-Sample "$codecRoot\$opaque" $oldLogo
        Write-Sample "$codecRoot\$alpha" $alphaLogo
        $file = "$exports\$mode.bin"
        $inputs += $file
        $null = Invoke-ConverterTest @('--convert', $codecRoot, '--only', $mode, '--compression', $mode, '--output', $file)
        $entries = Assert-Pack $file @($opaque, $alpha)
        $bytes = [IO.File]::ReadAllBytes($file)
        foreach ($image in $entries.Images) {
            $prefix = if ($image.Path -ceq $opaque) { 'Bc1' } else { 'Bc3' }
            $frames[$image.Path] = @{ Codec = $prefix + $codecs[$mode]; Image = $image; Bytes = $bytes }
        }
    }
    $null = Invoke-ConverterTest @('--convert', $codecRoot, '--compression', 'unknown', '--preview') 1
    if ($V2Converter) {
        # 2.0 的不透明图片仍是 BC3，与新编码的同内容 BC1 一并保留。
        $v2File = "$exports\v2.bin"
        $v2Image = 'v2/opaque.png'
        Write-Sample "$codecRoot\$v2Image" $oldLogo
        $v2App = (Get-Item -LiteralPath $V2Converter).FullName
        $null = Invoke-ConverterTest @('--convert', $codecRoot, '--only', 'v2', '--output', $v2File) 0 $v2App
        $oldIndex = Assert-Pack $v2File @($v2Image)
        $v2Bytes = [IO.File]::ReadAllBytes($v2File)
        if ([BitConverter]::ToInt32($v2Bytes, 8) -ne 2) { throw 'Expected a v2 converter.' }
        $frames[$v2Image] = @{ Codec = 'Bc3Zstd'; Image = $oldIndex.Images[0]; Bytes = $v2Bytes }
        $inputs += $v2File
    }
    $codecPack = "$exports\混合编码.bin"
    $null = Invoke-ConverterTest (@('--merge') + $inputs + @('--output', $codecPack))
    Assert-CodecPack $codecPack $frames
    $splitPack = "$exports\拆分编码.bin"
    $null = Invoke-ConverterTest @('--split', $codecPack, '--only', 'space', '--output', $splitPack)
    $spaceFrames = @{}
    foreach ($key in ($frames.Keys -like 'space/*')) { $spaceFrames[$key] = $frames[$key] }
    Assert-CodecPack $splitPack $spaceFrames
    'PASS: opaque and transparent textures, mixed codecs and compressed frame preservation.'

    $selection = @('--convert', $folder, '--only', 'faces', '--only', 'faces/图包', '--only', 'pictures')
    $null = Invoke-ConverterTest ($selection + '--separate')
    if (Compare-Object @('faces.bin', 'pictures.bin') (Get-ChildItem -LiteralPath $pack -Force).Name) {
        throw 'Expected exactly two independent BIN files.'
    }
    foreach ($group in 'faces', 'pictures') {
        $subset = @{}
        foreach ($key in $maps.Keys) {
            if ($maps[$key].StartsWith("$group/")) { $subset[$key] = $maps[$key] }
        }
        $null = Assert-Pack "$pack\$group.bin" ($images -like "$group/*") $subset
    }
    $null = Invoke-ConverterTest @('--verify', $folder)
    $null = Invoke-ConverterTest @('--convert', $folder, '--only', 'pictures/3d', '--separate',
        '--out-dir', $exports, '--name', '3D 球衣.bin')
    $null = Assert-Pack "$exports\3D 球衣.bin" @('pictures/3d/gk.png') @{
        'graphics/pictures/team/676/kit_textures/gk_home' = 'pictures/3d/gk.png'
    }
    $null = Invoke-ConverterTest @('--convert', $folder, '--only', '.', '--output', "$exports\散图.bin")
    $null = Assert-Pack "$exports\散图.bin" @('根目录.PNG')
    $main = "$exports\00-主包.bin"
    $null = Invoke-ConverterTest ($selection + @('--output', $main))
    $base = Assert-Pack $main $images $maps
    if ($base.Frames -ne 2) { throw 'Copies of identical content must share one frame.' }
    $defaultLogo = $base.Images | Where-Object Path -CEQ $maps[$club]
    if ($defaultLogo.Codec -cne 'Bc1Zstd') { throw 'Expected performance mode by default.' }
    $before = [IO.File]::ReadAllBytes($main)
    $null = Invoke-ConverterTest ($selection + @('--output', $main)) 1
    Assert-Unchanged $main $before
    $null = Invoke-ConverterTest @('--delete-originals', $folder) 1

    # 按顺序核对重复行和同图多用途。破损配置中已读到的记录也不能进入成品。
    $orderedRoot = Join-Path $temp.FullName '映射顺序'
    $orderedPack = "$exports\映射顺序.bin"
    foreach ($path in 'A/a.png', 'A/z.png', 'A/Bad/z.png', 'B/a.png') {
        Write-Sample "$orderedRoot\$path" $source
    }
    Write-Sample "$orderedRoot\A\a.jpg" $oldLogo
    $prefix = '<record><list id="maps">'
    $suffix = '</list></record>'
    [IO.File]::WriteAllText("$orderedRoot\A\Bad\config.xml", $prefix + '<record from="z" to="broken"/>')
    [IO.File]::WriteAllText("$orderedRoot\A\config.xml", $prefix +
        '<record from="z" to="graphics/pictures/club/7/logo"/>' +
        '<record from="a" to="graphics/pictures/person/r-7/portrait"/>' +
        '<record from="a.jpg" to="graphics/pictures/person/7/icon"/>' +
        '<record from="missing" to="absent"/>' +
        '<record from="z" to="graphics/pictures/club/7/logo"/>' +
        '<record from="a" to="graphics/pictures/person/r-7/icon"/>' + $suffix)
    [IO.File]::WriteAllText("$orderedRoot\B\config.xml", $prefix +
        '<record from="a" to="graphics/pictures/comp/7/logo"/>' + $suffix)
    [IO.File]::WriteAllText("$orderedRoot\config.xml", $prefix +
        '<record from="B/a" to="自定义&amp;目标"/>' + $suffix)
    $null = Invoke-ConverterTest @('--convert', $orderedRoot, '--low-memory', '--output', $orderedPack)
    $ordered = Invoke-ConverterTest @('--inspect', $orderedPack, '--list')
    $configs = foreach ($config in $ordered.Configurations) { "$($config.Path)=$($config.Complete)" }
    if (($configs -join ',') -cne 'A/Bad/config.xml=False,A/config.xml=True,B/config.xml=True,config.xml=False') {
        throw "Wrong configuration order or completeness: $configs"
    }
    $references = foreach ($map in $ordered.Resources) {
        "$($map.Config):$($ordered.Images[$map.Image].Path)=$($map.Target)"
    }
    $expected = @(
        '1:A/a.jpg=graphics/pictures/person/7/icon'
        '1:A/a.png=graphics/pictures/person/r-7/portrait'
        '1:A/a.png=graphics/pictures/person/r-7/icon'
        '1:A/z.png=graphics/pictures/club/7/logo'
        '1:A/z.png=graphics/pictures/club/7/logo'
        '2:B/a.png=graphics/pictures/comp/7/logo'
        '3:B/a.png=自定义&目标'
    )
    if (($references -join ',') -cne ($expected -join ',') -or
        $ordered.Resources[1].Resource.GameKey -cne 'newgen_7') {
        throw "Wrong ordered mappings: $references"
    }

    # 恢复需要每份启用包的原件。任意一份缺失都不能先移除其他包。
    $disabled = "$pack\备份.bin.disabled"
    [IO.File]::Copy($main, $disabled)
    $foreign = "$pack\approved.tsv"
    [IO.File]::WriteAllText($foreign, 'unrelated')
    foreach ($required in 'pictures\3d\config.xml', 'faces\图包\676.png') {
        [IO.File]::Move("$folder\$required", "$folder\$required.hold")
        $null = Invoke-ConverterTest @('--restore', $folder) 1
        foreach ($item in 'faces', 'pictures') {
            if (![IO.File]::Exists("$pack\$item.bin")) { throw "Partial restore after missing $required" }
        }
        [IO.File]::Move("$folder\$required.hold", "$folder\$required")
    }
    $null = Invoke-ConverterTest @('--restore', $folder)
    if (Get-ChildItem -LiteralPath $pack -Filter '*.bin') { throw 'Active BIN files were not removed.' }
    Assert-Unchanged $disabled $before
    if ([IO.File]::ReadAllText($foreign) -cne 'unrelated') { throw 'Foreign file changed.' }

    $patchRoot = Join-Path $temp.FullName '新图'
    $update = "$exports\01-更新.bin"
    $newPath = '更新/676.png'
    Write-Sample "$patchRoot\$newPath" $source
    $patchXml = '<record><list id="maps"><record from="676" to="' + $club + '"/></list></record>'
    [IO.File]::WriteAllText("$patchRoot\更新\config.xml", $patchXml)
    $null = Invoke-ConverterTest @('--convert', $patchRoot, '--output', $update)
    $patch = Assert-Pack $update @($newPath) @{ $club = $newPath }
    $patchBytes = [IO.File]::ReadAllBytes($update)
    $updatedMaps = $maps.Clone()
    $updatedMaps[$club] = $newPath
    $updatedImages = @($images -cne $maps[$club]) + $newPath
    $combined = "$exports\永久合并.bin"
    $merge = @('--merge', $main, $update, '--output', $combined)
    $preview = Invoke-ConverterTest ($merge + '--preview')
    $stats = $preview.Results[0].Stats
    if ([IO.File]::Exists($combined) -or $stats.Replaced -ne 1 -or $stats.Retained -lt 1 -or
        $stats.SavedBytes -le 0) { throw 'Incorrect merge preview.' }
    $null = Invoke-ConverterTest $merge
    $result = Assert-Pack $combined $updatedImages $updatedMaps
    $mergedBytes = [IO.File]::ReadAllBytes($combined)
    if ($result.Frames -ne 1 -or $mergedBytes.Length -ge $before.Length -or
        $stats.EstimatedBytes -ne $mergedBytes.Length) { throw 'Superseded texture bytes were not reclaimed.' }
    Assert-Frame $patchBytes $patch.Images[0] $mergedBytes $result.Images[0]
    $reverse = "$exports\相反顺序.bin"
    $null = Invoke-ConverterTest @('--merge', $update, $main, '--output', $reverse)
    $null = Assert-Pack $reverse $images $maps
    Assert-Unchanged $main $before
    Assert-Unchanged $update $patchBytes

    # 两份图包可以用同一相对路径指向不同球队。路径相同仍要根据映射序号取回各自的帧。
    $other = 'graphics/pictures/club/677/logo'
    $aliasRoot = Join-Path $temp.FullName '同路径'
    $alias = "$exports\同路径.bin"
    Write-Sample "$aliasRoot\$($maps[$club])" $source
    [IO.File]::WriteAllText("$aliasRoot\pictures\Logos\config.xml", $patchXml.Replace($club, $other))
    $null = Invoke-ConverterTest @('--convert', $aliasRoot, '--append', $main, '--output', $alias)
    $aliases = $maps.Clone()
    $aliases[$other] = $maps[$club]
    $both = Assert-Pack $alias ($images + $maps[$club]) $aliases
    $bothBytes = [IO.File]::ReadAllBytes($alias)
    $old = $both.Resources | Where-Object Target -CEQ $club
    $new = $both.Resources | Where-Object Target -CEQ $other
    Assert-Frame $before $defaultLogo $bothBytes $both.Images[$old.Image]
    Assert-Frame $patchBytes $patch.Images[0] $bothBytes $both.Images[$new.Image]

    $target = "$exports\追加.bin"
    [IO.File]::Copy($main, $target)
    $append = @('--convert', $patchRoot, '--append', $target)
    $null = Invoke-ConverterTest $append 1
    Assert-Unchanged $target $before
    $lock = [IO.File]::Open($target, 'Open', 'Read', 'Read')
    try { $null = Invoke-ConverterTest ($append + '--replace') 1 } finally { $lock.Dispose() }
    Assert-Unchanged $target $before
    $null = Invoke-ConverterTest ($append + '--replace')
    $appended = Assert-Pack $target $updatedImages $updatedMaps
    $null = Invoke-ConverterTest ($append + '--replace')
    $repeated = Assert-Pack $target $updatedImages $updatedMaps
    if ($repeated.Frames -ne 1 -or $repeated.Configs -ne $appended.Configs) {
        throw 'Appending identical images introduced duplicate frames or configurations.'
    }

    # 损坏输入无法通过校验或覆盖现有包。移到没有任何 XML、原图的目录仍可独立校验好包。
    $standalone = Join-Path $temp.FullName '独立\FMTextureOptimizer'
    $bad = "$standalone\坏包.bin"
    $corrupt = $patchBytes.Clone()
    $corrupt[$patch.Images[0].Offset] = $corrupt[$patch.Images[0].Offset] -bxor 1
    Write-Sample $bad $corrupt
    $renamed = "$standalone\已改名.bin"
    [IO.File]::Copy($combined, $renamed)
    $null = Invoke-ConverterTest @('--verify', $bad) 1
    $null = Invoke-ConverterTest @('--merge', $renamed, $bad, '--output', $renamed, '--replace') 1
    Assert-Unchanged $renamed $mergedBytes
    $null = Invoke-ConverterTest @('--verify', $renamed)
    [IO.File]::Move($bad, "$bad.disabled")
    $null = Invoke-ConverterTest @('--restore', (Split-Path $standalone)) 1
    Assert-Unchanged $renamed $mergedBytes

    Write-Sample "$patchRoot\坏图\bad.webp" ([byte[]](1, 2, 3))
    $partial = "$exports\部分成功.bin"
    $convert = @('--convert', $patchRoot, '--output', $partial)
    $report = Invoke-ConverterTest $convert 2
    if ($report.Skipped.Count -ne 1) { throw 'Missing skipped image details.' }
    $null = Assert-Pack $partial @($newPath) @{ $club = $newPath }
    $partialBefore = [IO.File]::ReadAllBytes($partial)
    Write-Sample "$patchRoot\更新\extra.png" $source
    $null = Invoke-ConverterTest ($convert + '--replace') 3
    Assert-Unchanged $partial $partialBefore
    $null = Invoke-ConverterTest ($convert + @('--replace', '--accept-partial')) 2
    $null = Assert-Pack $partial @($newPath, '更新/extra.png') @{ $club = $newPath }
    $accepted = [IO.File]::ReadAllBytes($partial)
    $null = Invoke-ConverterTest @('--convert', $patchRoot, '--only', '坏图', '--output', $partial, '--replace', '--accept-partial') 3
    Assert-Unchanged $partial $accepted
    Assert-Unchanged "$patchRoot\坏图\bad.webp" ([byte[]](1, 2, 3))
    Assert-Unchanged "$patchRoot\$newPath" $source
    if ([IO.File]::ReadAllText("$patchRoot\更新\config.xml") -cne $patchXml) { throw 'Update XML changed.' }

    if ($LegacyConverter) {
        $oldApp = (Get-Item -LiteralPath $LegacyConverter).FullName
        $oldRoot = Join-Path $temp.FullName '旧版\graphics'
        foreach ($name in $originals.Keys) { Write-Sample "$oldRoot\$name" $originals[$name] }
        $null = Invoke-ConverterTest @('--convert', $oldRoot) 0 $oldApp
        $oldPack = "$oldRoot\FMTextureOptimizer"
        if (![IO.Directory]::Exists($oldPack)) { $oldPack = "$oldRoot\FacePackLab.cache" }
        $legacyFiles = @{}
        foreach ($file in (Get-ChildItem -LiteralPath $oldPack -File)) {
            $legacyFiles[$file.Name] = [IO.File]::ReadAllBytes($file.FullName)
        }
        $data = if ($legacyFiles.ContainsKey('textures.bin')) { 'textures.bin' } else { 'data.bin' }
        $rows = @(Import-Csv -LiteralPath "$oldPack\index.tsv" -Delimiter ([char]9))
        # 1.3 的映射已自包含，迁移时故意不提供旧目录中的 XML 或图片。
        $portable = $legacyFiles.ContainsKey('manifest.json') -and
            (Get-Content -LiteralPath "$oldPack\manifest.json" -Raw | ConvertFrom-Json).version -eq 2
        if ($portable) {
            [IO.Directory]::Move("$oldRoot\faces", "$oldRoot\faces.hold")
            [IO.Directory]::Move("$oldRoot\pictures", "$oldRoot\pictures.hold")
            [IO.File]::Move("$oldRoot\根目录.PNG", "$oldRoot\根目录.PNG.hold")
        }
        $null = Invoke-ConverterTest @('--verify', $oldRoot)
        $migrated = "$exports\旧包升级.bin"
        $null = Invoke-ConverterTest @('--migrate', $oldPack, '--output', $migrated)
        $index = Assert-Pack $migrated $rows.path $maps
        $newData = [IO.File]::ReadAllBytes($migrated)
        foreach ($row in $rows) {
            $image = $index.Images | Where-Object Path -CEQ $row.path
            Assert-Frame $legacyFiles[$data] $row $newData $image
        }
        $subset = "$exports\仅头像.bin"
        $null = Invoke-ConverterTest @('--migrate', $oldPack, '--only', 'faces', '--exclude', 'faces/神童',
            '--compact', '--output', $subset)
        $null = Assert-Pack $subset @('faces/图包/676.png') @{
            'graphics/pictures/person/676/portrait' = 'faces/图包/676.png'
        }
        foreach ($name in $legacyFiles.Keys) { Assert-Unchanged "$oldPack\$name" $legacyFiles[$name] }
        "PASS: migrated $($rows.Count) original compressed frames from $oldApp."
    }

    if ($SampleJpeg -and $SampleWebP) {
        $mixed = @{ '1.jpg' = $SampleJpeg; '2.JPEG' = $SampleJpeg; '3.jfif' = $SampleJpeg;
            '4.webp' = $SampleWebP; '5.png' = $SampleWebP; '6.png' = $SamplePng }
        $mixedMaps = @{}
        $xml = '<record><list id="maps">'
        foreach ($name in $mixed.Keys) {
            $id = [IO.Path]::GetFileNameWithoutExtension($name)
            $key = "graphics/pictures/club/$id/logo"
            $mixedMaps[$key] = "混合/$name"
            $originals["混合/$name"] = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $mixed[$name]).FullName)
            Write-Sample "$folder\混合\$name" $originals["混合/$name"]
            $xml += '<record from="{0}" to="{1}"/>' -f $id, $key
        }
        $originals['混合/config.xml'] = [Text.Encoding]::UTF8.GetBytes($xml + '</list></record>')
        Write-Sample "$folder\混合\config.xml" $originals['混合/config.xml']
        $null = Invoke-ConverterTest @('--convert', $folder, '--only', '混合')
        $null = Assert-Pack "$pack\Main.bin" @($mixedMaps.Values) $mixedMaps
        $null = Invoke-ConverterTest @('--restore', $folder)
    }
    foreach ($name in $originals.Keys) { Assert-Unchanged "$folder\$name" $originals[$name] }
    if (Get-ChildItem -LiteralPath $exports -Force | Where-Object Extension -NE '.bin') {
        throw 'Unexpected sidecar or temporary files in the output directory.'
    }
    "PASS: merged $($before.Length + $patchBytes.Length) bytes into $($mergedBytes.Length) bytes, saved $($stats.SavedBytes) frame bytes."
    'PASS: independent BINs, selection, semantic merge, frame reuse, failure handling, verification and restore.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp.FullName).ProviderPath
    if ($resolved -ne $temp.FullName -or $temp.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        !$temp.Name.StartsWith('FMTextureOptimizer-') -or ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected temporary directory: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

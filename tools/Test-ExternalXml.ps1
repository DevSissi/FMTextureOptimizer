#requires -Version 7.3
# 用实际转换器生成一次图包，同一插件索引反复扫描。全程不启动 FM 或创建 Unity 对象。
param(
    [Parameter(Mandatory)][string] $Converter,
    [Parameter(Mandatory)][string] $Plugin
)
$ErrorActionPreference = 'Stop'
$app = (Get-Item -LiteralPath $Converter).FullName
$assembly = [Reflection.Assembly]::LoadFrom((Get-Item -LiteralPath $Plugin).FullName)
$type = $assembly.GetType('FMTextureOptimizer.TextureCatalog', $true)
$query = $assembly.GetType('FMTextureOptimizer.TextureQuery', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$open = $type.GetMethod('Open', [Reflection.BindingFlags]'NonPublic,Static')
$skip = $type.GetMethod('CanSkipConfig', $flags)
$refresh = $type.GetMethod('RefreshMappings', $flags)
$get = $type.GetMethod('TryGet', $flags)
$resolve = $type.GetMethod('TryResolve', $flags)
$frame = $assembly.GetType('FMTextureOptimizer.TextureInfo').GetProperty('FrameIndex', $flags)

$scratch = [IO.Path]::GetFullPath("$PSScriptRoot/../.scratch")
$temp = Join-Path $scratch ('external-xml-' + [guid]::NewGuid().ToString('N'))
$root = "$temp/graphics"
$xml = "$root/faces/config.xml"
$portrait = 'graphics/pictures/person/r-10001/portrait'
$added = 'graphics/pictures/person/r-10002/portrait'
$shared = 'graphics/pictures/person/r-10003/portrait'
$newgen = $query::Newgen(10001)
$newUid = $query::Newgen(10002)
$both = $query::Newgen(10003)

function New-Config([Collections.IDictionary] $Rows) {
    $records = foreach ($target in $Rows.Keys) {
        '<record from="{0}" to="{1}"/>' -f $Rows[$target], $target
    }
    '<record><list id="maps">' + ($records -join '') + '</list></record>'
}

function Invoke-Scan([Func[string,bool]] $Include = { $true }) {
    $script:skipped = $skip.Invoke($catalog, @([IO.FileInfo]::new($xml)))
    # 省略依赖游戏原生规则表的补充解析，标准资源键仍走插件实际登记流程。
    $null = $refresh.Invoke($catalog, @($Include, $null))
}

function Set-Config([string] $Text) {
    [IO.File]::WriteAllText($xml, $Text)
    # 刻意错开时间，确保同长度改写也不依赖实际运行速度。
    $script:stamp = $stamp.AddMinutes(1)
    [IO.File]::SetLastWriteTimeUtc($xml, $stamp)
    Invoke-Scan
}

function Assert-Mapping($Lookup, [string] $Path, [string] $Target) {
    $method = if ($Lookup -is [string]) { $resolve } else { $get }
    $values = @($Lookup, $null)
    $found = $method.Invoke($catalog, $values)
    if ($found -ne [bool]$Path) { throw "Unexpected hit=$found for '$Target' (expected '$Path')." }
    if (!$found) { return }
    $hit = $values[1]
    $expected = @($query::ByPath($Path), $null)
    if ($hit.RelativePath -cne $Path -or $hit.Target -cne $Target -or
        !$get.Invoke($catalog, $expected) -or $hit.BinPath -cne $expected[1].BinPath -or
        $frame.GetValue($hit) -ne $frame.GetValue($expected[1])) {
        throw "Expected '$Path' -> '$Target', got '$($hit.RelativePath)' -> '$($hit.Target)' in '$($hit.BinPath)'."
    }
}

$catalog = $null
try {
    $null = [IO.Directory]::CreateDirectory("$root/faces")
    $null = [IO.Directory]::CreateDirectory("$root/base")
    $bitmap = [Drawing.Bitmap]::new(32, 32)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $canvas.Clear([Drawing.Color]::Red)
        $bitmap.Save("$root/faces/a.png", [Drawing.Imaging.ImageFormat]::Png)
        $canvas.Clear([Drawing.Color]::Blue)
        $bitmap.Save("$root/faces/b.png", [Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Save("$root/base/c.png", [Drawing.Imaging.ImageFormat]::Png)
    } finally { $canvas.Dispose(); $bitmap.Dispose() }
    $initial = New-Config ([ordered]@{ $portrait = 'a'; $shared = 'a' })
    [IO.File]::WriteAllText($xml, $initial)
    [IO.File]::WriteAllText("$root/base/config.xml", (New-Config @{ $shared = 'c' }))
    $stamp = [IO.File]::GetLastWriteTimeUtc($xml)
    $start = [Diagnostics.ProcessStartInfo]::new($app)
    $start.CreateNoWindow = $true
    $start.WindowStyle = 'Hidden'
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = "$temp/bundle"
    $start.RedirectStandardError = $true
    $start.RedirectStandardOutput = $true
    foreach ($item in '--convert', $root, '--only', 'base', '--only', 'faces', '--separate') {
        $start.ArgumentList.Add($item)
    }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $result = $child.StandardOutput.ReadToEndAsync()
        $errorText = $child.StandardError.ReadToEnd()
        $child.WaitForExit()
        if ($child.ExitCode) { throw "Conversion failed: $errorText $($result.Result)" }
    } finally { $child.Dispose() }
    $catalog = $open.Invoke($null, @($root, [Action[string]]{}, [Action[string]]{ throw $args[0] }))
    if (!$catalog) { throw 'No catalog opened.' }
    Invoke-Scan
    if (!$skipped) { throw 'Unchanged complete configuration missed the fast path.' }
    Assert-Mapping $newgen 'faces/a.png' $portrait
    Assert-Mapping $both 'faces/a.png' $shared
    [IO.File]::Delete($xml)
    Invoke-Scan
    Assert-Mapping $newgen 'faces/a.png' $portrait
    Set-Config ($initial.Replace('from="a"', 'from="b"'))
    Assert-Mapping $newgen 'faces/b.png' $portrait
    Assert-Mapping $both 'faces/b.png' $shared

    $changed = New-Config @{
        $portrait = 'b.png'; $added = './a'
        'graphics/pictures/person/10001/portrait' = 'a'
        'graphics/pictures/person/10001/icon' = 'b'
        'graphics/pictures/person/r-10001/icon' = 'a'
        'graphics/pictures/comp/10001/logo' = 'a'
        'graphics/pictures/comp/10001/trophy' = 'b'
    }
    Set-Config $changed
    Assert-Mapping $newgen 'faces/b.png' $portrait
    Assert-Mapping $newUid 'faces/a.png' $added
    [IO.File]::Move("$root/faces/a.png", "$temp/a.png")
    [IO.File]::Move("$root/faces/b.png", "$temp/b.png")
    Invoke-Scan
    Assert-Mapping 'newgen_10001' 'faces/b.png' $portrait
    $hits = @($type.GetMethod('Candidates', $flags).Invoke($catalog, @($newgen, $false)))
    if ($hits.Count -ne 1) { throw "Unexpected candidate count after rescan: $($hits.Count)" }
    Assert-Mapping $newUid 'faces/a.png' $added
    Assert-Mapping $both 'base/c.png' $shared
    Assert-Mapping ($query::Player(10001)) 'faces/a.png' 'graphics/pictures/person/10001/portrait'
    Assert-Mapping ($query::PlayerIcon(10001)) 'faces/b.png' 'graphics/pictures/person/10001/icon'
    Assert-Mapping ($query::NewgenIcon(10001)) 'faces/a.png' 'graphics/pictures/person/r-10001/icon'
    Assert-Mapping ($query::Competition(10001)) 'faces/a.png' 'graphics/pictures/comp/10001/logo'
    Assert-Mapping ($query::Trophy(10001)) 'faces/b.png' 'graphics/pictures/comp/10001/trophy'

    [IO.File]::Copy("$temp/a.png", "$root/faces/loose.png")
    Set-Config (New-Config @{ $portrait = 'loose'; $added = 'b' })
    if ($skipped) { throw 'Native scanner skipped for an unpacked image.' }
    Assert-Mapping $newgen '' $portrait
    Assert-Mapping $newUid 'faces/b.png' $added
    Set-Config '<record><list id="maps"/></record>'
    Assert-Mapping 'newgen_10001' '' $portrait
    Assert-Mapping $newUid '' $added
    Assert-Mapping ($query::NewgenIcon(10001)) '' 'graphics/pictures/person/r-10001/icon'
    Assert-Mapping $both 'base/c.png' $shared

    foreach ($invalid in '', '<record/>', $changed.Replace('from=', 'bad='), $changed.Replace('</record>', '')) {
        Set-Config $invalid
        Assert-Mapping $newgen 'faces/a.png' $portrait
        Assert-Mapping $newUid '' $added
    }
    Set-Config $changed
    Assert-Mapping $newgen 'faces/b.png' $portrait
    Assert-Mapping $newUid 'faces/a.png' $added
    [IO.File]::Delete($xml)
    Invoke-Scan
    Assert-Mapping $newgen 'faces/a.png' $portrait
    Assert-Mapping $newUid '' $added

    # 上层新增的配置可引用子目录。切换扫描范围时，即使 XML 未变也必须重新判断目录归属。
    $xml = "$root/config.xml"
    Set-Config (New-Config @{ $added = 'faces/b' })
    if ($skipped) { throw 'Native scanner skipped for a new parent configuration.' }
    Assert-Mapping $newUid 'faces/b.png' $added
    Invoke-Scan { [IO.Path]::GetFileName($args[0]) -ne 'faces' }
    Assert-Mapping $newgen '' $portrait
    Assert-Mapping $newUid '' $added
    Assert-Mapping $both 'base/c.png' $shared
    Invoke-Scan
    Assert-Mapping $newUid 'faces/b.png' $added
    'PASS: external XML remapping, packed frames, resource kinds, priority, fallback and folder boundaries.'
} finally {
    if ($catalog) { $catalog.Dispose() }
    if ([IO.Path]::GetDirectoryName($temp) -eq $scratch -and [IO.Directory]::Exists($temp)) {
        Remove-Item -LiteralPath $temp -Recurse -Force
    }
}

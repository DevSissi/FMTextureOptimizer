# FM Texture Optimizer

FM Texture Optimizer 为 Windows 版《足球经理 27》预先转换外部图包。转换器将 PNG、JPEG 和静态 WebP 编码成带完整 mip 链的 BC3 纹理，逐张用 Zstd 压缩。游戏插件只读取当前要显示的图片。

**点击“开始转换”只生成纹理包，原图和 XML 留在原位。** 是否删除原图由你决定。需要回退时请保留原件。

## 下载与安装

打开[最新发布页](https://github.com/DevSissi/FMTextureOptimizer/releases/latest)，第一次使用时下载下面两个文件。

| 文件 | 用途 |
| --- | --- |
| [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) | 游戏插件，解压到 `fm.exe` 所在目录 |
| [FMTextureOptimizer.Converter.exe](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Converter.exe) | 独立转换器，可放在任意目录运行，无需安装 .NET 或 Python |

实测环境为 Windows x64、Steam 版 FM27 `27.2.1.2536568` 和 BepInEx 6 Unity IL2CPP x64 构建 #793。软件不含游戏、图包或 BepInEx。

1. 退出 FM27。尚未安装 BepInEx 时，先将 [BepInEx 6 Unity IL2CPP win-x64](https://builds.bepinex.dev/projects/bepinex_be) 解压到游戏根目录。首次启动等到主菜单出现，再退出。
2. 将插件 ZIP 解压到游戏根目录。检查 `BepInEx/plugins/FMTextureOptimizer/FMTextureOptimizer.dll` 和旁边的 `native/libzstd.dll`。旧版 FacePackLab 和新版插件只保留一份。
3. 运行转换器。它会查找 Windows “文档”里的 `Sports Interactive/Football Manager 27/graphics`。如果你用的是自定义目录，直接把文件夹拖进窗口。
4. 要把头像、球衣和队徽放进同一个包，选 `graphics`，保留“全选”或勾选实际的图包目录。点“查看原尺寸对照”检查细节，再点“开始转换”。
5. 等校验通过后启动游戏。打开相应球员或球队，在 `BepInEx/LogOutput.log` 里看到 `Game hit` 表示 FM 已经读取包中的纹理。

## 转换后的目录

以两个头像包和一套球队图包为例。原目录保持不变，另生成一个 `FMTextureOptimizer` 文件夹。

```text
graphics/
├── faces/
│   ├── 01/
│   └── 02/
├── pictures/
│   ├── kits/
│   ├── Logos/
│   └── Trophies/
└── FMTextureOptimizer/
    ├── textures.bin
    ├── index.tsv
    ├── mappings.tsv
    └── manifest.json
```

`textures.bin` 存图片。`index.tsv` 根据相对路径定位每张纹理，`mappings.tsv` 记录图片和游戏资源的对应关系，`manifest.json` 记录格式、范围和数量。`faces/01/4.png` 和 `pictures/Trophies/4.png` 会分开保存。同一个球员有多个候选时，仍由 FM 根据登记顺序选图。

## 更新与恢复

- **更换图包**后，在原目录重新转换，勾选所有还想加速的目录。同一级只生成一份包。原图完整的目录若未勾选，下次启动就会走游戏原有加载流程。
- **恢复原版**只移除当前目录的整份转换结果，其他层级的独立纹理包继续生效。自行删除原图或必需的 XML 后，恢复功能不可用。
- **删除原图…** 是独立操作。退出游戏，选好范围，检查弹窗里的目录、张数和大小。只有点击“永久删除原图”才会执行，文件不进回收站。XML、纹理包和未转换的图片会保留。用到其他插件或皮肤时，请先确认它们是否需要原图。
- 1.3.0 起生成的四文件包可以独立登记已收录且 FM 支持的映射。BC3 有损，无法从纹理包还原原始图片。具体的[删除范围和恢复条件](converter/README.md#手动删除原图)见转换器说明。

## 适用范围

- 仅加速走 FM 本地纹理加载器的资源。转换成功不代表 FM 会请求这张图。未登记的备用图、游戏不识别的资源地址，以及其他插件自行打开的文件，仍取决于各自的加载方式。
- BC3 有损，细小文字、发丝和透明边缘可能有变化。宽高分别向上补齐到 4 的倍数，最多增加 3 个透明像素。
- 纹理包体积取决于原图。已经高度压缩的 JPEG、WebP 和部分队徽转完可能更大。保留原件时还要为新包预留空间。

更多选项见[转换器说明](converter/README.md)和[插件说明](plugin/README.md)。

## 从源码构建

需要 .NET 10 SDK、PowerShell 7.3 以上版本，以及已完成 BepInEx 初始化的 FM27。插件从 `FM_GAME_DIR` 引用本机的 `BepInEx/core` 和 `BepInEx/interop`。在仓库根目录执行，先替换示例路径。

```powershell
$env:FM_GAME_DIR = 'C:\Program Files (x86)\Steam\steamapps\common\Football Manager 27'
pwsh -File ./plugin/Get-NativeLibraries.ps1
dotnet build ./plugin/FMTextureOptimizer.csproj -c ReleaseShare -o .scratch/dist/plugin/FMTextureOptimizer
dotnet restore ./converter/FMTextureOptimizer.Converter.csproj -r win-x64 --locked-mode
dotnet publish ./converter/FMTextureOptimizer.Converter.csproj -c Release -r win-x64 --self-contained true --no-restore -o .scratch/dist/converter
pwsh -File ./tools/Build-PlayerRelease.ps1
```

产物写入 `release/v版本号/`。只构建转换器时，获取原生依赖后执行两条针对转换器的 `dotnet` 命令即可，无需游戏。两个组件共用 [TextureMappings.cs](shared/TextureMappings.cs)。

使用自己的样图检查目录筛选、同名资源、重建、校验和恢复。测试使用临时副本。仅提供 `-SamplePng` 也可以运行基础测试。

```powershell
pwsh -File ./tools/Test-Converter.ps1 -Converter ./release/v1.3.1/FMTextureOptimizer.Converter.exe -SamplePng ./sample.png -SampleJpeg ./sample.jpg -SampleWebP ./sample.webp
```

## 依赖

插件使用 [BepInEx](https://github.com/BepInEx/BepInEx)、[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) 和 [HarmonyX](https://github.com/BepInEx/HarmonyX)。纹理处理使用 [BCnEncoder.NET](https://github.com/Nominom/BCnEncoder.NET)、[libwebp](https://github.com/webmproject/libwebp) 和 [Zstandard](https://github.com/facebook/zstd)。两个下载项的第三方许可和声明随插件 ZIP 提供，见 `licenses` 和 `native` 目录。

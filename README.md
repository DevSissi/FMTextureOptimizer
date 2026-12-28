# FM Texture Optimizer

为 Windows 版《足球经理 27》加速加载外部 PNG 图包。转换器把图片预先编码为 BC3 纹理，生成多级缩略图（mipmap），再用 Zstd 逐张压缩。游戏插件按需读取，玩家可随时恢复原图。

## 下载

[最新发布页](https://github.com/DevSissi/FMTextureOptimizer/releases/latest)提供两个文件。第一次使用请都下载。

| 文件 | 用途 |
| --- | --- |
| [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) | 游戏插件，解压到 `fm.exe` 所在目录 |
| [FMTextureOptimizer.Converter.exe](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Converter.exe) | 独立转换器，可放在任意目录运行，无需另装 .NET 或 Python |

实测环境为 Windows x64、Steam 版 FM27 `27.2.1.2536568` 和 BepInEx 6 Unity IL2CPP x64 构建 #793。下载文件不包含游戏、图包或 BepInEx。

## 安装并转换

1. 退出游戏。首次使用请先安装 [BepInEx 6 Unity IL2CPP win-x64](https://builds.bepinex.dev/projects/bepinex_be)，把文件解压到游戏根目录。启动游戏，等待首次初始化完成，看到主菜单后退出。
2. 将插件 ZIP 直接解压到游戏根目录。确认 `BepInEx/plugins/FMTextureOptimizer/FMTextureOptimizer.dll` 和同目录的 `native` 文件夹都存在。从 FacePackLab 升级时，先把旧插件移到 `BepInEx/plugins` 之外。
3. 运行转换器。它会查找“文档”下的 `Sports Interactive/Football Manager 27/graphics`。如果你改过游戏资料目录，可直接拖入自己的图包文件夹。
4. 默认全选。取消全选即可按实际文件夹名称勾选，比如只处理 `faces`。用“查看原尺寸对照”检查文字、发丝和边缘，满意后点击“开始转换”。
5. 等待校验完成，再启动 FM27。打开相关球员或球队，在 `BepInEx/LogOutput.log` 中看到 `Game hit` 表示游戏已读到优化后的纹理。

**请保留原 PNG、`config.xml` 和目录结构。** 转换器会在所选目录里另建 `FMTextureOptimizer` 纹理包，占用额外磁盘空间。BC3 有损，细小文字和透明边缘可能有变化。图片宽高会按 4 像素对齐。

## 更新与恢复

- 更新图包后，在原目录重新转换。新结果会替换该目录的整份纹理包，请勾选所有希望继续加速的子目录。
- 要恢复原版，退出游戏，在转换器中打开当初选择的目录，点击“恢复原版”并确认。只会移除该目录的转换结果，原图、XML 和其他层级的独立纹理包均保留。
- 插件只处理 FM27 本地纹理加载器请求的外部 PNG。遇到未选图片、失效条目或无法完整处理的映射，游戏会沿用原生加载逻辑。游戏内置资源和皮肤自行读取的文件不在此范围。

更多选项见[转换器说明](converter/README.md)和[插件说明](plugin/README.md)。

## 从源码构建

需要 .NET 10 SDK、PowerShell 7.3 以上版本和已完成 BepInEx 初始化的 FM27。项目通过 `FM_GAME_DIR` 引用本机的 `BepInEx/core` 和 `BepInEx/interop`。在仓库根目录执行以下 PowerShell 命令，先把示例路径换成自己的游戏安装位置。

```powershell
$env:FM_GAME_DIR = 'C:\Program Files (x86)\Steam\steamapps\common\Football Manager 27'
pwsh -File ./plugin/Get-NativeLibraries.ps1
dotnet build ./plugin/FMTextureOptimizer.csproj -c ReleaseShare -o .scratch/dist/plugin/FMTextureOptimizer
dotnet restore ./converter/FMTextureOptimizer.Converter.csproj -r win-x64 --locked-mode
dotnet publish ./converter/FMTextureOptimizer.Converter.csproj -c Release -r win-x64 --self-contained true --no-restore -o .scratch/dist/converter
pwsh -File ./tools/Build-PlayerRelease.ps1
```

产物写入 `release/v版本号/`。若只构建转换器，获取 Zstd 后直接执行两条针对转换器的 `dotnet` 命令即可，无需游戏。两个组件共用 [TextureMappings.cs](shared/TextureMappings.cs)。

用一张自己的 PNG 即可测试目录筛选、重建、校验、保护和恢复。测试在临时目录使用图片副本。

```powershell
pwsh -File ./tools/Test-Converter.ps1 -Converter ./release/v1.2.0/FMTextureOptimizer.Converter.exe -SamplePng ./sample.png
```

## 依赖

插件使用 [BepInEx](https://github.com/BepInEx/BepInEx)、[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) 和 [HarmonyX](https://github.com/BepInEx/HarmonyX)。纹理处理使用 [BCnEncoder.NET](https://github.com/Nominom/BCnEncoder.NET) 和 [Zstandard](https://github.com/facebook/zstd)。两项下载对应的第三方许可和声明随插件 ZIP 一起提供，见 `licenses` 和 `native` 目录。

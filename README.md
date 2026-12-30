# FM Texture Optimizer

FM Texture Optimizer 2.0.1 用于 Windows x64 版《足球经理 27》。转换器把头像、队徽、球衣等外部图包做成独立的 `.bin` 文件。游戏插件按需读取纹理。给已有图包加一份赛季更新时，只要放入新的 BIN，原来的主包可以留着。

**转换会保留原图和 XML。自行删除原件后，“恢复原版”将不可用。**

## 下载与安装

从 [GitHub Releases](https://github.com/DevSissi/FMTextureOptimizer/releases/latest) 下载。已有 2.0 图包时，只装插件就能使用。

| 文件 | 用途 |
| --- | --- |
| [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) | 游戏插件，解压到 `fm.exe` 所在目录 |
| [FMTextureOptimizer.Converter.exe](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Converter.exe) | 转换原图、迁移旧包、管理和合并 BIN。放在任意位置运行，无需另装 .NET 或 Python |

1. 退出 FM27。如果尚未安装 [BepInEx 6 Unity IL2CPP win-x64](https://builds.bepinex.dev/projects/bepinex_be)，先把它解压到游戏根目录，启动游戏至主菜单后退出。
2. 从旧版升级时，先把旧的 FacePackLab 或 FMTextureOptimizer 插件目录移出 `BepInEx/plugins`，其他插件照常保留。解压插件 ZIP 到游戏根目录，确认 `BepInEx/plugins/FMTextureOptimizer/` 下有 `FMTextureOptimizer.dll` 和 `native/libzstd.dll`。
3. 找到 FM27 实际使用的 `graphics`。默认在 Windows “文档”下的 `Sports Interactive/Football Manager 27/graphics`。已有 BIN 就放进下面的 `FMTextureOptimizer` 子目录。需要自己做图包时，运行转换器并选中 `graphics`。
4. 启动游戏，打开相应球员或球队。在 `BepInEx/LogOutput.log` 中，`Pack opened` 表示插件打开了图包，`Game hit` 表示 FM 用到了包中的纹理。

软件不含游戏、BepInEx 或图包。另有一份适合离线查看的[使用说明](使用说明.txt)。

## 给主包加一份更新

```text
graphics/
└── FMTextureOptimizer/
    ├── 00-头像.bin
    ├── 01-头像更新.bin
    └── 02-球衣.bin
```

同一目录按文件名升序加载，后面的包优先。`01-头像更新.bin` 只覆盖同一球员的头像，未更新的球员继续用 `00-头像.bin`。两份包独立保存。退出游戏，在“管理图包”里停用更新包，再启动游戏就能用回主包的头像。

文件名可用中文。数字前缀建议用相同位数，例如 `01`、`02`、`10`。要分享 2.0 图包，只需复制对应的 BIN。改名、增减图包或更改启用状态后，请重启游戏。

## 自己制作图包

在“纹理转换”页打开 `graphics`，勾选要处理的图片目录。使用 FMU 皮肤时，取消勾选 `FMU Trophy Links`，让它的图片和 XML 继续由皮肤切换工具管理。点击目录行可预览画质。“写入文件”列和下方的输出清单会随选择更新，开始前请核对文件名、位置和替换范围。

| 想做什么 | 如何操作 |
| --- | --- |
| 把头像和球队图片分开管理 | 选“按目录分包”，勾选 `faces` 和 `pictures`，生成 `faces.bin` 和 `pictures.bin`。想把某个子目录拆出来，打开该行的“单独导出” |
| 多个文件夹只发一个文件 | 选“合成一个 BIN”，指定文件名，例如 `Main.bin` |
| 把新下载的原图补进主包 | 选“追加到已有 BIN”，勾选补充图，指定目标 BIN |
| 把主包和几个更新包做成一个文件 | 在“管理图包”页勾选这些 BIN，把更新包排在主包之后，点“合并所选” |
| 升级 1.x | 在“管理图包”页找到旧包，点“迁移”。保留旧包的整套文件，给新包另取文件名 |

2.0.1 降低了整理 XML 映射时的内存占用，默认根据图片尺寸和可用内存调整同时处理的张数。如果仍提示内存不足，可在“纹理转换”页勾选“低内存模式”，继续合成一个 BIN。详见[内存不足或转换中断](converter/README.md#内存不足或转换中断)。

**永久合并会改变新包中保留的图片。** 相同纹理可共用一份数据。已被完全替代、没有其他用途的旧图不再写入新包。想保留随时撤销更新的能力，请把补充包单独放着。另存合并结果后，留在加载目录的原包仍会参与排序。

1.x 四文件包的 `textures.bin` 依赖同目录中的 `index.tsv`、`mappings.tsv` 和 `manifest.json`。请勿只复制或改名其中的 BIN。新插件会先读取旧包，再加载同级的 2.0 包。迁移会复用已校验的 BC3 + Zstd 压缩帧，避免再次有损编码。早期缺少完整映射的旧包还需要原来的 XML。

## 画质、占用与恢复

- 支持 PNG、JPEG、JFIF 和静态 WebP。BC3 有损，细小文字、发丝和透明边缘可能有变化。宽高各向上补齐到 4 的倍数，最多增加 3 个透明像素。
- 每张纹理保留完整 mip 链，再用 Zstd 无损压缩。部分 JPEG、WebP 和队徽转完可能更大。转换时需要为新包留出额外空间。
- “恢复原版”在你确认且原图和 XML 通过核验后，永久删除当前层级所有启用的图包，文件不进回收站。只想撤下某个更新包，请用“停用”。目录行的“删除原图”是独立的永久删除操作，详见[删除范围和恢复条件](converter/README.md#手动删除原图)。
- FM 只会显示有对应加载入口的图片。游戏不识别的球场或媒体地址、皮肤专用配置、其他插件直接打开的文件可能仍需原件。

更多操作见[转换器说明](converter/README.md)。图包加载规则、转播兼容范围和开发接口见[插件说明](plugin/README.md)。

## 实测范围

测试 2.0.0 时，在没有原图和 XML 的目录中，用 FM27 抽查了 586 张纹理，来源和完整 mip 链均符合预期。英超比赛中，FM Scoreboards 3.1.50 和 FM27 EPL Pre-match Broadcast 0.6.144 显示了主队赛前名单和队徽。开球后可见首发和替补头像，进球动画也显示了进球者和助攻者的头像。本场没有触发客队分组介绍页，其他联赛样式尚未逐项实测。

[实机核对范围](plugin/README.md#实机核对范围)列出了转播与皮肤兼容的检查结果。[读取性能](plugin/README.md#读取性能)列出了建索引耗时、工作集增量和游戏内纹理请求耗时。2.0 首测延迟高于旧版，同一进程复测时接近旧版，波动原因尚未确定。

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

插件 ZIP 和转换器 EXE 写入 `release/v2.0.1/`。打包时加 `-Bundle` 可另生成含两个附件和[使用说明](使用说明.txt)的网盘分享包。只构建转换器时，获取原生依赖后执行两条针对转换器的 `dotnet` 命令即可，无需游戏。两个组件共用 [BIN 格式和映射代码](shared/)。

在 Windows 上用自己的样图检查目录筛选、图包合并、校验与恢复。脚本使用临时副本。只提供 PNG 即可运行基础测试。JPEG 和 WebP 一起提供。另加 `-LegacyConverter` 指向 1.3.1 转换器，可检查迁移前后的压缩帧。

```powershell
pwsh -File ./tools/Test-Converter.ps1 -Converter ./release/v2.0.1/FMTextureOptimizer.Converter.exe -SamplePng ./sample.png -SampleJpeg ./sample.jpg -SampleWebP ./sample.webp
```

## 依赖

插件使用 [BepInEx](https://github.com/BepInEx/BepInEx)、[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) 和 [HarmonyX](https://github.com/BepInEx/HarmonyX)。纹理处理使用 [BCnEncoder.NET](https://github.com/Nominom/BCnEncoder.NET)、[libwebp](https://github.com/webmproject/libwebp) 和 [Zstandard](https://github.com/facebook/zstd)。两个下载项的第三方许可和声明随插件 ZIP 提供，见 `licenses` 和 `native` 目录。

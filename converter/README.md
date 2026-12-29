# FM Texture Optimizer 转换器

从 [GitHub Releases](https://github.com/DevSissi/FMTextureOptimizer/releases/latest) 下载 `FMTextureOptimizer.Converter.exe`，放在任意位置运行。游戏需要[配套插件](../plugin/README.md)才能读取生成的纹理包。

## 选择图片

1. 退出游戏。程序默认查找 Windows “文档”里的 `Sports Interactive\Football Manager 27\graphics`，支持文档重定向和常见 OneDrive 目录。也可以浏览、粘贴路径或拖入文件夹。
2. 窗口列出真实存在的一级子目录，计数包含其下所有子目录。默认全选，取消全选后可以单独勾选。当前目录的散图放在“本层图片”，没有可转换图片的目录会变灰。
3. 想把 `faces` 和 `pictures` 放进一份包，就在 `graphics` 里选这两项。要只选部分球衣或队徽，进入 `graphics\pictures` 再勾选。核对“输出位置”，每个选定的根目录对应一份独立纹理包。
4. 选择“查看原尺寸对照”可并排检查原图和解码后的 BC3 图，支持同步滚动。BC3 有损，尤其要检查小字、徽章、线条和透明边缘。宽高按 4 像素对齐，可能增加透明边。
5. 点击“开始转换”。程序只读取原件，在临时目录生成新包，回读校验通过后才替换当前目录的旧包。取消、整次任务失败或没有成功转换的图片时保留旧包。个别坏图见“查看处理明细”。

## 支持的格式

可选扩展名为 `.png`、`.jpg`、`.jpeg`、`.jfif` 和 `.webp`，不区分大小写。程序根据文件内容选择解码器。例如错用 `.png` 扩展名的静态 WebP 也能转换。动态 WebP 会列在跳过清单里。

PNG 和 JPEG 通过 Windows WIC 解码，WebP 通过 EXE 内附的 libwebp 解码。如果程序提示 WebP 解码库不可用，请检查 Microsoft Visual C++ x64 运行库。必要的旧 PNG 校验值修正和 JPEG 附加信息兼容处理只发生在内存中。

所有输入统一解码为 BGRA 像素，生成完整 mip 链，编码为 BC3 后再逐张用 Zstd 无损压缩。游戏不会再把纹理转换成 PNG。纹理包和原图分别占用空间，已有高压缩率的图转后可能变大。

## 更新、独立使用与恢复

- 需要更新时，选回原目录，重新勾选所有仍希望加速的目录。新结果替换当前层级的整份包。原件齐全但未勾选的内容会恢复使用原图。
- 1.3.0 生成的包内含可解析的 XML 映射。原件已经全部缺失的一级目录，在转换其他目录时会自动保留其压缩帧和映射，无需重新编码。旧包只剩部分原件、映射跨越已归档和待转换目录等无法安全替换的情况，程序会停止并保留旧包。
- **一键恢复**适用于保留原图、XML 和原有目录结构的玩家。退出游戏，打开原来转换时选择的文件夹，点击“恢复原版”并确认。只移除当前目录的整份转换结果，勾选状态不影响恢复。原图、XML 和下级独立纹理包保持原样。
- 若原图或必需的 XML 已经缺失，程序不会移除仍在使用的包。只有纹理包时可预览已转换图片。BC3 不能无损还原原图。要恢复时先从自己保留的原始图包补回文件。
- 多层纹理包并存时，游戏优先查找离图片最近的一份。界面可查看下级纹理包。移除下级纹理包后，上级包可能重新生效。

1.0 和 1.1 的旧目录 `FacePackLab.cache`、1.2 的四文件包仍支持校验和恢复。原图完整时可重新转换以升级。遇到同级新旧包并存、同名目录混有其他文件，或旧的 `approved.tsv` 专用图库，程序不会替换或移除它们。

## 命令行

EXE 是图形程序。使用 PowerShell 的进程重定向可读取 JSON 结果和错误。

```powershell
$folder = 'D:\FM27\graphics'
$arguments = @('--convert', ('"' + $folder + '"'), '--only', 'faces', '--only', 'pictures')
$process = Start-Process -FilePath '.\FMTextureOptimizer.Converter.exe' -WindowStyle Hidden -PassThru -Wait -ArgumentList $arguments -RedirectStandardOutput result.json -RedirectStandardError error.txt
$process.ExitCode
```

| 命令 | 用途 |
| --- | --- |
| `--convert FOLDER` | 转换所有受支持的图片 |
| `--convert FOLDER --only faces --only .` | 只选 `faces` 和本层散图，可重复指定实际子目录名 |
| `--verify FOLDER` | 校验索引、每个压缩帧、mip 链长度及映射，独立包也可校验 |
| `--restore FOLDER` | 确认原件可用后直接移除纹理包，无二次询问 |

`FOLDER` 是图包根目录，不含末尾的 `FMTextureOptimizer`。`Converted` 是本次转换的数量，`Preserved` 是从无原图目录保留的旧纹理数量，`OutputBytes` 包含整份输出。`RetainedPack` 仅在旧包未能清理时记录位置。覆盖旧包时如需在跳过坏图后继续，命令行必须显式添加 `--accept-partial`。

退出码 0 表示成功，1 表示运行错误，2 表示已生成纹理包且有跳过项，3 表示未生成新包。

## 构建

使用 .NET 10 SDK，支持从 Linux 交叉发布 Windows WPF。先在仓库根目录执行 `pwsh -File ./plugin/Get-NativeLibraries.ps1` 获取本地依赖及许可，再按[构建说明](../README.md#从源码构建)发布。转换器的第三方许可和声明随插件 ZIP 一起分发。

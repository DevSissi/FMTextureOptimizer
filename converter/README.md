# FM Texture Optimizer · FM27 纹理优化器 1.2.0

从 [GitHub Releases](https://github.com/DevSissi/FMTextureOptimizer/releases/latest) 下载并运行 `FMTextureOptimizer.Converter.exe`。无需安装 Python、WSL 或 .NET SDK。转换器负责生成纹理包，FM27 需要[配套插件](../plugin/README.md)才能读取它。

## 选择图包

1. 退出 FM27。转换器启动时会在 Windows“文档”下查找 `Sports Interactive\Football Manager 27\graphics`，兼容文档重定向和常见 OneDrive 路径。找到后自动扫描，等你确认再转换。其他位置可以浏览、粘贴路径或拖入文件夹。
2. 勾选项取自所选目录实际存在的一级子文件夹，包含各自更深层的 PNG。默认“全选”，单项灰显。取消“全选”后可单独勾选一个或多个目录。没有 PNG 的目录不可选。“本层 PNG”只包含直接放在当前目录中的 PNG。
3. 在 `graphics` 勾选 `faces`，纹理包会建在 `graphics\FMTextureOptimizer`。点“仅头像”会进入 `graphics\faces`，可以再选其中的图包，纹理包会建在 `faces\FMTextureOptimizer`。点“全部图像”返回 `graphics`。核对界面中的输出位置再开始。
4. 左图为实际原图，右图为同一张图经过编码、压缩、解压和解码后的纹理。单击缩略图或“查看原尺寸对照”可按实际像素并排比较，大图支持同步滚动。
5. 点“开始转换”，等待校验完成后再启动游戏。请保留 PNG 和 `config.xml` 在原位置。纹理包会额外占用磁盘空间。修改图片或配置后可重新转换。缺少游戏映射的图片不会自动出现在游戏里。

## 重新转换和恢复原版

同一根目录只生成一份纹理包。再次转换会用这次选定的图片**替换整份旧纹理包**，未选的图仍保留原件。工具先写临时目录，完整回读校验通过后再更换。取消、整包失败或没有成功转换的图片时，不会替换原纹理包。个别坏图会列在“查看处理明细”中。如果已有纹理包，跳过坏图前会询问是否继续替换。

游戏优先使用离图片最近的纹理包目录。比如 `faces` 和 `graphics` 都有纹理包时，头像会先使用 `faces` 这一份。要统一使用上层纹理包，先在子目录中点“恢复原版”，再在上层选择要转换的内容。界面会列出发现的下级纹理包，点开可切换到相应文件夹。

**恢复原版只移除当前目录的整份纹理包**，不受复选框范围影响。确认前请核对提示中的完整路径。工具保留所有 PNG、XML 和下级独立纹理包。有上级纹理包时，移除当前纹理包后，上级纹理包可能重新生效。

## 升级旧版

1.0 生成的双文件纹理包和 1.1 生成的四文件纹理包都可直接校验或恢复。重新转换时，程序先验证旧包和原图，再生成新版纹理包。新包通过校验后才会替换旧包。若新包发布失败，工具会尝试将旧包移回原位。

同一目录中同时有新旧两份纹理包时，工具会停止处理，避免覆盖或误删。退出游戏后，把需要保留的备用版本移到图包目录外，再扫描当前目录。

原图缺失、纹理包损坏或同名目录中混有其他文件时，工具会停止恢复。含 `approved.tsv` 的新旧专用图库均只读，可看预览，不能重新转换或恢复。

## 命令行

在 EXE 所在目录打开 PowerShell。程序本身没有控制台，下面的命令将结果和错误分别写入文件。

```powershell
$folder = 'D:\FM27\graphics\faces'
$arguments = @('--convert', ('"' + $folder + '"'), '--only', '01GUNZO', '--only', '02need')
$process = Start-Process -FilePath '.\FMTextureOptimizer.Converter.exe' -WindowStyle Hidden -PassThru -Wait -ArgumentList $arguments -RedirectStandardOutput result.json -RedirectStandardError error.txt
$process.ExitCode
```

| 命令 | 用途 |
| --- | --- |
| `--convert FOLDER` | 递归转换所有 PNG |
| `--convert FOLDER --only 01GUNZO --only .` | 转换 `01GUNZO` 及本层 PNG，可多次指定实际子目录名 |
| `--verify FOLDER` | 读回校验该目录的索引、压缩帧、mip 链长度及适用的映射表 |
| `--restore FOLDER` | 直接恢复当前目录，无二次确认。请先退出 FM27 并核对目录 |

`FOLDER` 是图包文件夹，不含末尾的 `FMTextureOptimizer`。转换成功时，JSON 中的 `OutputBytes` 是完整输出目录的总字节数。`RetainedPack` 仅在有旧目录未能清理时记录具体路径。覆盖旧纹理包时如需跳过坏图，必须显式添加 `--accept-partial`。退出码 0 表示成功，1 表示运行失败，2 表示已发布但有跳过，3 表示未发布。

## 纹理包结构

- `index.tsv` 记录相对路径、纹理尺寸、数据偏移和帧长度，保留子目录和文件名大小写。
- `textures.bin` 为每张纹理保存一帧 Zstd 压缩的 BC3 数据和完整 mip 链。BC3 会改变部分颜色和透明度，Zstd 保留完整的 BC3 数据。宽高分别向上补至 4 的倍数，最多增加 3 像素透明边。小图和有严格边界的图案请先检查效果。
- `mappings.tsv` 保存图片属性及可完整解析的 `config.xml` 映射组。无法覆盖的配置由游戏处理。
- `manifest.json` 记录格式版本、编码、选中范围、成功数量和完成标记。

## 从源码构建

使用 .NET 10 SDK，在仓库根目录执行。支持 Linux 交叉发布 Windows WPF 应用。先用 `pwsh -File ./plugin/Get-NativeLibraries.ps1` 获取 Zstd 运行库及许可。依赖版本见 `converter/packages.lock.json`。

```bash
dotnet restore converter/FMTextureOptimizer.Converter.csproj --runtime win-x64 --locked-mode
dotnet publish converter/FMTextureOptimizer.Converter.csproj --no-restore -c Release -r win-x64 --self-contained true -o .scratch/dist/converter
```

发布目录包含单文件程序和 `licenses/`，请一起分发。PNG 和预览纹理解码使用 Windows WIC，BC3 编码使用 [BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET)，Zstd 使用 [libzstd](https://github.com/facebook/zstd)。

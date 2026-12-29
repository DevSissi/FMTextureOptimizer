# FM Texture Optimizer 游戏插件

适用于 Windows 版 FM27 和 BepInEx 6 Unity IL2CPP x64。请与[同一版本的转换器](../converter/README.md)搭配使用。无需指定盘符、图包名称或用户文件夹。

## 安装

1. 退出 FM27。首次使用请安装 [BepInEx 6 Unity IL2CPP win-x64](https://builds.bepinex.dev/projects/bepinex_be)，启动游戏至主菜单，等初始化完成后退出。
2. 把 [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) 解压到 `fm.exe` 所在目录。应能找到 `BepInEx/plugins/FMTextureOptimizer/FMTextureOptimizer.dll` 和旁边的 `native/libzstd.dll`。旧 FacePackLab 与新版使用同一个插件标识，一次只保留一份。
3. 在转换器里选择图包所在的文件夹。要统一处理头像和球队图片，请选 `graphics`，勾选 `faces` 和 `pictures` 后开始转换。也可以单独选择子目录生成独立纹理包。
4. 等校验通过后启动游戏。在 `BepInEx/LogOutput.log` 里搜索 `FM Texture Optimizer`。

| 日志 | 含义 |
| --- | --- |
| `Pack opened` | 已打开纹理包并读取索引 |
| `Configuration hit` | 该组配置由包内映射提供 |
| `Standalone mappings` | 已按包内记录登记资源，包含缺少 XML 的图包 |
| `Game hit` | FM 实际用到了包内的 BC3 纹理 |
| `Pack unavailable` 或 `Original texture fallback` | 包或条目无法使用，交回游戏原有加载流程 |

命中日志只记录前几次。打开了纹理包不代表每个页面都会调用它。

## 1.3 系列纹理包

游戏目录里的 `BepInEx/plugins/FMTextureOptimizer` 放插件。图包目录里的 `FMTextureOptimizer` 放下面四个文件，整套使用。

| 文件 | 用途 |
| --- | --- |
| `textures.bin` | 每张图片对应一个独立的 Zstd 压缩帧，内容为完整的 BC3 mip 链 |
| `index.tsv` | 以图包根目录下的相对路径记录纹理尺寸、偏移与长度 |
| `mappings.tsv` | 记录图片名、原件属性、XML 对应关系和 FM 资源地址 |
| `manifest.json` | 记录版本、编码、图片数量、选中范围和完成状态 |

例如 `faces/01/4.png`、`faces/02/4.png` 和 `pictures/Trophies/4.png` 可以同时保留。纹理按路径区分。前两张可以映射到同一个人物，奖杯则属于不同的资源。游戏会根据候选顺序选择实际显示的图片。

### 游戏启动时

FM 仍会发现图包目录。对于可完整处理的配置，插件核对 XML 属性后使用包内的记录，跳过配置正文和原图内容。即使原目录和 XML 不在，1.3.0 起生成的包仍可登记已收录且受支持的资源。缺少部分 XML 时会按包内的目录顺序登记，避免早期图包抢占后装图包的位置。

特殊名单、无法解析的配置、存在冲突的上层映射等仍会用到原生扫描。请保留原始图包。图片转换成功并不表示游戏一定有相应的显示位置。例如实测的 FM27 `27.2.1.2536568` 对 `graphics/pictures/stadium/<ID>/background`、`graphics/pictures/stadium/<ID>/stadium` 和 `graphics/pictures/media_source/<ID>/logo` 没有返回本地资源键。插件可以打包图片，但无法单独让相关页面显示它们。

### 需要图片时

插件从请求路径向上查找最近的纹理包。命中后直接读取对应数据块，解压到 Unity 纹理内存并提交 DXT5 纹理。无需把全部图片读进内存。FM 对扩展名有限制，`.jpeg`、`.jfif` 和 `.webp` 通过虚拟 PNG 路径提交。磁盘上不会生成临时 PNG。

原图被替换或纹理损坏时，插件尝试交回游戏处理。原件已经缺失或格式不被 FM 识别时，游戏可能只能显示默认图。旧版双文件包和四文件包仍可读取，但缺少独立映射的旧包仍需原件。

同级出现新旧两套包时优先使用 `FMTextureOptimizer`。最近的一份包如果损坏或没有选中这张图，交回 FM 处理，不使用上级包中的过期副本。

## 恢复与兼容性

退出游戏，在转换器里选回当初的目录，点“恢复原版”并确认。它只移除当前目录的转换结果，不动原图、XML 和下级独立纹理包。下次启动时插件找不到这份包，就会让 FM 照原来的方式加载。若仍有其他层级的包，它们可能继续生效。

游戏内置资源、皮肤和其他插件自行读取的文件不经过本插件。请保留它们需要的原图和 XML。BC3 有损，不能从纹理包无损还原原始图片。更新图包后请退出游戏并重新转换，文件大小和修改时间都没变化的替换无法通过文件属性识别。

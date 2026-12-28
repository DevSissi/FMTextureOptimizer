# FM Texture Optimizer（FM 纹理优化器）

## FM27 游戏插件 · 1.2.0

适用于装有 BepInEx 6 Unity.IL2CPP x64 的 Windows 版 FM27。分享版无需配置文件，适合保留原 PNG 和 `config.xml` 的图包。分享包不包含游戏、图片、BepInEx 或游戏接口文件。

### 安装和转换

1. 退出 FM27。若已安装旧版 FacePackLab 或另一版 FM Texture Optimizer，请先把原插件目录移到 `BepInEx/plugins` 之外。新旧版沿用同一 BepInEx 标识，每次只安装一份。
2. 下载 [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) 并解压至 `fm.exe` 所在目录。确认 `BepInEx/plugins/FMTextureOptimizer/` 下有 `FMTextureOptimizer.dll`、`native/libzstd.dll` 和 `native/LICENSE.zstd.txt`。
3. 打开 `FMTextureOptimizer.Converter.exe`。默认查找 Windows “文档”下的 `Sports Interactive/Football Manager 27/graphics`。若改过游戏用户目录，请浏览到实际路径。可以选整个 `graphics`、`graphics/faces` 或单个图包。
4. 按实际名称勾选子文件夹，每项包含其全部下级目录。当前文件夹直接存放的 PNG 单独列为一项。点击“开始转换”。再次转换将替换当前文件夹的整份纹理包，请一并勾选需要保留的内容。
5. 保留所有原 PNG、`config.xml` 和目录结构。转换器在所选目录下生成一个 `FMTextureOptimizer` 文件夹，需要额外磁盘空间。这份纹理包和游戏安装目录中的同名插件文件夹分别存放。
6. 启动游戏并打开相关页面，在 `BepInEx/LogOutput.log` 搜索 `FM Texture Optimizer`。`Pack opened` 表示纹理包已打开，`Configuration hit` 表示复用了整组映射，`Game hit` 表示游戏实际使用了包中的纹理。命中日志只记录前几次。

| 纹理包文件 | 用途 |
| --- | --- |
| `manifest.json` | 记录格式版本、编码、图片总数、所选目录及转换完成状态。 |
| `mappings.tsv` | 记录图片属性和匹配完整的 XML 映射组，供插件核对原图、配置和资源键。 |
| `index.tsv` | 按图片相对路径索引尺寸、偏移和压缩长度。 |
| `textures.bin` | 保存每张图独立的 BC3 纹理和完整 mip 链，再分别用 Zstd 压缩。 |

### 生效范围与兼容性

- **扫描图包时**，FM 仍会发现目录和配置文件。插件按组核对 XML 的大小和修改时间。整组已转换、映射规则受支持且与上层名单无冲突时，插件把纹理包中的映射交给 FM 建立索引，跳过该组图片文件枚举和 XML 正文解析。遇到未选图片、缺图、特殊相对路径、额外名单、无法确认的上层映射或同组多张图指向同一资源键时，由 FM 解析该组。原生解析子目录时，FM 仍可能读取上层 XML。
- **加载纹理时**，插件按 FM 本地纹理提供器请求的实际路径匹配图片，并核对新格式纹理包记录的原图属性。命中时只读对应的数据块，跳过原 PNG 的读取和解码。即使某组采用原生 XML，已转换的图片仍可命中。未选、已修改、缺失或损坏的条目由 FM 加载。
- **新旧纹理包并存时**，插件从文件所在目录向上查找最近的纹理包。同一级优先读取 `FMTextureOptimizer`，如发现坏包或缺图则交回 FM，不用同级旧包或上级目录补位。转换器发现同一级存在两份纹理包时会提示冲突，暂停替换和恢复。
- **使用旧版纹理包时**，可以直接升级游戏插件。1.1.0 的 `FacePackLab.cache` 内有 `index.tsv`、`data.bin`、`maps.tsv` 和 `manifest.json`，插件仍能读取其中的纹理和映射。1.0.0 只有 `index.tsv` 与 `data.bin`，继续加速纹理解码，映射由 FM 解析。
- **更新图包时**，移动整个目录并保留相对路径。替换、删除或新增 PNG、修改 XML 后，请退出 FM27 并重新转换。大小和修改时间都相同的同名替换无法靠文件属性识别。旧版双文件包没有原图属性记录。
- **游戏内置资源包、未映射图片和 JPG** 不经过这条路径。皮肤或其他插件自行读取的图片也由相应程序处理。转换器不会为缺少头像的人物创建新映射。每个纹理包首次打开时需要读取索引，实际启动耗时取决于图包与硬件。

BC3 是有损编码，Zstd 压缩保持 BC3 数据不变。为满足 4×4 块布局，转换器会把宽和高分别向上补到 4 的倍数，多出的像素透明，原图不会缩放。例如 350×110 会补到 352×112。游戏按控件尺寸适配纹理时，极细线条、小字、边框或对齐要求严格的非方形素材可能出现可见差异，建议先选小包并在对应页面与原图对照。

### 恢复原版

退出 FM27，打开转换器，选择当初生成纹理包的目录，点击“恢复原版”并确认。此操作移除当前目录已核验的整份纹理包，保留 PNG、XML 和下级目录中的独立纹理包，不受勾选范围影响。若上层另有纹理包，移除后它可能重新生效。要暂时停用全部优化，可退出游戏后把插件文件夹移到 `BepInEx/plugins` 之外。

若日志出现 `Pack unavailable`、`Original configuration fallback` 或 `Original texture fallback`，请检查对应图包的原图、XML 和纹理包是否完好。

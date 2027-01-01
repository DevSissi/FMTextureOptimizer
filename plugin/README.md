# FM Texture Optimizer 游戏插件

适用于 Windows x64 版 FM27 和 BepInEx 6 Unity IL2CPP x64。2.1 插件支持在同一 BIN 中混用 BC1 和 BC3 纹理，每张纹理可用 Zstd 或 Crunch 存储。插件也兼容 2.0 单文件 BIN 和 1.x 图包。需要制作、升级或管理图包时，请使用[配套转换器](../converter/README.md)。

## 安装与检查

1. 退出游戏。首次使用请安装 [BepInEx 6 Unity IL2CPP win-x64](https://builds.bepinex.dev/projects/bepinex_be)，启动游戏到主菜单后退出。
2. 先核对版本，2.1 转换器生成的 BIN 需要 2.1 插件。把 [FMTextureOptimizer.Plugin.zip](https://github.com/DevSissi/FMTextureOptimizer/releases/latest/download/FMTextureOptimizer.Plugin.zip) 解压到 `fm.exe` 所在目录。应能找到 `BepInEx/plugins/FMTextureOptimizer/FMTextureOptimizer.dll` 和同目录下的 `native/libzstd.dll`、`native/fmtocrunch.dll`。旧 FacePackLab 和新版共用插件标识 `fm27.facepacklab`，一次只保留一份。
3. 把需要启用的 BIN 放在用户资料目录的 `graphics/FMTextureOptimizer/` 下。默认的 `graphics` 在 Windows “文档”下的 `Sports Interactive/Football Manager 27/` 里。每份 2.x 图包只需一个文件。
4. 启动游戏，打开球员或球队页面。在 `BepInEx/LogOutput.log` 搜索 `FM Texture Optimizer`。命中日志只记录前几次。

| 日志关键词 | 含义 |
| --- | --- |
| `Pack opened` | 成功打开图包索引，可查看文件路径和条目数 |
| `Configuration hit` | 插件已处理这组配置，跳过 FM 的原生扫描 |
| `Standalone mappings` | 已登记当前可从 BIN 取图的 FM 资源键 |
| `Game hit` | FM 实际读到了纹理，可查看来自哪个包、哪张图 |
| `Pack unavailable` | 这个包没能打开，检查是否完整，可在转换器中校验 |
| `Texture candidate failed` | 某个候选纹理加载失败，尝试其他候选 |
| `Original texture fallback` | 插件遇到异常，交回 FM 的加载流程 |

要完全停用插件，退出游戏后把 `BepInEx/plugins/FMTextureOptimizer` 移出 `plugins`。只有 BIN、没有原图的资源随之失效。需要用原图时，请参阅[恢复原版](../converter/README.md#管理图包与恢复原版)。

## 图包加载顺序

- 同一目录里，兼容的 1.x 包先加载，然后按文件名升序加载 2.0 和 2.1 的 `.bin` 文件。比较时先忽略大小写，结果相同再区分大小写。建议用等宽数字前缀，例如 `00-主包.bin`、`01-更新.bin`、`02-补充.bin`。后面的包优先。
- 原始相对路径和 FM 资源键分别建索引。两份包即便文件名不同，也能为同一个资源提供更新。停用补充包并重启游戏后，同一资源会重新使用仍启用的低优先级包。原包内容不变。
- 按文件路径查找时，以最近一层图包目录为准。同层优先选择 `FMTextureOptimizer`，没有它才查找旧的 `FacePackLab.cache`。如果有下级独立包，改动上级包不一定影响这些图片。
- 插件跳过打不开的 BIN，其他同级包仍可用。某张图读取失败时，会继续查找同一请求的其他候选。没有可用纹理时，FM 或转播插件仍可走原来的加载流程。若缺少原图，可能显示默认素材。

### 原图和 XML

扫描时，插件把包里收录的映射登记给 FM。1.3.0 及以后的包可以在没有原图和 XML 时独立提供已收录且 FM 支持的资源。旧版双文件包和早期四文件包仍可能依赖原始 XML。升级时保留整套旧文件，使用转换器的“迁移 1.x 图包”。

**开发版默认优先使用有效的外部 `config.xml`，已发布的 2.1.1 尚不包含此功能。** 例如，转换时的配置位于 `graphics/faces/NG/config.xml`，更新时仍放在这里。保留图片原来的相对路径和文件名，工具可以按赛季重新分配 `from` 和 `to`。插件在下次游戏扫描图包时自动应用，无需手动刷新。游戏运行期间不会持续监听文件。

| 外部配置 | 扫描结果 |
| --- | --- |
| 与打包时的文件长度和修改时间相同 | 直接使用包内映射。同一路径有多份配置时，须全部匹配 |
| 标准 FM 映射已改变 | 按整份 XML 更新内存中的分配。新增、改指和删除一并生效，不改写 BIN |
| 合法空列表，例如 `<record><list id="maps"/></record>` | 清空这份配置的映射。其他配置仍可提供同一资源 |
| 文件缺失、为空、不可读、结构无效或内容截断 | 使用可用的包内映射。删除文件会恢复打包时的分配 |

已入包的图片可直接从 BIN 读取。新映射指向未打包的图片时，请保留原图，游戏仍可尝试加载。特殊名单、未完整收录的配置和上层 XML 也可能由游戏原生扫描。新图片或像素内容有变动时，需要转换相应图片才能更新 BIN。

插件用文件长度和修改时间判断变化。同长度改写只要更新了修改时间就能识别。如果工具同时保留了这两项属性，插件可能继续沿用旧映射。请让生成工具正常更新文件修改时间。

FM27 `27.2.1.2536568` 以往测试中没有为 `graphics/pictures/stadium/<ID>/background`、`graphics/pictures/stadium/<ID>/stadium` 和 `graphics/pictures/media_source/<ID>/logo` 返回本地资源键。打包不会让相关页面自动出现。皮肤会动态启用、停用的配置和其他插件直接打开的原件请单独保留。

### FMU 奖杯

使用 FMU 皮肤时，保留 `graphics/FMU Trophy Links` 下的图片和配置。制作图包和手动删除原图时，请取消勾选该目录，让皮肤切换工具继续启用或停用它的 `config.xml`。可以单独转换 `pictures/Trophies` 中的奖杯。

部分奖杯链接虽以 `.png` 结尾，实际内容是 WebP。FM 请求这类链接时，插件核对当前 XML 映射、奖杯来源路径和文件属性。条件吻合时使用同编号的 BIN 奖杯，赛事标志仍可独立查询。旧包迁移的奖杯可能没有原图摘要，这时无法分辨大小和修改时间都未变的另一个 WebP 文件。

## FM Scoreboards 转播兼容

检测到 FM Scoreboards 后，插件通过 Harmony 接入它的共享头像、队徽和赛事标志加载入口。FM27 EPL Pre-match Broadcast 通过这些入口取图时也可使用 BIN。无需修改转播插件的 DLL 或设置。没有对应图片时继续使用原插件的素材和回退逻辑。

- 普通头像、高清头像、预览和名单预加载共用转播插件的缓存。`GetPreview` 优先使用 XML 单独指定的 `icon`，和正图共用一帧时复用正图。只有图标时，高清请求仍会继续查找正图。
- 带边框的 GUNZO 卡片使用 `fullCard` 标记。请求透明抠图时可以选用低优先级包里的抠图，卡片不充当抠图。共享入口只传数字编号时，先查普通球员，再查随机人。
- 队徽按俱乐部编号查询，赛事标志与奖杯分开查询。即使它们共用 FM 的 `comp_*` 键，转播插件也可以专门请求赛事标志。
- 转播插件启用 `FMTigrottoMatchday` 同时段比分时，队徽、赛事标志和头像可复用本场借用的纹理。渲染器执行 `Reset` 时归还这些纹理。
- 请保留转播插件自己的 `BroadcastAssets`。联赛主题、动画、国旗、字标和备用队徽仍由转播插件管理。检查 3.1.50 的代码可见，比甲样式在共享队徽缺失后还会查找本地队徽，欧冠计分牌直接读取自己的主题素材。
- 单独导出战报 PNG 时，`MatchReportExport.Mark` 会优先查找原图。原图与更新包不一致时，导出图片可能与转播画面不同。此项仅核对了代码，尚未实际导出。

共享头像和队徽沿用 FM Scoreboards 的缓存规则。3.1.50 进入下一场比赛时，先重置名单，再根据新名单移除不再使用的头像。队徽可跨场复用，最多保留 64 份。赛事标志缓存随转播插件配置版本更新。

`Broadcast adapter enabled` 说明某一组接口已接入。`Broadcast hit` 才表示该入口实际从图包取得了纹理，日志会列出方法、包名和相对路径。`Broadcast adapter unavailable` 表示某一组接口未能接入，`Original broadcast fallback` 表示某次请求遇到异常并回退。可据此区分游戏页面和转播画面的加载情况。

## 实机核对范围

以下是 2.0.0 的实机记录。2.1 新增的 BC1 和 Crunch 纹理不在这次测试范围内。

在只放三份 BIN 的独立目录中，FM27 抽样加载了 586 张纹理，覆盖普通和随机人头像、队徽、赛事图片、2D 和 3D 球衣及门将款式。返回的纹理均可追溯到预期 BIN，完整 mip 链与包内数据一致。另用小包验证了同编号不同类型的查询、更新包优先、撤下更新包后的回退，以及跳过损坏索引和压缩帧。

启用 FMU 链接后，原先加载失败的 WebP 伪 PNG 已从 BIN 取得 300×300 的奖杯纹理，9 级 mip 全部匹配。对照用的普通 PNG 仍由游戏加载。按同一编号调用 `Competition` 和 `Trophy`，分别取得 512×512 的赛事标志和 300×300 的奖杯。

在游戏菜单调用 FM Scoreboards 3.1.50 的共享入口，核对了完整头像卡片、抠图、预览、队徽和赛事标志的来源。缺图时原插件仍能从磁盘读取备用头像和队徽。

另在没有转播原图的英超比赛中，使用 FM Scoreboards 3.1.50 和 FM27 EPL Pre-match Broadcast 0.6.144 核对了以下画面。

- 赛前实际播放了主队首发文字、号码和队徽。后台查到 11 张首发头像。本场没有触发客队分组介绍页。
- 开球后，记分牌和底部的首发、替补头像可见。进球动画中的进球者和助攻者头像都复用了赛前已加载的完整卡片，`fullCard` 均为 `true`。
- 切换名单时，原有 37 张缓存头像中复用了 9 张，另外 28 个旧纹理对象已释放。新名单的 40 张头像均命中 BIN。上述结果只覆盖本次观察到的比赛和转播样式。

## 读取性能

### 离线读取

在同一台 Windows 电脑上，用独立进程离线测量各版的读取代码。旧版采用与 1.3.1 相同的源码。测量时 FM27 正在运行。每组测三轮，下表列出中位数。

三组来自实际图库，选取范围和去重结果不同，图片数量也不同。索引耗时从打开图包计到首次命中，内存为建立索引并回收临时对象后进程工作集的增量。这两列不能用来比较相同规模下的解析速度或推算游戏启动提速。

| 版本与包数 | 样本库规模 | 建立索引 | 工作集增量 | 随机读取 1 张 | 批量读取 16 张 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1.3.1 四文件包 | 约 30.2 万张 | 1,080.25 ms | 187.08 MiB | 0.1770 ms | 3.1480 ms |
| 2.0 单个 BIN | 约 13.6 万张 | 233.22 ms | 80.86 MiB | 0.1899 ms | 3.3426 ms |
| 2.0 三个 BIN | 约 20.4 万张 | 340.68 ms | 116.41 MiB | 0.1839 ms | 3.4061 ms |

读取测试使用相同的 512 张图片，文件缓存已预热。计时包含查找、核对原件属性、读帧和 Zstd 解压，2.0 还包含逐帧 CRC-32C 校验。两组 2.0 样本的单张和批量读取耗时均略高于 1.3.1。测试不含 Unity 纹理上传与画面渲染，不能据此判断游戏帧率。

### FM27 内的纹理请求

FM27 `27.2.1.2536568` 的实机对照使用已安装的 **1.3.0** 插件。每组按相同顺序请求 192 个游戏资源键，预热一轮后计三轮，共 576 次。计时从 Unity 主线程调用 `Addressables.ProvideResource<Texture2D>` 开始，到成功取得纹理为止。每四次合计为连续四个请求的耗时之和。计时不含资源定位、测试工具的来源核查和句柄释放。P95 表示 95% 的样本耗时不超过该值。

| 测量组 | 单次中位数 | 单次 P95 | 超过 1 ms 的次数 | 每四次合计中位数 | 每四次合计 P95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1.3.0 四文件包 | 0.1944 ms | 0.4143 ms | 1 | 0.8062 ms | 1.3055 ms |
| 2.0 三个 BIN，首次测量 | 0.2611 ms | 0.7208 ms | 13 | 1.1078 ms | 2.6414 ms |
| 2.0 同进程复测 | 0.1974 ms | 0.4571 ms | 0 | 0.81675 ms | 1.3423 ms |

2.0 首测延迟较高，复测时中位数接近旧版。两次之间另做了 586 次加载核对，并启用了一个含 8 个资源键的测试目录。每个版本只启动一次游戏，未同步记录系统负载，无法据此确定波动原因。这些数字只反映纹理请求耗时，无法推算整场比赛帧率。

## 统一纹理 API

第三方 BepInEx 插件引用 `FMTextureOptimizer.dll` 和游戏的 Unity 互操作程序集，在 FM 扫描图包后使用 `FMTextureOptimizer` 命名空间下的 [TextureApi](TextureApi.cs)。查询条件见 [TextureQuery](TextureCatalog.cs)。

| 要找的资源 | 查询条件 |
| --- | --- |
| 转换根目录下的相对路径 | `TextureQuery.ByPath("pictures/Logos/club.png")` |
| FM 资源键 | `TextureQuery.ByKey(gameKey)` |
| 球员或随机人头像 | `TextureQuery.Player(uid)`、`TextureQuery.Newgen(uid)`。随机人传 `r-` 后的数字 |
| 球员或随机人预览图 | `TextureQuery.PlayerIcon(uid)`、`TextureQuery.NewgenIcon(uid)`。只查 XML 中的 `person/<编号>/icon`，与 `portrait` 分开 |
| 俱乐部队徽 | `TextureQuery.Club(uid)` |
| 赛事标志、奖杯 | `TextureQuery.Competition(uid)`、`TextureQuery.Trophy(uid)` |
| 球衣 | `TextureQuery.Kit(uid, "home")`。3D 门将客场用 `TextureQuery.Kit(uid, "gk_away", threeDimensional: true)` |

`TextureApi.Exists(query)` 查询索引中是否有候选。`TryGet(query, out var info)` 返回当前优先级最高的记录。`Candidates(query)` 从高到低枚举候选。这些方法可在后台调用，不读取原图或纹理帧。多层图包查询先查目录较深的一层，同深度按根路径的序号顺序查找。

`TextureInfo` 提供 `BinPath`、`RelativePath`、`Width`、`Height`、`MipCount`、`GameKey` 和 XML 原始目标 `Target`。按路径查询时没有指定键和映射，后两项为空。实际读取可能因损坏或原图变化改用其他候选，以加载返回的记录为准。

下面的例子在 Unity 主线程同步读取队徽。回调只在租约有效期间访问纹理。

```csharp
using System;
using FMTextureOptimizer;
using UnityEngine;

static bool ReadCrest(long clubUid, Action<Texture2D, TextureInfo> read)
{
    if (!TextureApi.TryBorrow(TextureQuery.Club(clubUid), out var lease))
        return false;
    using (lease)
        read(lease.Texture, lease.Info);
    return true;
}
```

- `TryBorrow` 借用只读的共享纹理。如果控件持续显示这张图，需保留 `TextureLease`，直到解除绑定再 `Dispose()`。最后一份租约归还时会销毁纹理。调用方不要修改或销毁共享对象。
- `TryLoadOwned(query, out var texture, out var info)` 返回独立的 `Texture2D`，交给需要自行缓存、修改或销毁纹理的接收方。由一个所有者负责最终销毁。`TryLoadOwned(candidate, out var texture)` 只尝试指定的 `TextureInfo`，失败时不改用其他候选。
- `TryGetSource(texture, out var info)` 反查存活纹理的来源，不延长其生命周期。涉及 Unity 对象的 `Try` 方法在非主线程返回 `false`。租约必须在主线程释放。查询或加载失败时由调用方执行原有的备用逻辑。

## 单文件 BIN 格式

2.1 转换器使用格式版本 3，2.0 转换器使用格式版本 2。两者使用 64 位偏移，支持超过 4 GiB 的文件，所有整数用小端序。2.1 转换器可读取两版，合并、拆分或追加后写出的 BIN 都是版本 3。具体读写规则见 [BinIndex.cs](../shared/BinIndex.cs)、[BinFile.cs](../shared/BinFile.cs) 和 [BinWriter.cs](../shared/BinWriter.cs)。

| 顺序 | 内容 |
| --- | --- |
| 56 字节文件头 | `FMTOBIN\0`、格式版本和标记（版本 3 为 `MIXD`，版本 2 为 `BC3Z`）、索引偏移与长度、四张表的记录数、索引和文件头的 CRC-32C |
| 纹理数据 | 每份纹理独立压缩，含完整 mip 链。多个图片条目可引用同一帧 |
| 二进制索引 | 依次是帧、图片、配置和映射表。记录尺寸、偏移、压缩长度、mip 级数、逐帧校验值、相对路径、原件属性、可选的原图摘要、XML 目标和资源类型、编号及款式 |

版本 2 的帧表每条 25 字节，固定使用 BC3 + Zstd。版本 3 在每条记录的 mip 级数之后增加 1 字节，记录 [FrameCodec](../shared/BinModel.cs)。插件打开图包时读取文件头和索引，按需读取、校验和解码指定帧。

| 值 | 编码 | [解码方式](../shared/FrameDecoder.cs) | Unity 纹理 |
| --- | --- | --- | --- |
| 0 | `Bc3Zstd` | Zstd 解压 | DXT5 |
| 1 | `Bc1Zstd` | Zstd 解压后还原重排的颜色分量和索引 | DXT1 |
| 2 | `Bc1Crunch` | Crunch 转码 | DXT1 |
| 3 | `Bc3Crunch` | Crunch 转码 | DXT5 |

插件按帧选用 DXT1 或 DXT5，将完整 mip 链写入 Unity 纹理内存，无需临时 PNG。转换器校验时逐帧解码并核对完整 mip 链长度。

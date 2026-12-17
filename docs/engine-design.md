# 引擎分层与镜像写入器设计（自研引擎契约）

> 本文回答“是否该自研并嵌入一个全格式压缩/解压引擎，以解决镜像降级问题”。
> 结论先行：**换/自研压缩引擎不能解决镜像原地改；必须自研的是“镜像写入器 + 镜像文件系统解析器”**，压缩算法用成熟库。

## 1. 为什么“自研全格式引擎”解决不了降级

实测随包 7-Zip 26.06 `7z i`，镜像相关 handler 的读写标志（C=创建、W=写、E=加密）：

```
0  ......................  Iso      iso img       offset=32769 CD001
0  ....M.................  Udf      udf iso img   offset=32768 00BEA01 / 01CD001
0  ....M.................  HFS      hfs hfsx      offset=1024  H+00 04 / HX00 05
0  ....M.................  SquashFS squashfs      hsqs/sqsh/shsq/qshs
0  .....G..B.............  Dmg      dmg           koly
0  .....G.................  VHD      vhd           conectix
0  ......................  VHDX     vhdx avhdx    vhdxfile
0  ......................  QCOW/QCOW2/VDI/VMDK/NTFS/Ext/FAT   只有读
0 C.SN.......LH..c.a.m+..  Wim      wim swm esd   MSWIM   ← 唯一写标志，但语义是卷映像
```

- 这些格式**没有写标志不是实现偷懒**，而是格式规范里就没有“原地改”的语义；
- ISO9660/UDF 的写入只有一种形态：**按目录树重新编译一张盘**（PVD/SVD/路径表/目录记录/引导目录全重建）；
- RAR 同样不可写（编码器专有，libarchive/unrar 均只读）；
- 因此“找一个能写 ISO 的第三方引擎”这条路在开源世界不存在。

**可写性真相**：能“原地改”的容器只有 zip/7z/tar；能“写”但只能整包生成的还有 wim；镜像全部只能“重新生成”。

## 2. 分层契约

```
L4 应用层   挂载 / overlay / journal / 导出 / 校验回滚         （现有代码，零改动）
L3 镜像服务 ImageWriter(IsoWriter/UdfWriter) + IntegrityChecker （自研，必须）
L2 编解码   IArchiveProvider：7z / SharpCompress / Native / ImageFs（插件化）
L1 块设备   BlockStream：RawFile / Vhd / Vhdx / Udif / Qcow    （自研，扇区随机读）
```

### 2.1 L1 `BlockStream`（扇区设备）

```csharp
public abstract class BlockStream : IDisposable
{
    public abstract long Length { get; }
    public abstract int SectorSize { get; }          // ISO/UDF=2048；磁盘镜像=512
    public virtual bool CanWrite => false;           // 本期一律 false
    public abstract int Read(long offset, Span<byte> buffer);
}

// 实现
public sealed class RawFileDevice : BlockStream { }   // 直接包 FileStream（FileShare.ReadWrite）
public sealed class VhdDevice     : BlockStream { }   // 解析 conectix + BAT，稀疏读
public sealed class VhdxDevice    : BlockStream { }   // 区域表 + BAT + 日志重放
public sealed class UdifDevice    : BlockStream { }   // koly 块表 + ADC/zlib/bzip2 解块
public sealed class Qcow2Device   : BlockStream { }   // L1/L2 表
```

要点：把“镜像”从“压缩包”降维成“块设备”，上层所有适配器就只需按扇区读，**免除 7z 的 `G` 预处理（先整盘转 RAW）**，节省一次全量 IO 与临时空间。

### 2.2 L2 `IArchiveProvider`（编解码）

```csharp
public interface IArchiveProvider
{
    string Name { get; }
    IReadOnlyCollection<string> Extensions { get; }
    int Priority { get; }                            // 数字小优先，用于兜底排序
    bool CanHandle(string path, byte[] headSample);   // 扩展名 + 魔数
    Task<List<ArchiveEntry>> ListAsync(string path, ProviderContext ctx, CancellationToken ct);
    Task ExtractEntryAsync(string path, string insidePath, string outFile, ProviderContext ctx, CancellationToken ct);
    bool SupportsWrite { get; }
    Task WriteAsync(string path, WriteRequest req, ProviderContext ctx, CancellationToken ct);
}
```

实现与定位：

| Provider | 依赖 | 承担 | 不承担 |
|---|---|---|---|
| `SevenZipProvider` | 随包 7z.exe | 全格式读兜底；zip/7z/tar 写 | 镜像写入 |
| `SharpCompressProvider` | SharpCompress 0.48 | 纯托管回退、无外部进程 | 私有格式 |
| `NativeProvider` | LibArchive / zstd / libdeflate | 高压缩比流格式、zstd | 镜像语义 |
| `ImageFsProvider` | 自研 | ISO/UDF/HFS/SquashFS 结构解析 | 压缩算法 |

**铁律**：Provider 只做“字节 → 条目 / 条目 → 字节”，**绝不感知镜像语义**（引导、卷标、双 FS 层）。

### 2.3 L3 `IImageWriter`（镜像写入器，核心自研）

```csharp
public interface IImageWriter
{
    ImageContainerKind Kind { get; }                 // Iso9660 / Udf / ...
    bool CanWrite(ImageWriteCapabilities req);        // 判断本次改动是否在能力范围内
    Task<WriteReport> WriteAsync(ImageWriteRequest req, CancellationToken ct);
}

public sealed class ImageWriteRequest
{
    public string SourceImage;        // 原镜像（只读）
    public string TargetImage;        // 产物，默认 "<原名>-已改动.iso"
    public IReadOnlyList<ArchiveEntry> FinalTree;   // 原索引 + overlay + whiteouts 合并结果
    public ImageProfile Profile;      // 从源镜像解析出的盘参数
}

public sealed class ImageProfile
{
    public int IsoLevel;              // 1/2/3
    public bool HasJoliet, HasRockRidge, HasUdf, UdfBridge;
    public string VolumeIdentifier;   // 必须沿用原盘
    public string SystemIdentifier;
    public List<BootEntry> ElTorito;  // 引导映像路径、load-size、no-emul、UEFI alt-boot
    public int SectorSize;            // 2048
}
```

`IsoWriter` 内部流程：

1. **解析源盘** → `ImageProfile`（PVD/SVD 字段、路径表布局、目录记录链、El Torito 目录）；
2. **布局规划**（layout pass）：先算目录树所需扇区数（目录记录不得跨扇区），再算文件 extent 分配，最后算路径表大小；
3. **写出**（emit pass）：System Area → PVD → SVD(Joliet) → 路径表 → 目录记录 → 文件数据 → El Torito 引导目录；
4. **落盘策略**：写 `TargetImage.tmp` → `fsync` → `File.Move` 原子改名，原镜像字节不变。

`CanWrite` 的能力声明（必须显式，不做“尽力而为”）：

| 能力 | 方案 A（编译器模型） | 方案 B（扇区 patch） |
|---|---|---|
| 替换/删除已有文件 | 是 | 是 |
| 新增文件（同目录少量） | 是 | 受限（需目录扇区扩容 + 父目录同步） |
| 新增/删除目录、深层树重构 | 是 | 否 |
| 保持 El Torito 引导 | 是 | 是（引导映像被改动时需重算） |
| 保持 Volume ID / System ID | 是 | 是 |
| 保持 UDF 多会话 | 是（P1） | 否 |
| 保持原盘扇区布局 | 否 | 是 |

### 2.4 `IntegrityChecker`（三道闸门，缺一不可）

```csharp
public sealed class IntegrityReport
{
    public bool StructuralOk;         // PVD/SVD 链完整、路径表自洽、目录记录 len_dr 链闭合
    public bool EngineOk;             // 7z t 通过
    public bool IndexMatch;           // 条目数/总大小/目录数 与预期一致
    public bool BootMatch;            // El Torito 条目与原盘一致（无引导需求时跳过）
    public bool VolumeMatch;          // Volume Identifier / System Identifier 一致
    public List<string> Diffs;        // 差异明细，用于失败提示
}
```

执行顺序：写副本 → `StructuralOk`（自研结构校验）→ `EngineOk`（`7z t`）→ `IndexMatch`（自研适配器重索引 + 比对）→ `BootMatch` / `VolumeMatch` → 全通过才 `File.Move` 生效，失败则删副本并保留 overlay。

## 3. 与现有代码的接缝

| 现有位置 | 改动 |
|---|---|
| `ArchiveFormats.CanUpdateInPlace` | 镜像分支恒 false（保持现状语义，明确注释缘由） |
| `ArchiveFormats.Detect` | 保留；新增 `ImageSignatureProbe` 做格式收敛 |
| `ArchiveIndex.Build` | 增加 `ImageFsProvider` 分支 |
| `ArchiveFormatKind` | 只加一个 `Image` 成员，细分交给 `ImageContainerKind`（避免枚举爆炸） |
| `FlushCoordinator.SuggestedExportExtension` | 镜像返回 `.iso` |
| `FlushCoordinator.ExportAsync` | 增加 `IImageWriter` 分支，`.7z/.zip` 分支不动 |
| `SevenZipEngine` | 不改，作为 `SevenZipProvider` 的实现底层 |
| `_probe/mount-smoke` | 新增 `[12.6]` 镜像识别与 ISO 保真导出用例段 |

## 4. 工作量与优先级

| 优先级 | 交付物 | 规模估计 | 验收 |
|---|---|---|---|
| P0 | `ImageSignatureProbe` + `ImageFsProvider`(ISO 读) + `ImageProfile` 解析 | 1.5k 行 / 3~4 天 | 与 `7z l` 条目数、总大小一致；El Torito 标记正确 |
| P0 | `IsoWriter`（方案 A）+ `IntegrityChecker` | 2k 行 / 5~7 天 | 产物可 `Mount-DiskImage`，`bootmgr` 可读，Volume ID 一致 |
| P1 | `UdfWriter`（含 Bridge 双写）+ UDF 多会话 | 3~4k 行 / 10~15 天 | Windows 安装盘修改后仍可引导 |
| P1 | `VhdDevice` / `UdifDevice` | 1k 行 / 3~4 天 | VHD/DMG 挂载为盘，只读 |
| P2 | `IsoWriter` 方案 B（扇区 patch） | 1k 行 / 3~4 天 | 单文件替换/删除后仍可引导 |
| P2 | 私有格式读：`isz`（有公开结构）/ `daa`（需逆向） | 视逆向进度 | 能列出条目并提取 |
| P3 | `HfsAdapter` / `SquashFsAdapter` | 各 1.5k 行 | macOS 光盘、LiveCD 列表正确 |

## 5. 明确不做的事

1. **不重写 deflate/lzma/zstd/brotli**——用 LibArchive / zstd / libdeflate；
2. **不追求 ISO 原地改写**——断电即半写盘，工程上不如“编译新盘 + 原子替换”；
3. **不接受“名字 .iso、内容 7z”的假包**——`CanCreate` 的显式拒绝保持不变；
4. **不对 WIM 做目录树级写入**——它是卷映像，只能整卷导入导出；
5. **不承诺 100% 保真**：HFS+ 硬链接、SquashFS 设备节点、RR 符号链接转到 ISO 时必然降级，UI 必须显式告知而不是静默扁平化。

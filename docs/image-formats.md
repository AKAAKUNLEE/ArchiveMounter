# 镜像文件统一处理方案

> 适用范围：ArchiveMounter 的“镜像类”容器（光盘镜像、磁盘镜像、分区镜像、虚拟磁盘）。
> 目标：**不降级 ISO**——ISO 必须保持 ISO 身份、保持可引导、可被系统直接装载；同时用同一套 VFS / overlay / 回写管线兼容各类镜像软件产出的私有格式。
> 本文所有格式能力判断均以随包 7-Zip 26.06 的 `7z i` 实测输出与本地冒烟结果为准，不写“理论上支持”。

## 0. 实测基线（决定方案边界）

`tools\7zip\7z.exe i` 中与镜像相关的 handler 读写标志（第 2 列 R=读、W=写、C=创建、E=加密）：

| Handler | 扩展名 | 7z 能力 | 结论 |
|---|---|---|---|
| `Iso` | `iso img` | 仅读（offset=32769 `CD001`） | 可挂载、不可原地写 |
| `Udf` | `udf iso img` | 仅读（offset=32768 `00BEA01`/`01CD001`） | 可挂载、不可原地写 |
| `HFS` | `hfs hfsx` | 仅读（offset=1024） | 可挂载、不可原地写 |
| `Dmg` | `dmg` | 仅读，且 **G（需自解压/预处理）** | 需先转 UDIF→RAW |
| `WIM` | `wim swm esd ppkg` | 读写但 **C/S/N/L/H/c/a/m+** 一堆开关，无 x86/x64 语义 | 可提取/新建，**不能**当作“原地改镜像”用 |
| `VHD` / `VHDX` | `vhd` / `vhdx avhdx` | 仅读（`G`=需预处理） | 需先转 RAW 或走扇区层 |
| `SquashFS` | `squashfs` | 仅读 | 可挂载、不可原地写 |
| `Rar` / `Rar5` | `rar r00` | 仅读 | 压缩包，非镜像，但走同一“只读容器”路径 |

关键结论：**7-Zip 没有任何镜像写入器**（`a -tiso` / `a -tudf` 报“尚未实现”，自研 UDF 写入器产物 7z 读不出，已废弃）。因此“不降级 ISO”不能靠“换一种能写的镜像格式”，只能靠**“镜像身份保持 + 改动旁路存储 + 导出时按原格式重组”**。这与现有 `FlushCoordinator` 的只读容器降级路径方向一致，但产物必须仍是 ISO，而不是 `.7z`。

## 1. 支持矩阵

分三层：**L1 一等公民**（按原生语义统一处理）、**L2 需转换**（落地为 RAW 后等价处理）、**L3 仅识别**（只给信息，不做写入承诺）。

### L1 原生镜像（直接映射到 VFS）

| 格式 | 典型来源 | 文件系统层 | 大小写/编码 | 硬链接·符号链接 | 原地写 |
|---|---|---|---|---|---|
| ISO 9660 | 通用、UltraISO、PowerISO、AnyBurn | ISO9660（Level 1/2/3，可含 Rock Ridge / Joliet） | Joliet=UCS-2；RR=POSIX 字节 | 无硬链接；RR 有符号链接 | 否 |
| ISO 9660 + El Torito | 系统安装盘、PE | ISO9660 + 引导目录 | 同上 | 无 | 否 |
| UDF 1.02/2.01/2.60 | DVD/BD、Windows 安装盘、Mac 光盘 | UDF（可多会话、可 >4 GB 单文件） | Unicode（OSTA Compressed Unicode） | 无 | 否 |
| UDF Bridge（ISO+UDF 双描述符） | 商业光盘 | 两层并存 | 两层各自编码 | 无 | 否 |
| HFS / HFS+ / HFSX | macOS 光盘、`.toast` | HFS+ 卷 | UTF-16（HFS+） | **有**（HFS+ 硬链接、符号链接） | 否 |
| SquashFS 4.0 | Linux LiveCD、OpenWrt | SquashFS | UTF-8 | **有**（硬链接、符号链接、设备节点） | 否 |

### L2 需转换的镜像（`.dmg` / `.vhd` / `.vhdx` / `.img`）

| 格式 | 私有结构 | 转换目标 | 转换代价 |
|---|---|---|---|
| UDIF `.dmg` | 资源分支 + `koly` 尾部 + ADC/zlib/bzip2/LZFSE 块 | UDIF → RAW（或先 `7z x` 解出内部 `*.hfs`/`*.iso`） | 只写临时 RAW，加载慢但一次性 |
| VHD（固定/动态/差分） | `conectix` 头 + `dyn`/`diff` 尾部 + BAT | → RAW，或走“扇区层 VFS”（见 §5.3） | 动态盘需重建 BAT 映射 |
| VHDX | `vhdxfile` 头 + 区域表（BAT/元数据/日志） | → RAW | 元数据 + 日志重放 |
| `.img` 裸盘 | 无容器（可能是分区表镜像） | 按分区表切分后逐个映射 | 需 MBR/GPT 解析 |

### L3 仅识别（给元数据，不承诺写）

- `wim/swm/esd`（Windows 映像）：条目是“卷映像”而非目录树，写入语义完全不同的压缩块 + 资源表，仅提供浏览与单文件提取。
- `msi/msp/msm`、`cab`、`chm`、`rpm`、`cpio`、`deb`（ar 容器）：单文件容器或安装包，可挂载查看，导出走“只读容器”路径。
- 加密镜像（VeraCrypt/TrueCrypt `.hc`、`.tc`、BitLocker `.bde`）：识别头部与加密标记，只提示不可处理，绝不进入写入流程。

## 2. 格式识别：三级判定

仅看扩展名不可靠（UltraISO 默认写 `.iso`，PowerISO 可写 `.daa`，AnyBurn 可写 `.isz`；而 `.img` 在不同工具里可能是 RAW、VHD 或 DMG 改名）。因此识别分三级，逐级收敛：

### 2.1 一级：扩展名候选集（快，零 IO）

```
.iso .img .udf .toast .cdr .dmg .sparseimage .sparsebundle
.vhd .vhdx .avhdx .vdi .vmdk .qcow .qcow2 .qed
.daa .isz .uif .b5i .b6i .nrg .mdf .mds .ccd .cue .bin .cif
.wim .swm .esd .ppkg .squashfs .sfs
```

扩展名只做“候选”，且必须记录“该扩展名可能对应多种真实格式”。

### 2.2 二级：魔数 + 偏移签名（决定性）

镜像的魔数往往不在文件头，必须按固定偏移读扇区：

| 格式 | 判据（偏移: 字节） | 判别要点 |
|---|---|---|
| ISO9660 | `0x8001`（32769）: `43 44 30 30 31`（"CD001"） | 候选 PRD；另在 `0x8000` 处读主卷描述符类型 1 |
| UDF | `0x8000`（32768）: `00 BE A0 01` 或 `01 CD 00 01` | 出现在 `0x8000/0x8800/…/N×0x800`，需扫描 VRS 序列 |
| El Torito | `0x8001`+ 卷描述符链中 type=0（Boot Record），ID 为 `EL TORITO SPECIFICATION` | 决定“可引导”标志 |
| GPT | `0x200`：`EFI PART` | 同时校验 `0x1FE`= `55 AA` 的 MBR |
| MBR | `0x1FE`：`55 AA` + 分区表非全零 | 与 GPT 共存时以 G 为准 |
| HFS+ | `0x400`（1024）：`48 2B`（"H+"）/ `48 58`（"HX"） | 卷头；`.toast`/`.cdr` 常见 |
| HFS | `0x400`：主卷首字节 + `BD`（Master Directory Block） | 老 Mac 光盘 |
| SquashFS | `0x00`：`hsqs` / `sqsh` / `shsq` / `qshs`（大小端变体） | Linux LiveCD 内层 |
| UDIF `.dmg` | `0x00` 不固定；尾部 512 字节内 `koly`（`6B 6F 6C 79`）+ 读 `koly` 结构取 `dataForkOffset` | **必须查尾部**，不能只查头 |
| VHD | 尾部 512 字节：`conectix`（`63 6F 6E 65 63 74 69 78`） | 固定/动态/差分靠 `dyn` 后缀与 head 里 `DataOffset` |
| VHDX | `0x00`：`vhdxfile`（`76 68 64 78 66 69 6C 65`） | 头部直接可判 |
| VDI | `0x40`：`7F 10 DA BE`（VirtualBox 魔数） | 需读 0x40 偏移 |
| VMDK | `0x00`：`KDMV`（sparse）或文本描述符 `# Disk DescriptorFile` | 两种形态（单文件 sparse / 描述符+flat） |
| QCOW2 | `0x00`：`51 46 49 FB`（"QFI\xFB"） | 版本在 `0x04` |
| Daemon Tools | `.mds`（文本/二进制引导）+ `.mdf`；`.mdf` 内 `MEDIA DESCRIPTOR` | 依赖 `.mds` 配对，配对丢失只能按 `0x00` 的 `MEDIA` 判定 |
| Alcohol 120% | `.mdf`/`.ccd`/`.cue` 组合 | `.ccd` 为文本索引 |
| CloneCD | `.ccd`（文本）+ `.img`（**不是 ISO**） | `.img` 需按 `.ccd` 的轨道表解释 |
| Nero | `.nrg`：`0x00` `4E 45 52 35`（"NER5"）/ `4E 45 52 4F`（"NERO"） | NER5 有 64 位偏移 |
| BlindWrite | `.b5i/.b6i`：`0x00` `42 35 54`（"B5T"）等；`.b5t` 为轨表 | 轨表 + 数据文件 |
| MagicISO | `.uif`：`0x00` `4D 53 57 49 4D`（"MSWIM" 是 WIM，UIF 为 `UIF\0` 变体，需实读确认） | 判定失败时降级到“未知镜像” |
| PowerISO | `.daa`：`0x00` `44 41 41`（"DAA"） | 分块 + 压缩 |
| UltraISO | `.isz`：`0x00` `49 73 5A 21`（"IsZ!"） | 压缩 ISO |
| CUE/BIN | `.cue` 文本 `FILE "x.bin" BINARY` + `.bin` 轨 | 多轨/音轨需按轨表 |
| WIM | `0x00`：`4D 53 57 49 4D`（"MSWIM\0\0\0"） | swm/esd 同族 |

实现要点（落到现有代码）：

```csharp
// ArchiveMounter.Core/Archive/ImageSignatureProbe.cs（新增）
public enum ImageContainerKind { RawIso, Udf, Hfs, SquashFs, Udif, Vhd, Vhdx, Vdi, Vmdk, Qcow2, UnknownImage }

public sealed class ImageProbeResult
{
    public ImageContainerKind Kind;
    public FileSystemLayer Layers;     // 见 §3
    public bool Bootable;              // El Torito / UEFI 引导目录
    public bool HasIso9660, HasUdf, HasHfs;
    public long PayloadOffset;         // 内层镜像起始（DMG/VHD 转 RAW 后）
    public string Evidence;            // "0x8001 CD001" 之类，用于 UI 与日志
}

// 只读少量扇区：8 KB 头 + 尾部 1 KB + 关键偏移，不做全文件扫描
public static ImageProbeResult Probe(string path, CancellationToken ct);
```

- 头部/尾部只读 `FileShare.ReadWrite`，缓冲 64 KB，避免拖慢大文件首屏。
- `Probe` 结果缓存到 `ArchiveSnapshot`，避免挂载、回写、导出各自重复探测。
- 魔数命中失败但扩展名在候选集内 → 标记 `UnknownImage`，**不**猜格式、**不**进写入流程。

### 2.3 三级：引擎交叉校验（最终裁决）

魔数只说明“容器形态”，不保证“引擎能列出条目”。因此挂载前必须做一次轻量 `7z l -slt`（现有 `SevenZipEngine.ListWithResultAsync`）做交叉校验：

1. 魔数判为 ISO/UDF/HFS/SquashFS → 用 `7z l` 列条目，成功即采用该 handler；
2. 魔数判为 UDIF/VHD/VHDX → 不进 `7z l`，先转换（§2.4）；
3. 魔数未命中但 `7z l` 成功 → 以 7z 的 handler 名（`7z l -slt` 的 `Type = ` 字段）作为真实格式回填；
4. 两者都失败 → 要求密码 / 损坏 / 非镜像，用 `ArchiveHeaderProbe.LooksEncrypted` 区分，给出准确提示（现有能力）。

### 2.4 需要转换的格式

转换只为“让 7z 能按标准层读出条目”，不产生第二份正式产物：

```
.dmg  → 7z x 解出内部 *.hfs / *.iso / *.img（单文件）→ 递归 Probe
.vhd/.vhdx → 解析 BAT 生成 RAW（稀疏，按需读）或映射为扇区层
.daa/.isz/.uif/.nrg/.b5i/.ccd+img → 无开源写入器，仅识别；读取交给 7z/SharpCompress 现有回退
```

转换产物一律落在 `data\sessions\<指纹>\work\`，随会话清理；**原镜像永远只读**，转换不写回。

## 3. 统一处理模型：三层抽象

```
+--------------------------------------------------+
|  L3 会话与业务: 挂载 / overlay / journal / 回写 / 导出  |  ← 不感知镜像格式
+--------------------------------------------------+
|  L2 镜像适配器 ImageAdapter                        |  ← 唯一感知格式语义的地方
|     IsoAdapter / UdfAdapter / HfsAdapter / ...     |
+--------------------------------------------------+
|  L1 扇区块设备 BlockStream                         |  ← 统一按 2048/512 字节扇区读
|     RawFileDevice / VhdDevice / VhdxDevice / UdifDevice |
+--------------------------------------------------+
```

**核心思想：镜像不当作“压缩包”，而当作“块设备 + 文件系统解析器”。** 这样 ISO/UDF/HFS/SquashFS/RAW 全部收敛到同一组接口，上层 VFS（`ArchiveSnapshot`、`DokanArchiveOperations`）零改动即可复用。

### 3.1 L1：`BlockStream`（扇区层）

```csharp
public abstract class BlockStream : IDisposable
{
    public abstract long Length { get; }          // 字节
    public abstract int SectorSize { get; }        // ISO/UDF=2048，磁盘镜像=512
    public abstract int Read(long offset, Span<byte> buffer);
}
```

- `RawFileDevice`：直接包 `FileStream`，`FileShare.ReadWrite`。
- `VhdDevice` / `VhdxDevice`：解析 BAT，把稀疏读取翻译为真实文件偏移；差分盘遇到父盘缺失直接报“父链断裂”。
- `UdifDevice`：按 `koly` 的块表解块（ADC/zlib/bzip2），支持随机读靠块索引。

好处：**所有镜像共享同一份“按扇区读”的实现**，也为将来“扇区级 overlay”留出接口；但**本期不改写块设备**，写入仍走文件层 overlay（见 §5）。

### 3.2 L2：`ImageAdapter`（文件系统层）

```csharp
public interface IImageAdapter
{
    ImageContainerKind Kind { get; }
    IReadOnlyList<string> Capabilities { get; }   // 如 "joliet", "rockridge", "eltorito", "udf-2.60"
    IReadOnlyList<ArchiveEntry> Index(BlockStream dev, IProgress<int> progress);
    Stream OpenEntry(ArchiveEntry e);             // 惰性解码
}
```

实现优先级（与投入产出比挂钩）：

| 阶段 | 适配器 | 依赖 | 说明 |
|---|---|---|---|
| P0 | `IsoAdapter`（含 Joliet / Rock Ridge / El Torito 标记） | 自研解析，只读结构 | 不降级 ISO 的基础；先覆盖“列目录 + 读文件” |
| P0 | `SevenZipDelegatingAdapter` | `7z l -slt` + `7z x -so` | 兜底：任何 7z 能读的镜像都能挂载 |
| P1 | `UdfAdapter` | 自研解析（VDS/FSD/ICB） | Windows 安装盘、BD 镜像主力 |
| P2 | `HfsAdapter` | 自研解析（卷头/B树） | macOS 光盘；硬链接/符号链接需保真 |
| P2 | `SquashFsAdapter` | 自研解析（超级块/元数据块） | Linux LiveCD |
| P3 | `DmgAdapter`、`VhdDevice` | 块设备层 | 转换/扇区映射 |

> **强制约束**：任何适配器都必须是“只读”的；写入一律由上层 overlay 承担。这样“新增一个格式”不会引入新的写入风险面。

### 3.3 L3：会话层（现有代码，几乎不需要改）

`ArchiveIndex` 负责“7z 结果 → ArchiveEntry 列表”，改为“适配器结果 → ArchiveEntry 列表”即可，字段（`InsidePath`、`IsDirectory`、`Size`、`Attributes`、`MTime`）语义保持不变。`ArchiveSnapshot` 增加两个字段：

```csharp
public ImageProbeResult Image { get; set; }   // 镜像真实格式、层、可引导、证据
public string ContainerBadge { get; set; }    // "ISO(UDF)" / "DMG→HFS+" / "VHD(RAW)"
```

UI 侧文案从“ISO · 只读容器”改为“ISO9660+UDF · 可引导 · 只读容器”，让用户一眼知道**哪些能力被保留**。

## 4. 不降级 ISO：镜像身份保持

“不降级”分四件事，缺一不可：

1. **身份不丢**：ISO 挂载后仍显示为 ISO，导出产物仍是 `.iso`，不出现“名字 .iso、内容 7z”的假包（现有 `CanCreate` 的显式拒绝已保证这一点）。
2. **可引导不丢**：导出时必须重建 El Torito 引导目录，指向引导镜像文件（`boot.catalog` + 引导映像），并保留 `-boot-load-size`、`-no-emul-boot`、`-b` 参数语义。
3. **层不丢**：ISO/Bridge 盘必须同时写 ISO9660 与 Joliet（必要时加 Rock Ridge），不能只写一层。
4. **元数据不丢**：文件 `MTime`、目录层级、大小写、`;1` 版本后缀策略（ISO9660 必须带 `;1`，Joliet 不带）保持原盘约定。

### 4.1 导出管线（替代“降级为 .7z”）

```
overlay 改动 + 读出的原索引
        │
        ├─ 方案 A（推荐，成本低）：读-out 重建
        │    1. 用 IsoAdapter 把原盘索引与新改动合并为“目标树”
        │    2. 调用 mkisofs/genisoimage 兼容工具生成新 .iso（带 -R -J -b 引导参数）
        │    3. 校验：7z t → 自研 IsoAdapter 重新索引 → 条目数/大小/引导项逐一比对
        │
        └─ 方案 B（零外部依赖）：扇区级 patch
             1. 复制原 .iso 为副本（不碰原文件）
             2. 在 2048 字节扇区粒度上“原地替换文件内容”（分配新扇区 + 改目录记录）
             3. 重算 PVD/SVD 的体积字段与路径表（Joliet 的 UCS-2 路径表必须重建）
             4. 校验同 A
```

- 方案 A 需要随包提供 `mkisofs` 兼容二进制（体积约 1–2 MB）。若不接受新增二进制，走方案 B，但方案 B 只能“增/删/替换单文件且不改变 ISO9660 Level 3 结构”，**不能**新增/删除目录树深度大改。
- 两者都必须保持原 ISO 的 `Volume Identifier`、`System Identifier` 等 PVD 字段，否则某些安装盘的引导校验（如 `bootmgr` 的卷标签校验）会失败。
- 导出产物默认 `<原名>-已改动.iso`，同目录；**绝不覆盖原镜像**。

### 4.2 El Torito 保真规则

| 情况 | 处理 |
|---|---|
| 原盘有引导目录，改动不涉及引导映像 | 复制原引导目录条目原样，重建目录时沿用原 `boot catalog` 偏移 |
| 改动替换了引导映像（如 `bootmgr`、`efi/boot/bootx64.efi`） | 必须重算引导目录的扇区数/校验字段 |
| 原盘 UEFI-only | 必须保留 `-eltorito-alt-boot -e <efi img> -no-emul-boot` 语义 |
| 原盘无引导 | 导出不得凭空添加引导项 |

### 4.3 已落地：镜像另存工作区（`Core\Mirror\MirrorStore.cs`）

在 `IsoWriter`（§4.1）落地之前，先用**旁路容器**消除“每次改动都要导出新包”的降级体验，且不产生任何原文件副作用：

| 环节 | 行为 |
|---|---|
| 目录布局 | `data\mirrors\<镜像基名>-<路径哈希10位>\v1.zip` + `mirror.tsv`（记录源路径、签名、视图名、是否只读视图） |
| 触发 | 挂载只读镜像时；已有视图且源镜像未变则直接复用（`IsStale` 用 大小+mtime 签名判定） |
| 大文件 | `≥ MirrorConvertThresholdMb`（默认 256）挂载即预转；`> MirrorConvertLimitMb`（默认 4096，0=不限）改生成只读视图，只写一个指针文件 |
| 回写目标 | `FlushCoordinator.Rehost(viewPath, imagePath)`：归档基础切到视图，之后全部是普通 `7z u` 增量；`CanWriteBack` 由视图格式（zip/7z）决定，镜像本身继续返回 false |
| 档位 | 每次重建产生 `v1`，旧档后移为 `v2/v3`，超出 `KeepGenerations`（默认 3）即淘汰 |
| 归零 | 卸载且改动已全部落地时 `Retire()` 删全部档位与 `mirror.tsv`，工作区目录一并移除 |
| 原文件 | **永不改名、永不覆盖**，因此不会出现 `.bak` 残留；RAR 等无可用视图的格式仍走“导出”兜底 |

已命名的踩坑（务必保留）：转换产物必须先改名为 `staging-*.*` 再调用 `ShiftGenerations`，否则 `v*.*` 的轮转模式会把临时文件 `v1.xxxxxx.tmp` 当成档位搬走，导致 `File.Move` 找不到源文件。

冒烟：`_probe\mount-smoke` 第 15 段（37 条断言）覆盖视图生成、原地写、档位轮转、过期判定、归零、只读视图与同名不同路径隔离；样本 ISO 由 `_probe\mount-smoke\IsoImages.cs` 按 ECMA-119 手工铺扇区生成（7-Zip 无 ISO 写入器，无法用 `a -tiso` 造样本）。

## 5. 回写与变更模型

### 5.1 规则（与现有实现一致，不改）

- 所有改动先落 overlay（`files` 实体 + `journal.tsv` + `whiteouts.tsv`）；
- 镜像类容器统一判定 `CanUpdateInPlace == false`；
- 卸载时进入**导出/重组**分支，而不是“降级为 .7z”；
- 失败时 overlay 原样保留，可重试或改导出目标。

### 5.2 格式能力矩阵（写入侧）

| 容器 | 原地写 | 重组导出（保原格式） | 保险措施 |
|---|---|---|---|
| ISO9660 / UDF | 否 | 是（方案 A/B） | 导出前后双索引比对 + `7z t` |
| HFS / SquashFS | 否 | 否（本期只有只读适配器） | 只允许“导出为 ISO/7z”，UI 明确告知 |
| DMG / VHD / VHDX | 否 | 否（需重打包器） | 仅只读挂载 + 单文件提取 |
| ZIP / 7z / TAR | 是（现有） | — | 备份 + 回滚不变 |

### 5.3 扇区级 overlay（可选，P3，默认关闭）

- 按 2048 字节扇区记录“脏扇区 → overlay 内容”，回写时按扇区落到副本；
- 只在“文件系统层无法表达”的场景启用（如补丁式修改引导扇区）；
- 默认关闭，因为扇区级写入一旦算错偏移就会静默破坏镜像；开启需显式开关 + 写后全量 `7z t`。

## 6. 兼容性边界与限制条件

### 6.1 硬限制（不可绕过）

1. **7-Zip 无镜像写入器**：ISO/UDF/HFS/SquashFS 均不能 `7z u`；任何“原地回写 ISO”的说法在现有引擎下都不成立。
2. **加密镜像不可处理**：VeraCrypt/BitLocker/加密 UDF 只能识别，不能读出条目，不能改。
3. **UDIF/VHD 差分链**：父盘缺失即无法读取；`.dmg` 的 `sparsebundle` 是目录形态（band 文件集合），不能当单文件处理。
4. **多会话光盘（Multisession/MultiExtent）**：ISO9660 多卷、UDF 多会话镜像的“后写入段”需合并读取，只读适配器必须支持按 VDS 链遍历，否则只能看到最后一段。
5. **符号链接/硬链接**：ISO9660+Rock Ridge 的符号链接、HFS+/SquashFS 的硬链接，必须映射为 Windows 侧的“链接属性”或明确提示“已扁平化”，不能静默丢失语义。
6. **权限位**：ISO 无 POSIX 权限（RR 有），SquashFS 有完整权限位；Dokan 侧需映射为只读属性 + 提示，不做伪权限。

### 6.2 软限制（可降级但需告知）

| 限制 | 表现 | 处理 |
|---|---|---|
| ISO9660 Level 1 文件名 8.3 | 长名只在 Joliet/RR 层存在 | UI 以 Joliet/RR 为准，导出时两层都写 |
| `;1` 版本后缀 | 同目录同名多版本 | 保留原样，不自动去重 |
| 单文件 > 4 GB | ISO9660 不支持，UDF 支持 | 超限时强制走 UDF 层 |
| 深路径 > 255（Joliet 限制 64 字符/段） | 超长名被截断 | 提示“名字被截断”，并记录原名 |
| WIM 多卷映像 | 无法表示为目录树 | 只提供“浏览 + 提取”，不支持挂载为盘 |
| `isz`/`daa`/`uif` 私有压缩 | 7z 无法列出 | 识别后提示“需要原工具”，不伪造能力 |

### 6.3 各格式互通边界

```
ISO9660 ←→ UDF       ：同一物理盘可共存（Bridge），导出时两层同写；不可互相转换而不丢引导
ISO9660 ←→ SquashFS  ：无语义对应（SquashFS 有权限/链接/设备节点，ISO 无）
HFS+    ←→ ISO9660   ：目录树可映射，硬链接/权限必须降级
DMG     →  HFS+/ISO  ：单向（解包），不可逆
VHD/VHDX→  RAW       ：单向，差分链需先合并
WIM     ←→ 任意       ：不可互通（按卷映像组织）
```

## 7. 实施计划

| 阶段 | 内容 | 验收 |
|---|---|---|
| P0 | `ImageSignatureProbe`（三级识别）+ `ArchiveSnapshot.Image` 字段 + UI 展示真实格式与能力 | `mount-smoke` 新增 20+ 断言：ISO/UDF/HFS/DMG/VHD 头部识别、扩展名不符回填、`;1` 与 Joliet 名正确 |
| P0 | `IsoAdapter` 只读（PVD/SVD/目录记录/路径表 + El Torito 标记） + `SevenZipDelegatingAdapter` 兜底 | 用真实 Windows 安装 ISO 挂载，条目数/总大小与 `7z l` 一致 |
| P1 | 导出方案 A（mkisofs 兼容），保 PVD 字段 + El Torito | 导出的 ISO 能被 `7z t` 通过、能被 `IsoAdapter` 重新索引、能被系统装载（`Mount-DiskImage`） |
| P1 | `UdfAdapter` | BD/Windows 安装盘挂载正常 |
| P2 | 导出方案 B（扇区级 patch，无外部依赖） | 单文件增/删/替换后 ISO 仍可引导 |
| P2 | `HfsAdapter` / `SquashFsAdapter` | macOS 光盘、Linux LiveCD 列表正确 |
| P3 | `VhdDevice` / `UdifDevice` | VHD 与 DMG 挂载为盘，只读 |

## 8. 验收清单

- [ ] 挂载 ISO 后卡片与详情显示 `ISO9660+UDF · 可引导`，不再显示“只读容器已降级”；
- [ ] 修改 ISO 内文件 → 卸载 → 导出 `<原名>-已改动.iso`，原镜像字节未变（SHA256 比对）；
- [ ] 导出的 ISO 可被 `Mount-DiskImage` 装载且 `bootmgr`/`initrd` 可读；
- [ ] 导出后 `7z t` 通过，自研索引与导出前“原索引 + 改动”条目数、总大小、引导项一致；
- [ ] 扩展名被改名的镜像（如 `.img` 实为 VHD）能被魔数纠正并正确挂载；
- [ ] 加密镜像、父链断裂的差分盘、`sparsebundle` 给出准确错误，且不产生任何写入。

## 9. 与现有代码的衔接（最小改动面）

| 现有位置 | 改动 |
|---|---|
| `ArchiveFormats.Detect` | 保留（扩展名快判）；新增 `DetectBySignature` 与 `ProbeImage` |
| `ArchiveFormatKind` | 增加 `Image`（细分由 `ImageProbeResult.Kind` 承载），避免枚举爆炸 |
| `ArchiveIndex.Build` | 增加适配器分支：`Image` → `IImageAdapter.Index` |
| `ArchiveSnapshot` | 增加 `Image`、`ContainerBadge`；`CanUpdateInPlace` 沿用现有判定 |
| `FlushCoordinator.SuggestedExportExtension` | 对 `Image` 返回 `.iso`（不再是 `.7z`），并走 `ExportAsImageAsync` |
| `FlushCoordinator.ExportAsync` | 增加镜像分支（方案 A/B）；`.7z`/`.zip` 分支保持原样 |
| `mount-smoke` | 新增 `[12.6] 镜像识别与 ISO 保真导出` 用例段 |

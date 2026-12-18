<div align="center">

<img src="src/ArchiveMounter.App/app.ico" width="96" height="96" alt="ArchiveMounter" />

# ArchiveMounter

**把压缩包当成磁盘用**

挂载 Zip / 7z / RAR / ISO 等归档为盘符，直接浏览、编辑、保存 —— 退出时增量回写原包，绿色便携、数据自包含。

[![CI](https://github.com/AKAAKUNLEE/ArchiveMounter/actions/workflows/ci.yml/badge.svg)](https://github.com/AKAAKUNLEE/ArchiveMounter/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/AKAAKUNLEE/ArchiveMounter?display_name=tag&sort=semver&color=2ea44f)](https://github.com/AKAAKUNLEE/ArchiveMounter/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4)](#环境要求)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-blue)](#许可)

</div>

---

## 目录

- [它解决什么问题](#它解决什么问题)
- [功能](#功能)
- [快速开始](#快速开始)
- [使用方式](#使用方式)
- [工作区布局](#工作区布局)
- [环境要求](#环境要求)
- [技术栈](#技术栈)
- [仓库结构](#仓库结构)
- [构建与测试](#构建与测试)
- [版本管理流程](#版本管理流程)
- [自动化规则](#自动化规则)
- [相关文档](#相关文档)
- [第三方组件](#第三方组件)
- [许可](#许可)

---

## 它解决什么问题

解压 → 改一个文件 → 重新压缩 → 覆盖原包，这套流程在大包上非常难熬：

| 传统做法 | ArchiveMounter |
|---|---|
| 解压整个包到临时目录（几十 GB 空间 + 长时间等待） | 直接挂载成盘符，按需展开，不占额外空间 |
| 改完要重新压缩整个包 | 只回写改动过的条目（`7z u` / `7z d` 增量） |
| 中途失败，原包可能已被破坏 | 改动先落 overlay，回写失败自动回滚 + 备份 |
| 工具装一堆、注册表留痕 | 单目录绿色便携，数据全在包内 `data\` |

## 功能

- **挂载** — Zip / 7z / RAR / TAR / GZ / BZ2 / XZ / ZST / CAB / ISO / WIM / 001 分卷等，7-Zip 引擎为主、[SharpCompress](https://github.com/adamhathcock/sharpcompress) 回退
- **可写挂载** — 修改 / 新建 / 删除先写入 overlay 层，卸载时增量回写到原包；回写前自动备份，校验失败自动回滚
- **镜像另存工作区（不降级）** — ISO/UDF/IMG/DMG/VHD 等只读镜像挂载时自动在 `data\mirrors\` 下生成**同名可写视图**（`install.iso` → `install-<哈希>\v1.zip`），之后的改动直接增量写进该容器，可反复改、不再每次“导出新包”；源镜像**永不改名、永不被覆盖**（不产生 `.bak` 副作用）
  - 档位轮转：每次重建视图产生新档，最多保留 3 档（`v1/v2/v3`），越界旧档自动淘汰
  - 自动归零：卸载后若改动已全部落地，工作区连同档位一起删除，不留镜像副本
  - 大文件策略：超过预转换阈值（默认 256 MB）在挂载时就预转，首写无需等待；超过转换上限（默认 4096 MB，0 = 不限）改为只读视图，不复制全量数据，改动仍走“导出新包”
  - 设置页可调档位数 / 容器格式（`.zip` / `.7z`）/ 阈值 / 上限，并可打开「镜像工作区」管理器查看占用与手动归零
- **只读格式降级** — RAR 等既无写入器又无法另存为容器的情况仍可挂载并记录改动，不原地改写原包；卸载时提示“导出新包”，原包保持不动
- **镜像格式方案** — ISO/UDF/HFS/DMG/VHD 等镜像的识别、统一处理与能力边界见 [docs/image-formats.md](docs/image-formats.md)
- **引擎分层与自研镜像写入器** — 分层契约、`IsoWriter`、完整性校验三道闸门见 [docs/engine-design.md](docs/engine-design.md)
- **惰性展开** — 按需把条目解到缓存（LRU，默认 512 MB 上限），打开大包也不爆内存
- **归档库** — 常用包集中登记，双击即挂载，自动分配空闲盘符
- **只读保护** — `--readonly` 或设置项一键只读挂载，适合光盘镜像、发布包
- **托盘驻留** — `--tray` 常驻托盘，支持开机自启，关闭主窗不退出挂载
- **便携化** — 所有数据落在 `data\`（可用 `AM_DATA_DIR` / `--data-dir=` 外置），整包拷到 U 盘即用

## 快速开始

### 用发布包（推荐）

每个平台都同时提供**安装分发包**与**便携分发包**两种，功能一致，按习惯任选：

| 平台 | 安装分发包 | 便携分发包 |
|---|---|---|
| Windows x64 | `ArchiveMounter-<版本>-installer-win-x64.exe` | `ArchiveMounter-<版本>-portable-win-x64.zip` |
| Linux x64 | `ArchiveMounter-<版本>-installer-linux-x64.run` | `ArchiveMounter-<版本>-portable-linux-x64.tar.gz` |
| macOS arm64 / x64 | `ArchiveMounter-<版本>-installer-macos-<arch>.pkg` | `ArchiveMounter-<版本>-portable-macos-<arch>.tar.gz` |

**Windows（便携）**：解压到任意可写目录（如 `D:\Apps\ArchiveMounter-Portable`），双击 `ArchiveMounter.cmd` 启动。

**Windows（安装）**：双击 `.exe`，安装到 `%LOCALAPPDATA%\ArchiveMounter\App`（免管理员），自动创建开始菜单快捷方式与 `.zip/.7z/.rar/...` 文件关联；卸载走程序目录里的 `Uninstall-ArchiveMounter.ps1`。

**Linux / macOS**：便携包解压后运行 `./am`（内置 7-Zip `7zz`）；Linux 安装包 `sh *.run` 把 `am` 装到 `~/.local`，macOS 双击 `.pkg` 装到 `/usr/local/lib/ArchiveMounter`。

> 首次挂载需要安装 **Dokan 驱动**（见 [环境要求](#环境要求)）；只浏览、解包不需要驱动。

### 从源码运行

```powershell
git clone https://github.com/AKAAKUNLEE/ArchiveMounter.git
cd ArchiveMounter
dotnet build ArchiveMounter.slnx -c Release
dotnet run --project src/ArchiveMounter.App -c Release
```

## 使用方式

### 界面

1. 把归档文件拖进窗口（或「添加」按钮），条目进入**归档库**
2. 双击条目 / 点「挂载」→ 自动挑选空闲盘符并挂载，资源管理器里就多了一个盘
3. 在盘里随意编辑，改动先落在 overlay（窗口里能看到**待回写改动**列表）
4. 点「卸载并回写」→ 备份 → 增量写回原包 → 校验；失败自动回滚
5. 右键条目可「加载原始包」丢弃本次改动，或从**备份**窗口回到任意历史版本

### 命令行

```powershell
# 打开归档库（不带参数）或把归档加入库
ArchiveMounter.exe "D:\downloads\data.7z"

# 启动后直接挂载
ArchiveMounter.exe --mount "D:\downloads\data.7z"

# 只读挂载（不写回，安全预览）
ArchiveMounter.exe --mount --readonly "D:\iso\win11.iso"

# 常驻托盘（开机自启用这个）
ArchiveMounter.exe --tray

# 数据目录外置（便携包 launcher 就是这么做的）
ArchiveMounter.exe --data-dir="E:\AM-Data"
```

| 参数 | 说明 |
|---|---|
| `<归档路径>` | 第一个存在的归档文件会被加入归档库（兼容“打开方式”，可带引号 / 相对路径） |
| `--mount` | 启动后立刻挂载该归档 |
| `--readonly` | 强制只读挂载 |
| `--tray` | 启动后驻留托盘，不弹主窗 |
| `--data-dir=<路径>` | 覆盖数据目录（等价于环境变量 `AM_DATA_DIR`） |

## 工作区布局

```
<程序目录>\
├── ArchiveMounter.exe
├── data\                     ← 全部运行期数据（可整目录搬走 / 备份）
│   ├── settings.json         设置
│   ├── library.json          归档库登记
│   ├── logs\mounter.log      运行日志
│   ├── sessions\<指纹>\      overlay 改动 + 变更日志（journal.tsv / whiteouts.tsv）
│   ├── backups\<指纹>\       每次回写前的原包备份
│   ├── spool\                惰性展开缓存（LRU）
│   └── toolchains\7zip\      7z.exe / 7z.dll
└── versions\<版本>\          发布包形态下的版本目录
```

- 程序目录不可写时，自动回退到 `%LOCALAPPDATA%\ArchiveMounter`
- 会话目录用**归档路径哈希**命名，回写后不会因文件大小 / 时间戳变化而丢失改动记录

## 环境要求

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 1809+ / Windows 11，x64 |
| 运行时 | 发布包已自包含，无需装 .NET；源码运行需 .NET 8 SDK |
| 驱动 | [Dokan](https://dokan-dev.github.io/) 2.x（**仅挂载需要**，浏览 / 解包 / 回写不需要） |
| 引擎 | 随包附带 7-Zip 26.06 CLI，无需另装 |

> Dokan 驱动需要管理员权限安装一次；未装驱动时程序仍可启动、管理归档库、解包。

## 技术栈

| 层 | 技术 |
|---|---|
| 界面 | WPF（`net8.0-windows`）+ [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) 8.3 |
| 核心 | .NET 8 类库（归档解析 / Overlay / 回写 / VFS） |
| 文件系统 | [Dokan](https://dokan-dev.github.io/) 2.x（`DokanNet` 2.3）+ 自实现 `IDokanOperations` |
| 归档引擎 | 7-Zip 26.06 CLI 为主，[SharpCompress](https://github.com/adamhathcock/sharpcompress) 0.38 回退 |

设计要点：

- **索引只建一次** — 挂载时 `7z l -slt` 全量列出条目建立 `ArchiveIndex`（含隐式目录补齐），之后所有读取走内存索引 + 按需 spool
- **改动与回写分离** — overlay 记录 `PendingWriteBack`，卸载时才一次性增量回写；删除操作会 `7z l` 复核，未生效即回滚，绝不“假成功”
- **按 (文件, 偏移) 保序回写** — 机械盘上回写顺序影响巨大，实测 219s → 16.5s

## 仓库结构

```
ArchiveMounter/
├── src/
│   ├── ArchiveMounter.Core/       核心库：ArchiveIndex / Spool / Overlay / FlushCoordinator / VFS / Dokan 适配
│   └── ArchiveMounter.App/        WPF 界面、托盘、归档库、设置、备份
├── tools/
│   ├── 7zip/                      随包 7-Zip 引擎（7z.exe + 7z.dll + 7z.sfx + license）
│   ├── launcher/                  启动器模板（windows: .cmd/.vbs / unix: am + install.sh）
│   ├── installer/                 安装脚本模板（windows PS1 / linux shell header / macos pkg scripts）
│   ├── package.ps1                打包主控：一键产出各平台安装包 + 便携包 + SHA256
│   └── version.ps1                版本管理：提交推送 / 自动发版 / 生成 CHANGELOG
├── _probe/                        冒烟测试工程（mount-smoke / app-smoke / mount-live / verify-dist）
├── .githooks/                     Git 钩子（提交规范校验、自动推送、产物拦截）
├── .github/workflows/             CI（编译 + 冒烟）与 Release（四平台 × 安装包 + 便携包）
├── version.json                   版本真源（major/minor/patch + 发版计数）
├── CHANGELOG.md                   自动生成的变更日志
└── ArchiveMounter.slnx
```

### 结构约定

- **源码只放在 `src/`**，一个项目一个子目录，目录名与 `.csproj` 同名
- **测试放在 `_probe/`**，命名 `<范围>-<类型>`（如 `mount-smoke`），不进入发布物
- **工具脚本放在 `tools/`**，文件名即用途，`-` 分隔
- **构建产物不入库**：`bin/`、`obj/`、`_dist/`、`*.log`、`*.7z` 已在 `.gitignore` 排除

## 构建与测试

```powershell
# 还原 + 编译
dotnet build ArchiveMounter.slnx -c Release

# 严格模式（CI 用，警告即错误）
dotnet build ArchiveMounter.slnx -c Release -warnaserror

# 冒烟测试
dotnet run --project _probe/mount-smoke -c Release   # 核心：索引 / overlay / 回写
dotnet run --project _probe/app-smoke   -c Release   # 应用层：库 / 设置 / 命令行
```

冒烟测试**不需要 Dokan 驱动**，可在任意 Windows 上跑；`_probe/mount-live` 才是需要驱动的真实挂载验证。

打包分发包（每次发版必跑两种 kind）：

```powershell
# Windows：安装包（.exe 自解压）+ 便携包（.zip）
.\tools\package.ps1 -Rid win-x64 -Kind all

# Linux：安装包（.run 自解压）+ 便携包（.tar.gz）
.\tools\package.ps1 -Rid linux-x64 -Kind all

# macOS：安装包（.pkg，需在 macOS 上）+ 便携包（.tar.gz）
.\tools\package.ps1 -Rid osx-arm64 -Kind all

# 分发包冒烟：解包 → 结构检查 → 临时目录静默安装 → CLI → 卸载 → 校验和
powershell -NoProfile -ExecutionPolicy Bypass -File _probe\verify-dist.ps1
```

产物统一落在 `_dist\`，命名 `ArchiveMounter-<版本>-<installer|portable>-<os>-<arch>.<ext>`，并按 RID 生成 `SHA256SUMS-<rid>.txt`。

## 版本管理流程

提交信息遵循 [Conventional Commits](https://www.conventionalcommits.org/zh-hans/)，由 `.githooks/commit-msg` 强制校验。

```powershell
# 克隆后启用钩子（一次即可）
git config core.hooksPath .githooks

# 查看状态（当前版本、待发版计数、未提交改动）
.\tools\version.ps1 status

# 提交 + 自动推送（满足条件时顺带发版）
.\tools\version.ps1 commit -Message "feat(mount): 支持 ISO 多会话"

# 手动发版（强制打标签并推送）
.\tools\version.ps1 release
```

### 版本号递增

语义化版本 `MAJOR.MINOR.PATCH`：

| 提交类型 | 递增 |
|---|---|
| `feat` | **MINOR**（1.0.0 → 1.1.0） |
| `fix` / `perf` / `refactor` / `docs` / `test` / `build` / `ci` / `chore` / `style` | **PATCH**（1.0.0 → 1.0.1） |
| 带 `!` 或 `BREAKING CHANGE:` | **MAJOR**（1.0.0 → 2.0.0） |

版本号真源是 `version.json`，发版时自动同步到两个 `.csproj` 的 `<Version>` 与 `CHANGELOG.md`。

## 自动化规则

| 规则 | 实现位置 |
|---|---|
| 提交信息格式校验 | `.githooks/commit-msg` |
| 阻止构建产物 / 超 50 MB 文件入库 | `.githooks/pre-commit`、`pre-push` |
| 提交后自动推送远端 | `.githooks/post-commit`（`git config --local am.autopush false` 可关） |
| 每 **5** 次改动自动发版 | `tools/version.ps1`（`version.json` 的 `releaseEvery`） |
| 自动生成 CHANGELOG | `tools/version.ps1` → `CHANGELOG.md` |
| PR / main 编译 + 冒烟 + 版本一致性 | `.github/workflows/ci.yml` |
| 标签 `v*` → 四平台 × (安装包 + 便携包) 发 Release | `.github/workflows/release.yml` |

首次建仓到 GitHub：

```powershell
# 1. 在 GitHub 创建空仓库（不要勾 README / .gitignore / license）
# 2. 绑定远端
.\tools\version.ps1 remote -RemoteUrl https://github.com/<你的用户名>/ArchiveMounter.git

# 3. 首次提交并推送
.\tools\version.ps1 commit -Message "chore: 初始化 ArchiveMounter 仓库"
```

> 未登录 GitHub 时先执行 `gh auth login`，或配置 PAT：`git config --local credential.helper manager`。

## 相关文档

- [CONTRIBUTING.md](CONTRIBUTING.md) — 分支模型、提交规范、发版流程、代码规范
- [CHANGELOG.md](CHANGELOG.md) — 版本变更记录（自动生成）

## 第三方组件

| 组件 | 版本 | 许可 |
|---|---|---|
| [7-Zip](https://www.7-zip.org/) | 26.06 | GNU LGPL + unRAR restriction（见 `tools/7zip/7-Zip-License.txt`） |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) | 0.48.0 | MIT |
| [DokanNet](https://github.com/dokan-dev/dokan-dotnet) | 2.3.0.3 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.3.2 | MIT |
| [ZstdSharp](https://github.com/oleg-st/ZstdSharp) | 随 SharpCompress | MIT |

## 许可

本项目以 [MIT](LICENSE) 许可发布。随包分发的 7-Zip 遵循其自身许可（LGPL + unRAR restriction），详见 `tools/7zip/`。

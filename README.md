# ArchiveMounter

把压缩包 / 光盘镜像挂载成磁盘盘符的 Windows 桌面工具，绿色便携、数据自包含。

[![CI](https://github.com/OWNER/ArchiveMounter/actions/workflows/ci.yml/badge.svg)](https://github.com/OWNER/ArchiveMounter/actions/workflows/ci.yml)
[![Version](https://img.shields.io/badge/version-1.0.0-blue.svg)](CHANGELOG.md)
[![License](https://img.shields.io/badge/license-see%20LICENSE-lightgrey.svg)](LICENSE)

## 功能

- **挂载**：Zip / 7z / RAR / TAR / GZ / BZ2 / XZ / ZST / CAB / ISO / WIM / 001 分卷等（7-Zip 引擎 + SharpCompress 回退）
- **可写挂载**：改动先落 overlay，退出时增量回写原包（`7z u` / `7z d`），失败自动回滚
- **归档库**：常用包集中管理，一键挂载
- **便携化**：所有数据落在包内 `data\`，可整包拷到 U 盘

## 技术栈

| 层 | 技术 |
|---|---|
| 界面 | WPF (.NET 8, `net8.0-windows`) |
| 核心 | .NET 8 类库 |
| 文件系统 | [Dokan](https://dokan-dev.github.io/) 2.x（`DokanNet`） |
| 归档引擎 | 7-Zip 26.06 CLI + [SharpCompress](https://github.com/adamhathcock/sharpcompress) 0.38 |

## 仓库结构

```
ArchiveMounter/
├── src/
│   ├── ArchiveMounter.Core/     核心库：归档解析、Spool、Overlay、回写、VFS
│   └── ArchiveMounter.App/      WPF 界面与托盘
├── tools/
│   ├── 7zip/                    随包 7-Zip 引擎（7z.exe + 7z.dll + license）
│   └── version.ps1              版本管理：提交推送 / 自动发版 / 生成 CHANGELOG
├── _probe/                      冒烟测试工程（mount-smoke / app-smoke / mount-live）
├── .githooks/                   Git 钩子（提交规范校验、自动推送、发版提示）
├── .github/workflows/           CI 与 Release 工作流
├── version.json                 版本真源（major/minor/patch + 发版计数）
├── CHANGELOG.md                 自动生成的变更日志
├── .gitignore / .gitattributes / .editorconfig
└── ArchiveMounter.slnx
```

### 结构约定

- **源码只放在 `src/`**，一个项目一个子目录，目录名与 `.csproj` 同名。
- **测试放在 `_probe/`**，命名 `<范围>-<类型>`（如 `mount-smoke`），不进入发布物。
- **工具脚本放在 `tools/`**，文件名即用途，`-` 分隔。
- **构建产物不入库**：`bin/`、`obj/`、`_dist/`、`*.log`、`*.7z` 等已在 `.gitignore` 排除。

## 构建与运行

```powershell
# 还原 + 编译
dotnet build ArchiveMounter.slnx -c Release

# 冒烟测试
dotnet run --project _probe/mount-smoke -c Release
dotnet run --project _probe/app-smoke   -c Release
```

运行需要 **Dokan 驱动**（仅挂载时需要；浏览/解包不需要）。

## 版本管理流程

提交信息遵循 [Conventional Commits](https://www.conventionalcommits.org/zh-hans/)，由 `.githooks/commit-msg` 强制校验。

```powershell
# 查看状态（当前版本、待发版计数、未提交改动）
.\tools\version.ps1 status

# 提交 + 自动推送（+ 满足条件时自动发版）
.\tools\version.ps1 commit -Message "feat(mount): 支持 ISO 多会话"

# 手动发版（强制打标签）
.\tools\version.ps1 release
```

### 自动化规则

| 规则 | 实现位置 |
|---|---|
| 提交信息格式校验 | `.githooks/commit-msg` |
| 阻止构建产物 / 超大文件入库 | `.githooks/pre-commit`、`pre-push` |
| 提交后自动推送远端 | `.githooks/post-commit`（`git config --local am.autopush false` 可关） |
| 每 **5** 次改动自动发版 | `tools/version.ps1`（`version.json` 的 `releaseEvery`） |
| 自动生成 CHANGELOG | `tools/version.ps1` → `CHANGELOG.md` |
| 标签 → GitHub Release | `.github/workflows/release.yml` |

### 版本号递增

语义化版本 `MAJOR.MINOR.PATCH`：

- `feat` → **MINOR**（1.0.0 → 1.1.0）
- `fix` / `perf` / `refactor` / `docs` 等 → **PATCH**（1.0.0 → 1.0.1）
- 带 `!` 或 `BREAKING CHANGE:` → **MAJOR**（1.0.0 → 2.0.0）

版本号真源是 `version.json`，发版时自动同步到两个 `.csproj` 的 `<Version>`。

## 首次建仓到 GitHub

```powershell
# 1. 在 GitHub 创建空仓库（不要勾 README / .gitignore / license）
# 2. 绑定远端
.\tools\version.ps1 remote -RemoteUrl https://github.com/<你的用户名>/ArchiveMounter.git

# 3. 首次提交并推送
.\tools\version.ps1 commit -Message "chore: 初始化 ArchiveMounter 仓库"
```

> 若机器上未登录 GitHub，先执行 `gh auth login` 或配置 PAT：`git config --local credential.helper manager`。

## 相关文档

- [CONTRIBUTING.md](CONTRIBUTING.md) —— 分支模型、提交规范、发版流程
- [CHANGELOG.md](CHANGELOG.md) —— 版本变更记录

## 第三方组件

| 组件 | 版本 | 许可 |
|---|---|---|
| 7-Zip | 26.06 | GNU LGPL + unRAR restriction（见 `tools/7zip/7-Zip-License.txt`） |
| SharpCompress | 0.38.0 | MIT |
| DokanNet | 2.3.0.3 | MIT |
| CommunityToolkit.Mvvm | 8.3.2 | MIT |

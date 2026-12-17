# 贡献指南

本文档说明 ArchiveMounter 的分支模型、提交规范与发版流程。所有自动化依赖这些约定，请务必遵守。

## 1. 环境准备

```powershell
git --version          # >= 2.28
dotnet --version       # 8.0.x
gh auth status         # 已登录 GitHub
```

克隆后执行一次（`core.hooksPath` 已入库但需在本地生效）：

```powershell
git config core.hooksPath .githooks
```

验证钩子生效：

```powershell
.\tools\version.ps1 status
```

## 2. 分支模型

| 分支 | 用途 | 保护 |
|---|---|---|
| `main` | 可发布主干，每次推送都会跑 CI | 受保护，禁止强推 |
| `feat/<简述>` | 功能开发 | — |
| `fix/<简述>` | 缺陷修复 | — |
| `chore/<简述>` | 构建、依赖、文档 | — |

> 小改动可直接提交到 `main`；涉及多文件重构建议走 PR。

## 3. 提交信息规范

格式（Conventional Commits）：

```
<type>(<scope>): <subject>

[可选正文，说明动机与方案]

[可选 BREAKING CHANGE: 说明不兼容点]
```

### 类型

| type | 含义 | 版本影响 |
|---|---|---|
| `feat` | 新功能 | MINOR |
| `fix` | 缺陷修复 | PATCH |
| `perf` | 性能优化 | PATCH |
| `refactor` | 重构（不改行为） | PATCH |
| `docs` | 文档 | PATCH |
| `test` | 测试 | PATCH |
| `build` | 构建脚本 / 依赖 | PATCH |
| `ci` | CI 配置 | PATCH |
| `chore` | 杂项 | PATCH |
| `style` | 代码格式 | PATCH |
| `break` | 不兼容变更（等价于带 `!`） | MAJOR |

### 示例

```
feat(mount): 支持 ISO 多会话
fix(vfs): 修复根目录列举为空
perf(writeback): 回写改为按偏移保序，219s → 16.5s
docs: 补充便携包目录说明
feat(vfs)!: ArchiveSnapshot.Build 新增 overlayDirs 参数
```

### 校验

`.githooks/commit-msg` 会拒绝不符合规范的信息。**不要用 `--no-verify` 绕过**，除非是发版提交一类的自动化提交。

## 4. 提交与自动推送

```powershell
# 方式一：直接给出完整信息
.\tools\version.ps1 commit -Message "fix(spool): 修正缓存淘汰计数"

# 方式二：分字段拼装（自动处理 scope 与 breaking）
.\tools\version.ps1 commit -Type fix -Scope spool -Subject "修正缓存淘汰计数"

# 方式三：原生 git（post-commit 钩子会自动推送）
git add -A
git commit -m "fix(spool): 修正缓存淘汰计数"
```

自动推送的开关：

```powershell
git config --local am.autopush false   # 关闭
git config --local am.autopush true    # 开启（默认）
```

## 5. 发版流程

### 自动发版

每次提交都会让 `version.json` 的 `commitsSinceRelease` +1。累计达到 `releaseEvery`（默认 **5**）时，`tools\version.ps1 commit` 会自动：

1. 按改动类型决定递增级别（取最高：major > minor > patch）
2. 递增 `version.json` 版本号
3. 同步两个 `.csproj` 的 `<Version>`
4. 生成 `CHANGELOG.md` 段落
5. 提交 `chore(release): vX.Y.Z`
6. 打标签 `vX.Y.Z`
7. 推送提交与标签 → 触发 `.github/workflows/release.yml` 产出 Release

### 手动发版

```powershell
.\tools\version.ps1 release
```

### 查看进度

```powershell
.\tools\version.ps1 status
```

输出示例：

```
  当前版本：v1.0.0
  上次发版：v1.0.0  2026-12-17T10:12:33
  待发版计数：3 / 5
```

## 6. 代码规范

- C# 使用 **C# 10** 语法，`Nullable`/`ImplicitUsings` 关闭（保持与现有代码一致）
- 缩进 4 空格，文件编码 **UTF-8 with BOM**（含中文的 `.cs`/`.ps1` 必须）
- 提交前跑通：

```powershell
dotnet build ArchiveMounter.slnx -c Release -warnaserror
dotnet run --project _probe/mount-smoke -c Release
dotnet run --project _probe/app-smoke -c Release
```

## 7. 不要提交的内容

`.gitignore` 已排除，但请勿强行 `-f` 添加：

- `bin/`、`obj/`、`_dist/`、`_probe/**/bin`、`_probe/**/obj`
- `*.log`、`*.7z`、`*.zip`、`*.rar`
- `tools/7zip/` 下的 `7z.exe` / `7z.dll` 除外（随包分发，需保留）
- 任何含凭据、私钥、PAT 的文件

## 8. 问题反馈

提交 Issue 时请附上：

- 版本号（`.\tools\version.ps1 status` 输出的版本）
- `data\logs\mounter.log` 相关片段
- 复现步骤与预期结果

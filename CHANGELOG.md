# 变更日志

本文件由 `tools/version.ps1` 自动生成，请勿手工编辑。
格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

发版规则：每累计 5 次小改动自动发布一个版本，提交类型决定版本递增级别（feat → MINOR，fix/perf 等 → PATCH，BREAKING → MAJOR）。

## [1.1.0] - 2026-12-18

### 新功能

- **dist**: 新增 CLI 与四平台安装/便携分发包及打包冒烟 (1117b63)
- **mirror**: 镜像另存同名可写视图工作区（档位轮转/自动归零/大文件策略/管理界面） (78184d1)
- **flush**: 只读容器卸载降级为一键导出新包 (c361fda)

### 问题修复

- **flush**: 只读容器降级导出改为 .7z 并补冒烟断言 (420806b)
- **deps**: 升级 SharpCompress 至 0.48.0 修复 NU1902 漏洞 (98ad82f)

### 文档

- **engine**: 新增引擎分层与自研镜像写入器设计（IsoWriter/Provider/完整性校验） (86dd2bd)
- **image**: 新增镜像文件统一处理方案（识别/适配/ISO 保真导出/边界） (0616332)
- **readme**: 重写 README 并补充 MIT 许可 (24c332b)

### 持续集成

- 冒烟工程纳入解决方案并声明 Windows 平台 (723df55)

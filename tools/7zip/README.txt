ArchiveMounter 压缩引擎放置目录
================================

把 7-Zip 官方发行包中的下列文件复制到本目录：

  7z.exe   命令行主程序（必需）
  7z.dll   解码器动态库（必需，RAR/7z 解码依赖）
  7z.sfx   可选，制作自解压包时使用

下载来源：https://www.7-zip.org/download.html
建议使用 "7-Zip Extra" 或 "7-Zip 官方安装包解包后的 7z.exe/7z.dll"。

查找顺序（SevenZipEngine.Detect）：
  1. 设置中手动指定的路径
  2. <程序根>\tools\7zip\7z.exe
  3. <程序根>\7zip\7z.exe
  4. <程序根>\7z.exe
  5. %ProgramFiles%\7-Zip\7z.exe
  6. %ProgramFiles(x86)%\7-Zip\7z.exe

注意：本目录当前为空时，程序会回退到 SharpCompress 纯托管读路径
（可读 ZIP/RAR/7z/TAR 等，但增量回写功能需要 7z.exe）。

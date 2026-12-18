#!/bin/sh
# ArchiveMounter 便携包安装脚本：把 am 链接到 ~/.local/bin（不需要 root）
set -e
ROOT=$(cd "$(dirname "$0")" && pwd)
TARGET_DIR="${1:-$HOME/.local/bin}"
mkdir -p "$TARGET_DIR"
chmod +x "$ROOT/am" 2>/dev/null || true
chmod +x "$ROOT/cli/am" 2>/dev/null || true
if [ -f "$ROOT/tools/7zip/7zz" ]; then
  chmod +x "$ROOT/tools/7zip/7zz"
fi
ln -sf "$ROOT/am" "$TARGET_DIR/am"
echo "已创建命令链接：$TARGET_DIR/am"
case ":$PATH:" in
  *":$TARGET_DIR:"*) ;;
  *) echo "提示：把 $TARGET_DIR 加入 PATH 后即可直接运行 am" ;;
esac
echo "卸载：rm $TARGET_DIR/am（便携包目录可整体删除）"

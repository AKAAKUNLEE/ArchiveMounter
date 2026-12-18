#!/bin/sh
# ArchiveMounter 便携包卸载脚本：只移除 am 命令链接，保留包目录与 data/
set -e
TARGET_DIR="${1:-$HOME/.local/bin}"
if [ -L "$TARGET_DIR/am" ] || [ -f "$TARGET_DIR/am" ]; then
  rm -f "$TARGET_DIR/am"
  echo "已移除命令链接：$TARGET_DIR/am"
else
  echo "未找到 $TARGET_DIR/am，无需处理。"
fi
echo "包目录与 data/ 未删除；如需清理请直接删除本目录。"

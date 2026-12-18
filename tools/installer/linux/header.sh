#!/bin/sh
# ArchiveMounter 安装程序（自解压 .run）
# 用法： sh ArchiveMounter-<版本>-installer-linux-x64.run [--user] [--prefix DIR] [--uninstall] [--yes]
#
#   默认装到 /usr/local（需要 root，脚本会自行 sudo）
#   --user   装到 ~/.local（免 sudo）
set -e

NAME="ArchiveMounter"
MARK="__AM_PAYLOAD_BELOW__"
ARCHIVE_LINE=$(awk "/^$MARK\$/{print NR + 1; exit 0; }" "$0")
[ -z "$ARCHIVE_LINE" ] && { echo "安装包损坏：未找到载荷段" >&2; exit 1; }

PREFIX="/usr/local"
PREFIX_SET=0
ACTION="install"
ASSUME_YES=0

while [ $# -gt 0 ]; do
  case "$1" in
    --user) PREFIX="$HOME/.local"; PREFIX_SET=1; shift ;;
    --prefix) PREFIX="$2"; PREFIX_SET=1; shift 2 ;;
    --prefix=*) PREFIX="${1#*=}"; PREFIX_SET=1; shift ;;
    --uninstall) ACTION="uninstall"; shift ;;
    --yes|-y) ASSUME_YES=1; shift ;;
    --help|-h)
      sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'
      exit 0 ;;
    *) echo "未知参数：$1" >&2; exit 1 ;;
  esac
done

LIB_DIR="$PREFIX/lib/ArchiveMounter"
BIN_LINK="$PREFIX/bin/am"

need_sudo() {
  [ "$PREFIX_SET" -eq 1 ] && return 1
  [ "$(id -u)" -ne 0 ] && [ ! -w "$(dirname "$PREFIX")" 2>/dev/null ]
}

as_root() {
  if need_sudo; then sudo "$@"; else "$@"; fi
}

if [ "$ACTION" = "uninstall" ]; then
  echo "卸载 $NAME（$LIB_DIR）"
  as_root rm -f "$BIN_LINK"
  as_root rm -rf "$LIB_DIR"
  echo "已卸载。用户数据目录 \${XDG_DATA_HOME:-~/.local/share}/ArchiveMounter 保留，如需清理请手动删除。"
  exit 0
fi

if [ "$ASSUME_YES" -ne 1 ]; then
  printf "将安装到 %s（可执行符号链接 %s），继续？[Y/n] " "$LIB_DIR" "$BIN_LINK"
  read -r answer || answer=""
  case "$answer" in
    n|N|no|NO) echo "已取消。"; exit 0 ;;
  esac
fi

TMP_DIR=$(mktemp -d)
trap 'rm -rf "$TMP_DIR"' EXIT
tail -n +"$ARCHIVE_LINE" "$0" | tar -xz -C "$TMP_DIR"

as_root mkdir -p "$LIB_DIR" "$PREFIX/bin"
as_root cp -R "$TMP_DIR/payload/." "$LIB_DIR/"
as_root chmod +x "$LIB_DIR/cli/am" 2>/dev/null || true
[ -f "$LIB_DIR/tools/7zip/7zz" ] && as_root chmod +x "$LIB_DIR/tools/7zip/7zz"
as_root ln -sf "$LIB_DIR/cli/am" "$BIN_LINK"

echo "安装完成：am -> $BIN_LINK"
echo "  数据目录：\${XDG_DATA_HOME:-~/.local/share}/ArchiveMounter（可用 AM_DATA_DIR 覆盖）"
echo "  卸载：sh $0 --uninstall（或 sudo sh $0 --uninstall）"
echo "  若 $PREFIX/bin 不在 PATH 中，请把它加入 PATH。"
exit 0

__AM_PAYLOAD_BELOW__

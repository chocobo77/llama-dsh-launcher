#!/usr/bin/env bash
# 打 Linux 发布包: tar.gz 源码包(适配当前环境) + .deb 系统包(需 dpkg-deb, 缺则跳过)。
set -e
APP_DIR="$(cd "$(dirname "$0")" && pwd)"
VER="$(grep -m1 'AppVersion' "$APP_DIR/../LlamaDSH_Launcher_CS/installer.iss" 2>/dev/null | tr -d '\r\"' | sed 's/.*=//' | tr -dc '0-9.')"
# 版本号必须来自 installer.iss: 旧的静默回退 1.1.0 会产出"v1.1.0 名"的产物
# (dist/ 已有同名产物就把它覆盖——审查测试中脚手架断了 grep 即触发回退,
# 把 11 月的旧包截成了 0 字节)。宁拒绝打包并把原因说清。
if [ -z "$VER" ]; then
  echo "✗ 无法解析版本号: $APP_DIR/../LlamaDSH_Launcher_CS/installer.iss 缺失或无 AppVersion, 拒绝打包(不再静默回退旧版本号)" >&2
  exit 1
fi
OUT="$APP_DIR/dist/LlamaDSH_Launcher_Linux_v${VER}.tar.gz"
STAGE="$(mktemp -d)/llamadsh-launcher-v${VER}"
mkdir -p "$STAGE" "$APP_DIR/dist"
# 源码与资产(排除缓存/截图/发布产物)
cd "$APP_DIR"
cp *.py llamadsh-cli llama_params.yml start.sh install.sh build_release.sh "$STAGE"/
cp -r webui assets "$STAGE"/
rm -rf "$STAGE/webui/__pycache__"
find "$STAGE" -name "__pycache__" -type d -exec rm -rf {} + 2>/dev/null || true
cat > "$STAGE/VERSION" <<V
LlamaDSH Launcher (Linux) v${VER}
适配环境: Ubuntu/GNOME(X11 或 Wayland) · Python 3.10+ · GTK3+WebKit2(python3-gi) · pyyaml
启动: bash start.sh   安装: bash install.sh   命令行客户端: ./llamadsh-cli help
V
tar -czf "$OUT" -C "$(dirname "$STAGE")" "$(basename "$STAGE")"
echo "✓ 发布包: $OUT ($(du -h "$OUT" | cut -f1))"

# ---------- .deb 系统包 ----------
# 布局: 程序进 /opt/llamadsh-launcher(start.sh/schema.py 都按程序目录定位, 自然落位;
# 运行期对程序目录的写入有兜底——schema.py 两处写路径都包着 try/except, /opt 只读时
# 仅告警降级不崩)。CLI 进 /usr/bin 用**包装脚本**而非软链: llamadsh-cli 按
# dirname $0 解析 cli.py, 软链会把它指到 /usr/bin 找不到(install.sh 的
# ~/.local/bin 软链同有此隐患)。postinst/postrm 刷新桌面数据库与图标缓存
# (install.sh 收尾同语义)。配置/模型/服务数据都在用户 HOME, 卸载不碰。
if command -v dpkg-deb >/dev/null 2>&1; then
PKG=llamadsh-launcher
PREFIX=/opt/llamadsh-launcher
DEBROOT="$(mktemp -d)/deb-root"
DEBOUT="$APP_DIR/dist/${PKG}_${VER}_all.deb"
mkdir -p "$DEBROOT/DEBIAN" "$DEBROOT$PREFIX" "$DEBROOT/usr/bin" "$DEBROOT/usr/share/applications"
cp *.py llamadsh-cli llama_params.yml start.sh install.sh build_release.sh "$DEBROOT$PREFIX"/
cp -r webui assets "$DEBROOT$PREFIX"/
find "$DEBROOT$PREFIX" -name "__pycache__" -type d -exec rm -rf {} + 2>/dev/null || true
chmod 755 "$DEBROOT$PREFIX/llamadsh-cli" "$DEBROOT$PREFIX/start.sh" "$DEBROOT$PREFIX/install.sh" "$DEBROOT$PREFIX/build_release.sh"
printf 'LlamaDSH Launcher (Linux) v%s (deb, %s)\n' "$VER" "$PREFIX" > "$DEBROOT$PREFIX/VERSION"
# 图标: install.sh 同尺寸组(hicolor 主题布局; 系统 hicolor 自带 index.theme)
for s in 16 32 48 64 128 256; do
  [ -f "$APP_DIR/assets/icon$s.png" ] && mkdir -p "$DEBROOT/usr/share/icons/hicolor/${s}x${s}/apps" && \
    cp "$APP_DIR/assets/icon$s.png" "$DEBROOT/usr/share/icons/hicolor/${s}x${s}/apps/llamadsh-launcher.png"
done
# 桌面菜单: StartupWMClass 与 install.sh/仓库版一致——dock 图标映射同一身份
cat > "$DEBROOT/usr/share/applications/llamadsh-launcher.desktop" <<DESK
[Desktop Entry]
Type=Application
Name=LlamaDSH Launcher
Comment=DeepSeek Harness & Llama 启动器(客户端 + 后台服务)
Exec=$PREFIX/start.sh
Icon=llamadsh-launcher
Terminal=false
Categories=Development;
StartupWMClass=llamadsh-launcher
StartupNotify=true
DESK
# CLI 包装(非软链, 见上)
cat > "$DEBROOT/usr/bin/llamadsh-cli" <<WRAP
#!/bin/sh
exec $PREFIX/llamadsh-cli "\$@"
WRAP
chmod 755 "$DEBROOT/usr/bin/llamadsh-cli"
SZ="$(du -sk --exclude=DEBIAN "$DEBROOT" | cut -f1)"
cat > "$DEBROOT/DEBIAN/control" <<CTRL
Package: $PKG
Version: $VER
Section: utils
Priority: optional
Architecture: all
Depends: python3, python3-yaml
Suggests: python3-gi, gir1.2-gtk-3.0, gir1.2-webkit2-4.1, python3-dbus, python3-gi-cairo
Maintainer: LlamaDSH Launcher <admin@localhost>
Installed-Size: $SZ
Description: DeepSeek Harness & Llama 启动器(Linux)
 客户端窗口(GTK3+WebKit2)+后台服务+托盘+命令行客户端; 无图形会话时自动
 降级为浏览器模式。程序装在 $PREFIX, 配置/模型/服务数据仍在用户 HOME。
CTRL
cat > "$DEBROOT/DEBIAN/postinst" <<'POST'
#!/bin/sh
set -e
case "$1" in
  configure)
    update-desktop-database -q /usr/share/applications 2>/dev/null || true
    gtk-update-icon-cache -f -t -q /usr/share/icons/hicolor 2>/dev/null || true
    ;;
esac
POST
cat > "$DEBROOT/DEBIAN/postrm" <<'POST'
#!/bin/sh
set -e
case "$1" in
  remove|purge|failed-upgrade)
    update-desktop-database -q /usr/share/applications 2>/dev/null || true
    gtk-update-icon-cache -f -t -q /usr/share/icons/hicolor 2>/dev/null || true
    ;;
esac
POST
chmod 755 "$DEBROOT/DEBIAN/postinst" "$DEBROOT/DEBIAN/postrm"
dpkg-deb --build --root-owner-group "$DEBROOT" "$DEBOUT"
rm -rf "$(dirname "$DEBROOT")"
echo "✓ deb 包: $DEBOUT ($(du -h "$DEBOUT" | cut -f1))"
echo "  安装: sudo apt install ./dist/${PKG}_${VER}_all.deb   卸载: sudo apt remove $PKG"
else
  echo "⚠ dpkg-deb 不可用, 跳过 .deb 打包(仅出 tar.gz)"
fi

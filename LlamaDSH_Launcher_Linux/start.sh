#!/usr/bin/env bash
# 启动 LlamaDSH Launcher: 后台服务 + 托盘助手(QQ/微信式常驻)。
# 托盘左键/菜单"显示主窗口"按需拉起图形窗口(GTK+WebKit 渲染同一套网页 UI);
# 无 GTK 时降级为浏览器模式。(请勿用 sudo——HOME 会错位)
cd "$(dirname "$0")"

if python3 -c "import dbus, dbus.mainloop.glib" 2>/dev/null; then
    python3 tray.py "$@"
    rc=$?
    if [ "$rc" -ne 2 ]; then
        exit "$rc"   # 2=会话总线不可达(SSH 等), 其余退出码直接透传
    fi
    echo "托盘不可用(无图形会话/未装托盘扩展), 降级为浏览器模式"
fi

echo "未检测到 python3-dbus, 降级为浏览器模式(sudo apt install python3-dbus 可启用托盘)"
python3 main.py "$@" &
SERVER_PID=$!
sleep 2
# 真实端口以 agent.json 为准(默认 8788 被占会顺延; "$@" 的 -p 也写在这里), 读不到再回落 8788
PORT=""
for _i in 1 2 3 4 5; do
    PORT=$(python3 -c '
import json, os
p = os.path.join(os.path.expanduser("~"), ".dsh_launcher_logs", "agent.json")
try:
    with open(p, encoding="utf-8") as f:
        print(json.load(f).get("port", ""))
except Exception:
    print("")' 2>/dev/null)
    [ -n "$PORT" ] && break
    sleep 1
done
URL="http://127.0.0.1:${PORT:-8788}"
echo "服务已在后台运行(PID $SERVER_PID): $URL"
xdg-open "$URL" 2>/dev/null
wait $SERVER_PID

# -*- coding: utf-8 -*-
"""活体接管决策表(纯逻辑, 零依赖, selftest 直测)。

背景(2026-12-03 Windows 同日事故): DSH 在自己界面里重启 host(或自更新换进程)后, 端口
属主换成了新 pid, 启动器还记着旧 pid ——「停止」按钮对着尸体, 监测对着新进程却没账。
决策口径: 身份证据必须由调用方核实后才允许接管(PID 复用防护 —— 停止按钮连着
kill_process_tree, 认错对象就是误杀); 刚点过「停止」的收尾窗口一律不接, 避免接管分支
和停止流程抢跑。与 C# 端 Services/LiveTakeover.cs 同语义, 两边共用同一套 selftest 口径。

Linux 侧没有桌面壳(Tauri 壳只在 Windows), dsh_should_adopt_external 的 shell_up 参数
保留是为了两边决策表逐字段对齐; Linux 调用方恒传 False。
"""


def dsh_should_retake(tracker_alive, tracked_pid, port_owner_pid, port_owner_verified, suppressed):
    """DSH: 跟踪对象还活着但端口属主已换人(自主重启/自更新)。

    tracked_pid 与 port_owner_pid 相同 = 没换人, 不动; port_owner_verified=False =
    身份没核实(cmdline 读不到且 HTTP 指纹没能确认时, 调用方应放下这个 pid 不再反复
    探针), 宁可漏一拍也不误认。
    """
    return bool(tracker_alive and not suppressed
                and port_owner_pid is not None
                and port_owner_pid != tracked_pid and port_owner_verified)


def dsh_should_adopt_external(nothing_tracked, shell_up, suppressed, port_owner_pid, port_owner_verified):
    """DSH: 面板上没有任何跟踪对象时的外部实例收编(与启动时接管同口径)。

    壳在跑时不收 —— 壳自己管 host 生命周期, 控制权在壳, 收编反而把停止语义搞乱
    (Windows 专属分支; Linux 无壳, 调用方恒传 False)。
    """
    return bool(nothing_tracked and not shell_up and not suppressed
                and port_owner_pid is not None and port_owner_verified)


def llama_should_adopt(nothing_tracked, suppressed, port_owner_pid, port_owner_is_llama):
    """llama: 面板上没有进程对象时, 端口属主是 llama-server 本尊(进程名核实,
    与启动时状态文件接管的 PID 复用防护同口径)就接回来。suppressed = 刚点过停止/收尾在途。
    """
    return bool(nothing_tracked and not suppressed
                and port_owner_pid is not None and port_owner_is_llama)


def llama_should_retake_after_exit(dead_pid, port_owner_pid, port_owner_is_llama):
    """llama: 进程死亡收尾时的再接管 —— 死掉的 pid 不算数(它自己已经退出),
    端口上必须站着「另一个」核实过的 llama-server(外部工具拉起的新实例/用户手动重启)。
    """
    return bool(port_owner_pid is not None and port_owner_pid != dead_pid and port_owner_is_llama)

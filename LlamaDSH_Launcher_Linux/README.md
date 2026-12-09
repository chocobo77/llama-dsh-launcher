# LlamaDSH Launcher — Linux 复刻版(2026-11-03: 图形客户端 + 发布包)

## 图形客户端与轻量化模式(实测数据)

`bash start.sh`(或应用菜单里的 "LlamaDSH Launcher")启动**托盘助手**(tray.py,
纯 python-dbus 微型常驻 ~30MB),左键/菜单"显示主窗口"按需拉起 **GTK 窗口进程**
(WebKit2 渲染与网页端**完全相同**的 UI,同 Strata"客户端=网页端"形态)。

三态内存(本机实测):

| 状态 | 内存 | 说明 |
|---|---|---|
| 驻留态(托盘+服务) | **~64 MB / 2 进程** | tray.py ~30MB + main.py ~34MB |
| 窗口打开 | ~600 MB / 5 进程 | GTK+WebKit 按需拉起 |
| 关窗(点 X) | **~64 MB / 2 进程** | 窗口进程整体退出(WebKit 子进程全灭) |

- **轻量化模式** = 收进托盘后的服务端形态:无服务存活 60s 纯休眠(不做任何
  子进程采样);有服务存活 30s 采样(熔断/接管安全不降级);恢复正常监控 3s
- 托盘 = SNI + dbusmenu 纯 Python 实现(GNOME ubuntu-appindicator 扩展):
  左键显示主窗口;右键 显示主窗口 / 轻量化模式(复选) / 退出托盘助手
- 客户端退出不影响已启动的 llama/DSH(分离会话);关窗自动进入轻量化
- 依赖:python3-gi + gir1.2-webkit2-4.1(窗口)+ python3-dbus(托盘);
  缺 GTK 降级为"服务 + 浏览器",缺 dbus 降级为纯服务

安装与打包:`bash install.sh`(装到 ~/.local/share 并注册应用菜单/托盘图标)、
`bash build_release.sh`(产出 dist/LlamaDSH_Launcher_Linux_v<版本>.tar.gz 与
llamadsh-launcher_<版本>_all.deb——deb 装 /opt/llamadsh-launcher + 系统菜单/图标/CLI
包装,需 dpkg-deb,缺则跳过;`sudo apt install ./dist/llamadsh-launcher_*.deb` 安装)。

---
(以下为 2026-10-31 同步说明)

原版 `../LlamaDSH_Launcher_CS` 为 .NET 8 WPF 的 Windows 启动器;本项目将其复刻到
**Python 3 标准库 + PyYAML** 上,以本地 Web UI 为主窗口。本次同步对齐 Windows 版
2026-10-31 HEAD(58247ff)的全部功能性更新,并按 Linux 环境做了差异化适配。

## 运行

```bash
cd LlamaDSH_Launcher_Linux
python3 main.py            # 默认端口 8788,被占用自动 +1
```

浏览器打开打印的地址即主窗口;服务端进程常驻,关闭标签页不影响已启动的服务。
依赖:Python 3.10+、`pyyaml`。

## 本机 HTTP 接口(Agent 调用 / 排障)

端点命名与 Windows 版启动器的 Agent 接口对齐,**完整口径见 `../docs/API-CONTRACT.md`**
(端点表、字段别名、发现文件、任务模型都在那里)。要点:

- 只绑 `127.0.0.1:8788`(被占用自动 +1,最多试 20 个),GET/POST 都要过 Host 白名单
  (`127.0.0.1` / `localhost` / `::1`,含 `[::1]:8788` 写法)。
- 鉴权头 `X-Auth: <token>`(POST 全部、以及 `GET /api/logs`、`GET /api/job`)。
  免鉴权只有 `GET /api/ping`(探活/端口发现)与 `GET /api/status`(客户端自举探测)。
- 发现文件两份,都在 `~/.dsh_launcher_logs/`:
  - `agent.json`(0600) = `{"port":…,"token":"…","enabled":true}` —— 与 Windows 同路径同字段,
    端口是**本次实际绑定成功**的端口(顺延后不是 8788)。只写不读。
  - `~/.dsh_launcher_token`(0600 纯文本)保留作向后兼容,`client.py`/`tray.py` 仍读它。
  两份都是"最后一次启动"的记录,进程退出不会清理,所以先 `ping` 再当它在跑。
- 所有 JSON 响应(含 4xx/5xx 与业务失败)都带 `ok`:业务失败 = HTTP 200 + `ok:false + error`,
  处理器抛异常 = 500 + `ok:false`。退出端点是 `quit`(`{"stop_services":true|false}`,默认停服务),
  `shutdown` 作为历史别名保留。
- `logs` 除 `n`/`after` 外还收 `level`(`error`/`warn`/`info`,大小写不敏感)与 `grep`(子串,
  大小写不敏感),过滤发生在截尾部 N 条之前;每条行带 `level`。响应另有 `boot`(本次启动标识,
  `%Y%m%d%H%M%S`-`pid`)、`ring`、`seq_first_available`、`gap`:`seq` 每次进程启动从 1 重来,
  轮询方看到 `boot` 变了必须把游标归零,否则会永久读到空列表且不报错。
- 日志文本在进环形缓冲与落盘前一律脱敏(URL `?token=`、JSON `"token": "…"`、`Bearer …` 三种形态
  换成 `‹已隐藏›`)——DSH 启动横幅 `dsh web: http://127.0.0.1:3080/?token=…` 实测明文进过 run.log
  和 logs 响应;真 token 只从 `agent.json` 取。落盘的 ERROR/WARN 行带 `[ERROR]`/`[WARN]` 标签,
  INFO 不带(肉眼可读),按级别筛用 `level=`。

```bash
curl -s http://127.0.0.1:8788/api/ping                    # 免 token 探活
TOK=$(python3 -c 'import json,os;print(json.load(open(os.path.expanduser("~/.dsh_launcher_logs/agent.json")))["token"])')
curl -s -H "X-Auth: $TOK" -H 'Content-Type: application/json' \
     -d '{"after":0,"n":200}' http://127.0.0.1:8788/api/logs   # 游标 + 尾部,两种参数都收
curl -s -H "X-Auth: $TOK" http://127.0.0.1:8788/api/job?id=1   # 任务模型轮询
```

## 本轮同步内容(相对 2026-09-29 功能基线)

### 监测子系统
- **LlamaApiMonitor**(`llapimon.py`, 2026-11-04 起独立实现):/slots 快轮询 + /props、
  /v1/models 慢轮询(30s 节流),每槽差分算速;llama.cpp 日志正则状态机
  (相位机/任务落账/MTP 接受率/graphs 复用);旧解析层(ParseTimings、/metrics 兜底、
  TTFT、请求表)按 f564fe7 删除。
- **端口解析与自动发现**(f919fd5+58247ff):配置端口勾选启用才可信 → 命令行
  `--port[= ]` → 自动发现缓存 → 盲扫 [8080, 8081, 1234](失败节流 10s,3 次失败判
  离线);端口只在配置侧解析一次写入线程安全缓存。
- **监测页全页重建**(WebUI):摘要条(4 格聚合)、核心指标卡(生成/预填充/上下文
  + Spark 迷你曲线、MTP 270° 环形 Gauge)、GPU 按卡面板(利用率环/显存条/温度/功耗/
  风扇/频率/PCIe/P-State/驱动)、实时生成任务(相位胶囊 + 三列 Stat + 进度条 + 明细行,
  对齐 LlamaStateCard)、事件流(200 条,单调序号增量)、系统资源 2×2(CPU 逐核柱/
  内存/磁盘/网络)、模型与 Slot 卡、11 张 60 点趋势图(真实时间轴,584f243)。
- 采样节奏:llama 运行中或监测页可见 3s,否则 30s。

### 显存预算与 OOM(10/25-31 系列)
- 张量表按层精确拆分(`ReadGgufTensorStats` 等价):专家/非专家逐层字节、
  `--n-cpu-moe`/`--cpu-moe`/`--moe-cache-mib` 任意组合;×0.95 校准。
- KV 只算全注意力层(`full_attention_interval`);FA off → V 量化回退 f16;
  SWA(窗口/--swa-full)与线性注意力(SSM state,随 `--parallel` 槽数增长)三分支;
  计算图 = ubatch×embed×173B;运行时基线 300MiB;草稿模型(spec-draft-ngl=0 不计);
  视觉编码器;o1 语义:输出 logits 缓冲不计入。
- **OOM 关键词与显存实测日志**:命中 OOM 关键词时即时提示"调小 ubatch/把专家放 CPU";
  `offloaded N/M 层` 与 buffer 汇总行喂显存预估,并输出 `[显存实测]` breakdown。

### llama.cpp 变体/版本管理(`toolchain.py`,10/30 系列)
- **后端切换**(2026-10-31 增补):运行环境页「llama 后端」下拉——自动(按显卡)/
  Vulkan/ROCm/CUDA/SYCL;选择存方案 `LlamaBackend`,变体安装/检查更新/更新链全部
  遵循;ROCm 资产名带版本(`rocm-10.0-x64`),匹配 token 用 `rocm-`。
  `/api/status` 顶层给 `backend`/`backend_auto`/`backend_choice` 三件套(与 Windows 的
  `status.profile` 同名,见 docs/API-CONTRACT.md);自动探测在进程内缓存(探测要跑
  nvidia-smi -L 与 lspci,状态页 2 秒一轮不能每次都跑),`backend_preference(refresh=True)` 强制重探。
- 变体 = 独立目录,存于方案 `LlamaVariants`;激活切换 = 切 `LlamaDir`(运行中禁切);
  旧配置自动迁移"标准 llama.cpp"。
- 仓库链接解析(f3374cf 最终算法):主页/.git/tree/releases 深链/裸 owner/repo。
- 资产按显卡挑后端(52d1f36 Linux 化,已按 b11960 真实资产核对):
  NVIDIA=CUDA(版本最高)+ cudart 配对包(解压并入同目录),Intel=SYCL(fp16→fp32),
  AMD/默认=Vulkan → ROCm → CPU;平台 token `-bin-ubuntu-`、`.tar.gz`。
- 下载加固(d227f3c):`.part` + 原子改名 + size ±1% 对账 + 磁盘预检(3×, ≥512MB)
  + 三镜像回退;安装后 **build 硬校验**(缺失/不一致按失败,PrismML 混源事故防护);
  PrismML tag(`bNNNNN-hex`)解析与后端限制提示。
- **慢源闸门**(2026-11-29 提速同语义):开跑 8s 平均速度低于下限(默认 256KB/s,
  `LLAMADSH_DL_MIN_SPEED` 可覆盖,0=关闸)或 10s 零字节 → 弃源换下一个;全部被闸拦下时
  用实测最快的一源重试一次(不设闸,校验保留);在途下载 >1 时跳过闸门(并行分摊带宽测速失真)。

### Node 环境面板(`nodetool.py`,NodeSetup Linux 适配)
- 检测:PATH/~/.nvm/fnm/volta/snap/env;安装:npmmirror → nodejs.org 的
  node-v24-linux-x64.tar.xz → `~/.local/lib`,bin 软链 `~/.local/bin`;
  SHASUMS256 校验(取不到即换源,不做弱校验);pnpm 优先 corepack;
  81cdb3b:exe 在但 `node -v` 无输出 → 视为未知版本已安装,跳过重装。

### DSH 兼容/插件管理(compat.py 更新,2026-10-31 二次对齐)
- **插件管理器对齐 C# PluginManagerWindow**:列表列(名称/版本/状态标签/Spec 依赖
  声明/前 2 条 peer)、行内按钮及启用条件(激活=未激活;停用并锁定↔启用并解锁,带
  C# 同款确认文案;升级=Spec 非空且非 file:;豁免=不兼容且未豁免;卸载;打开目录;
  安装本地插件)、DSH 运行中互斥(升级/卸载/安装被拒——pnpm 会写 node_modules)、
  头部摘要同格式。
- **升级预检对齐**:engines.dsh + 全部 @deepseek-ai/dsh-* peer 对当前 DSH 版本的
  门禁判定(版本未知不判定);registry 最新版声明已删除依赖(concern)二次确认;
  npmmirror 回退;升级后读回实际版本 + 死 peer 依赖声明清理。
- **死依赖**(IsDshPackageDead 语义):只判 @deepseek-ai/*;全部 node_modules farm
  (含 ~/.dsh/profiles 共享 farm)未装且源码树无该 workspace 包 → 死;peer 指向死包
  → 从依赖声明自动移除(备份+原子写)。
- **锁定回写强制**(C# audit 1979):pinned_plugins.json(C# 同格式,按 profile 键控)
  中的包被网页端/市场写回 bundles 时,审计报错并自动移除(备份+保持锁定)。
- **optional peer** 不参与判定;**dsh-market disabled** 计入错误态。
- **入口注入检测/改写**(C# 3996-4950):--dump-config 行定位入口文件 → inject 数组
  服务名提取(括号配平)→ 死服务解析(logger 恒死;webRuntime→webStartup
  ≥0.2.1-alpha.1;invariants ≥0.2.0-rc.2)→ 修复只动 inject 数组内字符串;
  运行时 ctx.<服务> 访问用 JS 词法状态机(字符串/模板/注释不算命中,单遍扫描)判定
  后改名;全部先备份。
- **上游改名引用审计+重放**(C# AuditPresetRenames/RepairPresetRenames 同语义,
  2026-12-04 同步):DSH 上游删旧包发新包(preset 行 id 同步改)时,第三方插件文件里
  仍写旧名的引用被审计出(preset 声明=阻断级 Error:该 preset 每次新建会话被拒
  agent-preset/invalid)并可一键重放;闸门=「旧包已死且新包在盘」;跳过注释行/
  补丁标记行/路径式引用/名字边界不成立的出现;修复前守恒校验(输出与输入只允许差在
  token 替换上,违规即整文件回退不写盘——12-03 purge core.js 写坏事故的最后一道闸);
  preset yaml 优先扫 + 600 文件封顶 + >8MB 跳过显式报。
- 工程三件套(be42658/868253e):全部写回原子化(tmp+replace)、备份时间戳含毫秒、
  repair 入口先重审(陈旧快照防护)。
- SemverUtil(完整 caret/tilde/x/比较符/AND/||/prerelease)+ 结构化插件审计
  (peer 判定/激活态/锁定/豁免)。
- 插件管理器(WebUI 🗂):激活/停用并锁定(`pinned_plugins.json`)、版本豁免
  (`compatibility.json`,备份失败即中止)、升级预检 + registry 失败换 npmmirror、
  卸载、本地插件安装(pnpm pack);bundle 自动激活守卫(3af19b9)。

### 可靠性修复批次移植(适用项)
- 配置原子写 + 损坏留底 `.corrupt-*.bak`;启动前模型存在性 + 端口占用预检
  (不限进程名);接管 PID 进程名校验(防复用误杀);退出即清采集态(防假在线
  冻结数据);`--port[= ]` 正则;分片家族按数量选择(868253e);fmt_cmd 按 schema
  对位;git 超时后 `.git/index.lock` 自清理(81cdb3b);进程树击杀前 start_time 复检。
- **活体接管**(2026-12-04 同步,C# LiveTakeover 同决策表):DSH 在自己界面里重启
  host/自更新换进程后,5s 健康对账发现端口属主已换人 → 后台单飞身份探针(进程名→
  cmdline→HTTP 指纹,绝不在对账线程里同步探)→ 核实通过即重接(换 tracker/存状态/
  接缝行,BootId 不变客户端日志游标自然续接);面板没账时的外部 DSH/llama 实例
  同口径收编;llama 进程死亡收尾时端口上站着「另一个」llama-server 也直接接回。
  抑制窗(停止 DSH 45s / 停止 llama 30s / 启动 15s)内一律不接 —— 收尾与接管不抢跑。
  身份被拒过的 pid 只判一次(不反复探针)。
- **接管日志续接**:DSH boot 日志路径按 uid 稳定,尾随从文件尾挂回(不重放历史);
  llama 接管实例按方案里的 `--log-file` 从文件尾续(未配则如实说明无过程日志);
  llama 启动器进程退出重接时不打断 `--log-file` 尾随。
- **变体目标闸**(2026-12-03 同语义):启动器更新器内部目录(`~/.cache/llamadsh/updates`)
  与外部工具托管目录(`~/.lmstudio/extensions/backends/*`)拒绝登记为变体、拒绝作为
  更新落点(登记入口/更新入口/apply_llama_update 三层)——覆盖 LM Studio 管理的后端
  即损坏。
- **Web 就绪门控**(v1.4.5 WebReadyProbe 同语义):自动开浏览器前先 HTTP 探针
  (任何应答含 401 = 就绪;node 启动横幅 ≠ host 就绪);20s 无应答放弃并说明。
- **四级通知条**(v1.4.5 NoticeKind 同语义):info/success/warn/error(图标+配色+时长
  8/10/18/25s),旧布尔调用点兼容。

### llama 参数表(schema v13,2026-12-04 同步)
- `webui/llama_params_default.yml`(内置层)与 `llama_params.yml`(程序旁层,随包发布)
  对齐 Windows Resources/llama_params.yml v13:248 参数,对齐 llama-server
  1.1.0-dev/build 12774 的 --help 全量比对(v13:新增 ple/moe-cache-cpu-share/
  allow-unauthenticated-tools/ui-agent/connect/tts-lang 等;删除上游已移除的
  fit-print/defrag-thold 与三条废弃墓碑;KV 量化改官方口径 f8_e4m3)。
- 程序旁副本 schema 低于内置时自动升级(备份 `.bak`);Linux 启动链所需 role
  (ngl/ctx_size/cache_type_*/cpu_moe/n_cpu_moe/ubatch_size/spec_type/port/threads)
  全部在表。

### WebUI 重构(dc57df0/5778404/48a9a2f)
- 左栏 0.73*:配置文件/方案/浏览器式三标签(运行环境/参数配置/命令预览)固定不滚;
  参数页 = 过滤行固定 + 左侧子组导航(计数徽章)+ 面包屑 + 参数区独立滚动;
  运行环境页含 Node 环境卡与变体下拉;逐参数真实启动参数回显(绿=已发射/灰=预览,
  48a9a2f);命令预览页含自定义参数追加(橙色 CmdCustomPreview)。
- 右栏:运行控制(122×30 统一按钮、熔断行)+ 📊 监测(默认)/📜 运行日志。
- 细滚动条、通知条(info 8s/error 12s)、输入框超宽换行。
- 参数行两行式布局(输入行 + 独占整行的回显行,小缩进对齐勾选框);命令预览
  空配置时显示引导占位文本(不再空白)。
- 参数 UI 为状态表驱动(等价 CS _pbw/_pw):导航式渲染下未挂载子组的取值照常参与
  拼装/保存/依赖评估。

## 2026-12-05 与 Windows 侧功能对齐(逐项对账 MainWindow.xaml / 38 条路由 / CLI)

以 Windows 主窗口 XAML 的每个控件、Agent API 每条路由、CLI 每个子命令为权威清单逐条对账后补齐:

| 功能 | 入口 | 说明 |
|---|---|---|
| 🌐 局域网共享 (Llama API) | 运行环境页卡片 | 一键 `--host 0.0.0.0` / 恢复 `127.0.0.1`; API 密钥框与 `--api-key` 参数双向镜像(空=不发射); 提示行给本机 IP, 未设密钥橙色警告 |
| ⟳ 重启 Llama / ⟳ 重启 DSH | 运行控制 | 停止确认 → 等彻底退出(25s / 40s, 超时后重探真实状态) → 按当前参数重拉 |
| ⏹ 停止 Llama 二次确认 | 运行控制 | 「正在生成的内容会中断」 |
| 📷 监测页截图 | 监测摘要条 | 窗口壳 WebKit 原生快照裁剪成 PNG 存「图片」目录; 缺 `python3-gi-cairo` 或纯浏览器模式回退矢量 SVG |
| 推理状态条真语义 | 监测页 | 条只摆真实量并带语义标签(Prompt 预填充进度 / 生成配额进度 / 上下文占用), 删除写死的假进度 |
| 📦 备份 / 📥 恢复插件环境 | 维护工具 | `dshbackup.py`(移植 DshBackupService): zip + 逐文件 sha256 清单, 离线叠加恢复, 跨机(含 Windows 做的包) |
| llamadsh-cli | 命令行 | `cli.py`: 与 Windows 同名同命令(status/monitor/logs/llama/dsh/light/profiles/breaker/raw/api/quit/save/ping/token/url), 退出码 0/1/2/3 |
| API 路由 | `/api/*` | 补 `breaker`(GET 查/POST 设)、`profiles`、`profiles/use`、`dsh/status`、`llama/raw`、`dsh/backup`、`dsh/restore`、`window`、`diag`、`snapshot` |
| 模型自动填充 | 主模型输入 | alias 自动填(不覆盖手改)、分片/safetensors 提示、同目录唯一 mmproj 自动关联 |
| Node 环境三态文案 | Node 卡 | ✅/⚠️/❌ 与「⬆ 可更新」 |
| 复制诊断 | Node 卡 | 环境信息 + run/error/crash 各末 40 行(脱敏), 同 Windows BuildDiagnostics |
| 扫描本机弹窗 | 变体 | 未登记默认勾选、已登记置灰、名称去重「 (2)」、只加列表不切换当前 |
| 插件管理 | 维护工具 | 头部计数(错误/锁定停用)、忙碌态、双击行打开目录、卸载/运行中守卫文案同 Windows |

**仍为 Windows 独有(平台特性, 不适用 Linux)**: 桌面壳(Tauri)启动方式与「管理员身份」UAC 提权链、InstallScope/UAC 事实、WMI 分离启动、NVML 进程内直采、`GGML_CUDA_GRAPH_OPT` 注入、Inno 安装/单实例互斥提示框、ShellProvisioner、arcint 引擎分支。
**有意不对齐**: 托盘/关窗行为保持 Linux 侧原设计(关窗恒收进托盘、退出走托盘菜单), 不引入 Windows 的「关闭最小化到托盘」开关与关窗即退出路径。
**已知差异**: `dsh/backup` 恢复互斥锁最多等 5 秒(Windows 排队最长 20 分钟); `window show` 无控制通道, 如实拒绝。

### 2026-12-05 真机四问题修复

| 问题 | 真因 | 处理 |
|---|---|---|
| 📥 恢复 / 📦 备份插件环境一点就失败 | 请求体形状校验把所有路由的 `profile` 都当"方案对象", 而这两个路由的 `profile` 是**名字**(`"web"`) → 被挡成 400 | 形状校验按路由区分(`_PROFILE_NAME_ROUTES`); 走真 HTTP 处理器的回归断言 + 两条反向对照 |
| DSH「检查更新」只报"没有配置 git 远端" | 本机 DSH 目录是单提交、无远端的**本地源码快照**, 与上游无共同祖先, `pull --ff-only` 永远不成立 | 检查结果带 `adoptable`: 对话框给「指向上游并检查」(新路由 `update/dsh_remote`, 只 `git remote add`, 已有远端则拒绝); 识别单提交快照后更新走「对齐到上游」(工作区须完全干净 → 旧快照留 `launcher-snapshot-<hash>` 分支 → `reset --hard` 到上游 → 提示重建) |
| 检查更新转半天最后"请求超时" | 直连 GitHub 首次要抓 3 万提交的全量历史: 可能"首包一直挂"也可能"细水长流 4 分钟+"; 前端只给 30s | 直连低速守卫(20s 无进展)+ 总预算封顶 120s, 超时**整组**杀掉(`killpg`, 不留 index-pack 孤儿与半截 `tmp_pack_*`)转镜像; 前端预算 900s, 按钮置忙 |
| 变体全部显示"未安装" / 方案列表为空 | 自测把真实配置覆盖成夹具(事故, 见下) | 配置已重建; 自测的配置/状态落点整体重定向到临时家目录 + 字节级断言 |
| (预防) 配置被整份覆盖后无副本可回滚 | 保存前不留上一版 | `state.save_config` 写前留 `.bak`(对齐 CS `File.Replace(tmp, path, path + ".bak")`) |

### 2026-12-05(二) 版本管理与运行环境页: 对齐 CS `LlamaManagerWindow` / `PluginManagerWindow`

| 反馈 | 真因 | 处理 |
|---|---|---|
| 扫描到的版本不进「变体」下拉 | 前端调的是 `toolchains/add_installed`, 服务端路由是 `toolchains/variants/add_installed` → 一律 `unknown api`, 一个都登记不上 | 路由修正; 登记后按服务端现状对齐客户端的变体表(`syncVariantFields`); 自测新增"app.js 里每个 `api(\"路径\")` 都必须是已注册路由" |
| 自动检索与扫描本机看着重复、按钮挤成一团 | Linux 把安装/添加/扫描/更新/移除全塞在主页一行; CS 这些都在独立的「🗂 管理引擎版本」窗口里, 主页只有版本下拉 | 新增管理弹窗(CS `LlamaManagerWindow` 同构): 表格 + 安装新变体/添加已安装/扫描本机/检查更新/设为当前/移除 + 下载面板 + 日志, 双击行 = 设为当前 |
| 更新是否真的按每个变体 | 旧实现只认**激活**变体; 且后端取"显卡自动"(AMD → vulkan), 本机 ROCm 安装一点更新就会被 Vulkan 包覆盖 | 检查/更新按**点名的变体**(`name`); 后端以目录里实际装的为准(`detect_backend`: `libggml-hip` → rocm …), 探测不到才回落; 同一目录被多个版本登记时拒绝更新并点名 |
| 运行环境页按钮随窗宽换行还顶到最左 | `.frow` 的 `flex-wrap` | 逐卡对齐 CS `SecPath`: 卡片 + 110px 标签列 + 按钮行固定从标签列右侧起排(等高 30 / 最小宽 92), 窄窗只在缩进内换行 |
| 插件管理形态 | 每行一串小按钮 + 说明列 | 同构 CS `PluginManagerWindow`: 插件/版本/状态/依赖声明/peer 问题 + 作用于选中行的八个操作, 操作后原地刷新 |
| 重建 DSH 完不完成都不启动 | 调的是 `dsh/rebuild`(不启动), 提示却写会重启 | 同 CS: 调 `dsh/rebuild_and_start`, 重建后自动启动 |

**仍为 Windows 独有**: ArcInt 引擎变体(`EngineKind=arcint`, Intel Arc + WSL2 启动模板)、🖥 桌面壳(Tauri)启动方式与 `ComboDshFront`、`ChkMinimizeToTray`(托盘行为保持 Linux 原设计)。

## 与 Windows 版的有意差异

| Windows | Linux |
|---|---|
| 托盘/最小化 | 服务端常驻天然替代;窗口尺寸不适用 |
| NVML DLL / LibreHardwareMonitor / gputemp | nvidia-smi 按卡查询 / sysfs+hwmon / lm-sensors 语义 |
| MSI 静默装 Node + UAC + Authenticode | tarball + SHASUMS256,免 root |
| `-bin-win-*.zip` + cudart zip 配对 | `-bin-ubuntu-*.tar.gz` + cudart tarball 并入 |
| exe 文件锁占用检测 | 进程/端口检测 |
| Authenticode 验签 | 不适用(略) |
| 编辑命令为就地编辑 | 模态编辑自定义参数(仅追加语义不变) |
| WMI 分离启动 | setsid 会话分离 + 日志尾随 |
| 身份判定读命令行(WMI 读不到提权进程的命令行) | 身份判定读 `/proc/<pid>/cmdline`(只对同 uid 可读) |
| 提权 runas 读游戏内存 | sudo -n 选项(默认关) |
| 内置 `cli` 子命令(`llamadsh-cli.exe`) | 同名同命令:`llamadsh-cli <命令>` / `python3 cli.py <命令>` / `python3 main.py cli <命令>`(`cli.py`,stdout 一行 JSON,退出码 0/1/2/3 同义);`window` 恒返回业务失败 |
| Agent 接口可禁用(`LLAMADSH_AGENT_DISABLE=1`) | 不可禁用:这个 HTTP 服务就是主窗口本身(`agent.json` 里 `enabled` 恒为 true) |

DSH 兼容服务中的入口注入改写(词法机)、死依赖全量扫描为精简实现;semver peer
判定/激活守卫/锁定/豁免/升级链为完整移植。

## 数据文件(与原版同名同格式,JSON 可互导)

- `~/Documents/LlamaDSH_Launcher_config.json` — 方案(ProfileConfig,含
  LlamaVariants/ActiveLlamaVariant/CustomArgs/VramMeasured*)
- `~/.llamadsh_config_path.json`、`~/.dsh_launcher_state.json`、`~/.llamadsh_dsh_build.json`
- `~/.llamadsh/params_override.yml`(override 层支持 subgroup/offValue/offFlag/wide)
- `~/.dsh/pinned_plugins.json`、`~/.dsh/profiles/web/{package.json,compatibility.json,…}`
- `~/.dsh_launcher_logs/{info,run,error,crash}.log`(单文件超过 4 MiB 滚动出 `.1/.2/.3`,共保留
  3 份历史,`.1` 最新);`agent.json`(0600,端口+token+enabled,
  与 Windows 同字段)、`~/.dsh_launcher_token`(0600,旧版纯文本 token,向后兼容)
- DSH 的分离启动全量输出在 `$TMPDIR/llamadsh-<uid>/dsh_boot.log`(0700 私有命名空间);
  界面日志里被折叠成"已隐藏 N 行非日志内容"的那些行,汇总行会指名这份文件,全文在里面
- llama.cpp 变体建议目录:`~/llama.cpp-<owner>`(与现有目录并排);更新临时:
  `~/.cache/llamadsh/updates`

## 测试

引擎(schema/off 语义/分片家族/GGUF 扩展/张量表/SWA/线性注意力/FA 回退)、
llapimon(13 正则状态机/差分/OOM 检测)、toolchain(链接解析/资产挑选/tag 正则)、
semver 全部有单元测试;服务端经 API 端到端验证(bootstrap/preview/monitor/变体/
Node/插件审计/启动确认链/端口占用);WebUI 经浏览器黑盒验证(标签切换/导航/
过滤/回显绿灰/off 联动/自定义参数/通知条/变体与 Node 面板),布局经几何校验
(本轮 IAB 截图通道超时,以 DOM+几何证据替代,见 `gui-test-screenshots/` 历史截图)。

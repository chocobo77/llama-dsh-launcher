/* LlamaDSH Launcher(Linux 复刻版)前端逻辑 — 2026-10 同步版。
 * 复刻 MainWindow.xaml 终版交互: 左栏三标签(运行环境/参数配置/命令预览) +
 * 右栏运行控制 + 监测页(Strata 风格)/运行日志 + 逐参数回显 + 通知条。 */
"use strict";

const $ = (id) => document.getElementById(id);
let SCHEMA = { groups: [], params: [] };
let CFG = { Profiles: {}, CurrentProfile: "默认方案" };
let PROF = null;
let LOG_AFTER = 0, LOG_LINES = [], LOG_BOOT = "";
let CFG_DIR = "";
let FLAG_ARGS = {};          // 逐参数发射片段(preview 下发)
let LAST_TOTAL_EVENTS = -1;  // 事件流增量指纹(4bf9416: 单调序号)
let MON_TAB = "mon";
// 轮询 in-flight 保护: 上一轮未返回则跳过本轮(服务卡顿时请求/线程不堆积)
const POLL_INFLIGHT = {};
function pollGuard(name, fn) {
  if (POLL_INFLIGHT[name]) return;
  POLL_INFLIGHT[name] = true;
  Promise.resolve().then(fn).catch(() => {}).finally(() => { POLL_INFLIGHT[name] = false; });
}
let NAV_SEL = null;          // {grp, sub}
/* 参数 UI 状态表(等价 CS _pbw/_pw 控件字典): 导航式渲染下只有当前子组挂载 DOM,
 * collect/apply/依赖评估一律读写状态表, DOM 仅作展示层 */
const UI_BOOL = {};   // flag -> bool
const UI_VAL = {};    // flag -> {Enabled, Value}

function initState() {
  for (const d of SCHEMA.params) {
    if (d.hidden || d.flag === "model" || d.flag === "model-draft") continue;
    if (d.type === "Bool") {
      UI_BOOL[d.flag] = d.default === "true";
    } else {
      UI_VAL[d.flag] = { Enabled: !!d.enabled, Value: d.default || "" };
    }
  }
}
const GIB = 1073741824;

async function api(path, body, timeoutMs = 12000) {
  let r;
  try {
    r = await fetch("/api/" + path, {
      method: "POST", headers: { "Content-Type": "application/json", "X-Auth": window.__DSH_TOKEN || "" },
      body: JSON.stringify(body || {}),
      signal: AbortSignal.timeout(timeoutMs)   // 服务卡顿时请求不无限挂起
    });
  } catch (ex) {
    // 浏览器中止的原文案是 "signal timed out": 直接显示等于没说明, 用户只会再点一次。
    // 上游查询这类慢调用由调用方带更大的 timeoutMs(与服务端预算同量级), 这里只负责说清。
    if (ex && ex.name === "TimeoutError") {
      throw new Error(`请求 ${path} 超过 ${Math.round(timeoutMs / 1000)}s 未完成(网络候选都慢?), 可稍后重试`);
    }
    throw ex;
  }
  const j = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(j.error || r.status);
  return j;
}

/* ================================ 模态框 ================================ */
let _modalCurrent = null;
const _modalStack = [];
function showModal(args0) {
  return new Promise((resolve0) => {
    const ov = $("overlay");
    if (ov.classList.contains("show") && _modalCurrent) {
      _modalStack.push(_modalCurrent);  // 可嵌套: 浏览…等子弹窗压栈外层现场, 关闭时恢复
    }
    const render = (e) => {
      _modalCurrent = e;
      const { title, body = "", buttons = [], extra = null, wide = false } = e.args;
      $("modal").classList.toggle("wide", !!wide);   // 引擎管理弹窗要表格+按钮+日志, 用宽版
      $("modalTitle").textContent = title;
      $("modalBody").innerHTML = body;
      const bx = $("modalExtra");
      bx.innerHTML = "";
      if (extra) bx.appendChild(extra);
      const bb = $("modalBtns");
      bb.innerHTML = "";
      for (const b of buttons) {
        const el = document.createElement("button");
        el.textContent = b.label;
        if (b.cls) el.className = b.cls;
        el.onclick = () => {
          const prev = _modalStack.pop();
          if (prev) render(prev); else ov.classList.remove("show");
          e.resolve(b.value);
        };
        bb.appendChild(el);
      }
      ov.classList.add("show");
    };
    render({ args: args0, resolve: resolve0 });
  });
}
const mEsc = (s) => String(s ?? "").replace(/&/g, "&amp;").replace(/</g, "&lt;")
  .replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&#39;");

/* ================================ 通知条 ================================= */
/* 四级通知(v1.4.5 NoticeKind 同语义): info/success/warn/error。
   第二参兼容旧布尔(true=error, false=info), 也接受级别字符串; 时长对齐 Windows
   (info 8s / success 10s / warn 18s / error 25s) —— warn/error 不是"出错了"而是
   "需要你看一眼", 停留时间必须够读完。 */
const NOTICE_KINDS = {
  info:    { icon: "ℹ", cls: "",        ms: 10000 },   /* CS: 10/10/18/25 */
  success: { icon: "✓", cls: "success", ms: 10000 },
  warn:    { icon: "⚠", cls: "warn",    ms: 18000 },
  error:   { icon: "✕", cls: "error",   ms: 25000 },
};
let noticeTimer = null;
function showNotice(text, kind) {
  let k = "info";
  if (kind === true) {
    k = "error";                       // 旧布尔调用点兼容: true=error
  } else if (typeof kind === "string" && NOTICE_KINDS[kind]) {
    k = kind;                          // false/undefined/null/未知级别 → info
  }
  if (text === undefined || text === null || String(text).trim() === "") {
    text = k === "error" ? "(操作失败,详情见运行日志)" : "已完成";
  }
  const def = NOTICE_KINDS[k];
  $("noticeText").textContent = String(text);
  const bar = $("noticeBar");
  const icon = $("noticeIcon");
  if (icon) icon.textContent = def.icon;
  bar.classList.remove("success", "warn", "error");
  if (def.cls) bar.classList.add(def.cls);
  bar.classList.add("show");
  clearTimeout(noticeTimer);
  noticeTimer = setTimeout(() => bar.classList.remove("show"), def.ms);
}

/* ============================ 目录/文件浏览 ============================= */
async function browsePicker(mode) {
  let cur = null, sel = null;
  const box = document.createElement("div");
  box.innerHTML = `<input type="text" id="browserPath"><div id="browser"></div>
    <div class="tiny" id="browserSel" style="margin-top:4px"></div>`;
  const list = box.querySelector("#browser");
  const pathIn = box.querySelector("#browserPath");
  const selInfo = box.querySelector("#browserSel");
  async function load(p) {
    const r = await api("browse", { path: p }, 30000);   // 大目录(网络盘)扫描可能要好几秒
    if (r.error) { selInfo.textContent = r.error; return; }
    cur = r.path; sel = null; selInfo.textContent = "";
    pathIn.value = cur;
    list.innerHTML = "";
    if (r.files_truncated) {
      const t = document.createElement("div");
      t.className = "tiny"; t.textContent = "⚠ 文件过多,仅显示前 500 个(可用上方路径框直接输入)";
      list.appendChild(t);
    }
    for (const root of r.roots || []) {
      const d = document.createElement("div");
      d.className = "item dir"; d.textContent = "⌂ " + root;
      d.onclick = () => load(root);
      list.appendChild(d);
    }
    const up = document.createElement("div");
    up.className = "item dir"; up.textContent = "↩ ..";
    up.onclick = () => load(cur.replace(/\/[^/]*$/, "") || "/");
    list.appendChild(up);
    for (const dname of r.dirs) {
      const d = document.createElement("div");
      d.className = "item dir"; d.textContent = "📁 " + dname;
      d.onclick = () => load(cur.replace(/\/$/, "") + "/" + dname);
      list.appendChild(d);
    }
    for (const f of r.files || []) {
      const isTgz = /\.(tgz|tar\.gz)$/i.test(f.name);
      if (mode === "dir") continue;
      if (mode === "plugin_src" && !isTgz) continue;
      const d = document.createElement("div");
      d.className = "item";
      const sz = f.size > 1073741824 ? (f.size / GIB).toFixed(2) + " GB"
        : (f.size / 1048576).toFixed(1) + " MB";
      d.innerHTML = `<span>${isTgz ? "📦" : "📄"} ${mEsc(f.name)}</span><span class="tiny">${sz}</span>`;
      d.onclick = () => {
        list.querySelectorAll(".item").forEach(x => x.classList.remove("sel"));
        d.classList.add("sel");
        sel = cur.replace(/\/$/, "") + "/" + f.name;
        selInfo.textContent = "已选: " + sel;
      };
      list.appendChild(d);
    }
  }
  pathIn.addEventListener("keydown", (e) => { if (e.key === "Enter") load(pathIn.value); });
  await load("");
  const v = await showModal({
    title: mode === "plugin_src" ? "选择插件包(.tgz)或插件目录" : "选择文件 / 目录",
    body: mode === "plugin_src" ? "选中一个 .tgz 文件后点确定;或直接点「选择当前目录」安装目录形态的插件。" : "",
    extra: box,
    buttons: [{ label: "取消", value: null },
      { label: mode === "dir" ? "选择当前目录" : "确定", cls: "primary", value: "__ok__" },
      ...(mode === "plugin_src" ? [{ label: "选择当前目录", value: "__dir__" }] : [])]
  });
  if (v === null) return null;
  if (v === "__dir__") return cur;
  if (mode === "dir") return cur;
  return sel || pathIn.value;
}

/* ============================== 方案编辑 ================================ */
function collectProfile() {
  const bp = {}, vp = {};
  for (const d of SCHEMA.params) {
    if (d.hidden || d.flag === "model" || d.flag === "model-draft") continue;
    if (d.type === "Bool") {
      bp[d.flag] = !!UI_BOOL[d.flag];
    } else {
      const rec = UI_VAL[d.flag] || { Enabled: false, Value: "" };
      vp[d.flag] = { Enabled: !!rec.Enabled, Value: String(rec.Value ?? "").trim() };
    }
  }
  // 以现有方案为底(保留 LlamaVariants/ActiveLlamaVariant/CustomArgs/VramMeasured* 等
  // 服务器侧字段), UI 管理的字段覆盖其上
  const base = (typeof PROF === "object" && PROF) ? JSON.parse(JSON.stringify(PROF)) : {};
  return Object.assign(base, {
    ModelPath: $("inModel").value.trim(), MtpPath: $("inMtp").value.trim(),
    MmprojPath: $("inMmproj").value.trim(), MmprojUrl: $("inMmprojUrl").value.trim(),
    NoMmprojOffload: $("chkNoMmprojOffload").checked,
    LlamaDir: $("inLlamaDir").value.trim(), DshDir: $("inDshDir").value.trim(),
    DshMode: parseInt($("comboDshMode").value) || 0,
    DshAdminMode: $("chkDshAdmin").checked,
    MinimizeToTray: false,
    BoolParams: bp, ValueParams: vp,
    VramBreakerEnabled: $("chkBreaker").checked,
    VramBreakerType: parseInt($("comboBreakerType").value) || 0,
    VramBreakerValue: parseFloat($("txtBreakerVal").value) || 90,
    LlamaBackend: $("comboBackend").value,
  });
}

/* 界面方式(桌面壳 / Web): 真源在服务端方案字段 DshOpenVia, 仅影响启动/重启 DSH 后的
   自动打开; 手动打开走「打开 Web」「打开桌面壳」两个固定通道按钮, 不受本选择影响
   (按钮标签恒定——选着桌面壳却显示「打开 Web」或反之都会误导)。回写失败把选择器
   拨回已生效值, 不让 UI 与服务端失配。 */
let _dshOpenViaApplied = "shell";
function applyDshOpenViaUi(via) {
  via = via === "web" ? "web" : "shell";
  _dshOpenViaApplied = via;
  const sel = $("selDshOpenVia");
  if (sel && sel.value !== via) sel.value = via;
}

function applyProfile(p) {
  applyDshOpenViaUi(p.DshOpenVia);
  $("inModel").value = p.ModelPath || ""; $("inMtp").value = p.MtpPath || "";
  $("inMmproj").value = p.MmprojPath || ""; $("inMmprojUrl").value = p.MmprojUrl || "";
  $("chkNoMmprojOffload").checked = !!p.NoMmprojOffload;
  $("inLlamaDir").value = p.LlamaDir || ""; $("inDshDir").value = p.DshDir || "";
  $("comboDshMode").value = String(p.DshMode || 0);
  $("chkDshAdmin").checked = !!p.DshAdminMode;
  $("chkBreaker").checked = !!p.VramBreakerEnabled;
  $("comboBreakerType").value = String(p.VramBreakerType || 0);
  $("txtBreakerVal").value = p.VramBreakerValue ?? 90;
  $("comboBackend").value = (p.LlamaBackend || "").toLowerCase();
  for (const d of SCHEMA.params) {
    if (d.hidden || d.flag === "model" || d.flag === "model-draft") continue;
    if (d.type === "Bool") {
      const on = (p.BoolParams || {})[d.flag];
      UI_BOOL[d.flag] = on === undefined ? d.default === "true" : !!on;
    } else {
      const rec = (p.ValueParams || {})[d.flag];
      UI_VAL[d.flag] = rec
        ? { Enabled: !!rec.Enabled, Value: rec.Value ?? "" }
        : { Enabled: !!d.enabled, Value: d.default || "" };
    }
  }
  renderCurrentSubgroup();
  updateCustomPreview();
  depEval();
  updateArgEcho();
  syncLanPanel();
}

/* --------------------------- 局域网共享(CS LanShare 同语义) --------------------------- */
let _syncingLanKey = false;
function lanSharedNow() {
  const d = SCHEMA.params.find(x => x.role === "host");
  return !!d && !!UI_VAL["host"]?.Enabled && String(UI_VAL["host"].Value).trim() === "0.0.0.0";
}
function llamaPortNow() { return String(UI_VAL["port"]?.Value || "1234").trim(); }
function syncLanPanel() {
  const btn = $("btnLanShare"), keyIn = $("inLanApiKey"), hint = $("lblLanHint");
  if (!btn || !keyIn || !hint) return;
  const shared = lanSharedNow();
  btn.textContent = shared ? "⏹ 停止共享" : "🌐 共享到局域网";
  btn.classList.toggle("on", shared);
  const kd = SCHEMA.params.find(x => x.flag === "api-key");
  let key = "";
  if (kd && UI_VAL["api-key"]?.Enabled) key = String(UI_VAL["api-key"].Value || "");
  _syncingLanKey = true;
  try { if (keyIn.value !== key) keyIn.value = key; } finally { _syncingLanKey = false; }
  const port = llamaPortNow();
  const ip = (LAST_STATUS && LAST_STATUS.lan_ip) || "127.0.0.1";
  if (shared) {
    hint.textContent = "✅ 已共享（重启 Llama 后生效）：局域网设备用 http://" + ip + ":" + port +
      "/v1 （OpenAI 兼容）访问" + (key.length === 0
        ? "；⚠ 未设 API 密钥——同网段任何设备无需认证即可调用，建议上方填写" : "；已启用 API 密钥认证");
    hint.className = "ehint flush last " + (key.length === 0 ? "warn" : "ok");
  } else {
    hint.textContent = "当前仅本机可访问（http://127.0.0.1:" + port + "）。点右上「共享到局域网」= llama.cpp --host 0.0.0.0（重启 Llama 后生效）";
    hint.className = "ehint flush last";
  }
}
async function lanShareToggle() {
  if (!SCHEMA.params.find(x => x.role === "host")) {
    showNotice("参数面板缺 host 参数（llama_params.yml 版本过旧），无法切换。", "error"); return;
  }
  const turnOn = !lanSharedNow();
  UI_VAL["host"] = { Enabled: true, Value: turnOn ? "0.0.0.0" : "127.0.0.1" };
  if (turnOn) {
    logLine("--- [局域网] 已共享 llama API（--host 0.0.0.0）。同网段设备用 http://<本机IP>:" + llamaPortNow() + " 访问（OpenAI 兼容 /v1）；建议设置 API 密钥 ---");
    if (llamaBusyNow()) showNotice("已共享，重启 Llama 生效。务必设置 API 密钥。", "warn");
  } else {
    logLine("--- [局域网] 已恢复仅本机访问（127.0.0.1）---");
    if (llamaBusyNow()) showNotice("已恢复仅本机访问，重启 Llama 后生效。");
  }
  renderCurrentSubgroup();
  syncLanPanel();
  schedulePreview();
}
function lanKeyChanged() {
  if (_syncingLanKey) return;
  // 空值 = 取消勾选(不再发射 --api-key); 有值 = 勾选并镜像进参数控件
  UI_VAL["api-key"] = { Enabled: $("inLanApiKey").value.length > 0, Value: $("inLanApiKey").value };
  renderCurrentSubgroup();
  syncLanPanel();
  schedulePreview();
}

function renderCurrentSubgroup() {
  if (!NAV_SEL) return;
  const entry = NAV_INDEX.find(x => x.g.id === NAV_SEL.grp && x.sub === NAV_SEL.sub);
  if (entry) {
    const host = $("paramContent");
    host.innerHTML = "";
    for (const d of entry.items) buildParamRow(d, host);
  }
}

const cssId = (s) => s.replace(/[^a-zA-Z0-9_-]/g, "_");

/* ------------------- 参数导航(组→子组)与渲染 ------------------- */
function buildNav() {
  const host = $("paramNavPanel");
  host.innerHTML = "";
  const navIndex = [];
  for (const g of SCHEMA.groups) {
    const params = SCHEMA.params.filter(p => p.group === g.id && !p.hidden);
    if (!params.length) continue;
    const gt = document.createElement("div");
    gt.className = "navGrpTitle";
    gt.textContent = g.title;
    host.appendChild(gt);
    const bySub = new Map();
    for (const d of params) {
      const k = d.subgroup || "";
      if (!bySub.has(k)) bySub.set(k, []);
      bySub.get(k).push(d);
    }
    for (const [sub, items] of bySub) {
      const item = document.createElement("div");
      item.className = "navItem";
      const label = sub || "其它";
      item.innerHTML = `<span>${mEsc(label)}</span><span class="navBadge">${items.length}</span>`;
      item.onclick = () => selectSubgroup(g, sub, items);
      item.dataset.key = g.id + "|" + sub;
      host.appendChild(item);
      navIndex.push({ g, sub, items, el: item });
    }
  }
  NAV_INDEX = navIndex;
  if (navIndex.length) selectSubgroup(navIndex[0].g, navIndex[0].sub, navIndex[0].items);
}
let NAV_INDEX = [];

function selectSubgroup(g, sub, items) {
  NAV_SEL = { grp: g.id, sub };
  document.querySelectorAll(".navItem").forEach(x =>
    x.classList.toggle("active", x.dataset.key === g.id + "|" + sub));
  const label = sub || "其它";
  // 层级化面包屑: 组名(一级, accent 加粗) ▸ 子组(二级, 亮色) · 计数(弱色, 靠右)
  $("paramBreadcrumb").innerHTML =
    `<span class="bcGrp">${mEsc(g.title)}</span><span class="bcSep">▸</span>` +
    `<span class="bcSub">${mEsc(label)}</span><span class="bcCnt">${items.length} 个参数</span>`;
  const host = $("paramContent");
  host.innerHTML = "";
  for (const d of items) buildParamRow(d, host);
  depEval();
  updateArgEcho();
}


function buildParamRow(d, container) {
  const row = document.createElement("div");
  row.className = "prow" + (d.wide ? " wide" : "");
  row.id = "pr_" + cssId(d.flag);
  /* CS RowTipText 同口径: 旗标名 + 说明(依赖覆盖处 pr_ 的 disabled 分支同样带旗标) */
  const tip = "--" + d.flag + (d.tooltip ? "\n" + d.tooltip : "") + (d.deprecated ? "\n⚠ 已废弃" : "");
  if (d.type === "Bool") {
    const on = UI_BOOL[d.flag];
    row.innerHTML = `<span><input type="checkbox" id="pb_${cssId(d.flag)}"${on ? " checked" : ""}></span>
      <span class="plabel" title="${mEsc(tip)}">${mEsc(d.label)}</span>`;
    const cb = row.querySelector("input");
    cb.addEventListener("change", () => { UI_BOOL[d.flag] = cb.checked; depEval(); schedulePreview(); });
    const echo = document.createElement("div");
    echo.className = "argEcho boolEcho";
    echo.id = "ae_" + cssId(d.flag);
    row.appendChild(echo);
  } else {
    const rec = UI_VAL[d.flag] || { Enabled: false, Value: d.default || "" };
    row.innerHTML = `<span><input type="checkbox" id="pe_${cssId(d.flag)}"${rec.Enabled ? " checked" : ""}></span>
      <span class="plabel" title="${mEsc(tip)}">${mEsc(d.label)}</span><span id="pw_${cssId(d.flag)}" style="flex:1;display:flex"></span>`;
    const wrap = row.querySelector("#pw_" + cssId(d.flag));
    let inp;
    if (d.type === "Combo" && (d.options || []).length) {
      inp = document.createElement("select");
      for (const o of d.options) {
        const op = document.createElement("option"); op.value = o; op.textContent = o;
        inp.appendChild(op);
      }
      inp.value = rec.Value || d.default || (d.options[0] || "");
    } else {
      inp = document.createElement("input");
      inp.type = "text";
      inp.value = rec.Value ?? (d.default || "");
      inp.classList.add("wrap");
    }
    inp.id = "pv_" + cssId(d.flag);
    inp.title = mEsc(tip);
    inp.addEventListener("input", () => { UI_VAL[d.flag].Value = inp.value.trim(); depEval(); schedulePreview(); });
    inp.addEventListener("change", () => { UI_VAL[d.flag].Value = inp.value.trim(); depEval(); schedulePreview(); });
    wrap.appendChild(inp);
    const en = row.querySelector("#pe_" + cssId(d.flag));
    en.addEventListener("change", () => { UI_VAL[d.flag].Enabled = en.checked; depEval(); schedulePreview(); });
    const echo = document.createElement("div");
    echo.className = "argEcho";
    echo.id = "ae_" + cssId(d.flag);
    row.appendChild(echo);
  }
  container.appendChild(row);
}

/* --------------------- 参数过滤 --------------------- */
function applyParamFilter() {
  const q = ($("inputParamFilter").value || "").trim().toLowerCase();
  $("btnClearParamFilter").style.display = q ? "" : "none";
  const matches = (d) => !q
    || d.flag.toLowerCase().includes(q)
    || (d.label || "").toLowerCase().includes(q)
    || (d.subgroup || "").toLowerCase().includes(q)
    || (d.tooltip || "").toLowerCase().includes(q);
  const host = $("paramContent");
  if (q) {
    // 过滤模式: 跨分类命中列表
    const hits = SCHEMA.params.filter(d => !d.hidden && matches(d));
    const cats = new Set(hits.map(d => d.group));
    $("paramBreadcrumb").innerHTML =
      `🔍 "${mEsc(q)}" · 命中 ${hits.length} 个参数 / ${cats.size} 个分类`;
    host.innerHTML = "";
    if (!hits.length) {
      host.innerHTML = `<div class="filterHit" style="opacity:.6">没有匹配 "${mEsc(q)}" 的参数</div>`;
      return;
    }
    for (const d of hits) {
      const div = document.createElement("div");
      div.className = "filterHit";
      div.innerHTML = `<b>${mEsc(d.label)}</b> <code>${mEsc(d.flag)}</code>
        <span class="fhit-sub">· ${mEsc(groupTitle(d.group))}${d.subgroup ? " ▸ " + mEsc(d.subgroup) : ""}</span>`;
      div.onclick = () => { jumpToParam(d); };
      host.appendChild(div);
    }
    return;
  }
  // 非过滤: 回到当前导航选择
  const cur = NAV_INDEX.find(x => NAV_SEL && x.g.id === NAV_SEL.grp && x.sub === NAV_SEL.sub);
  if (cur) selectSubgroup(cur.g, cur.sub, cur.items);
}

function groupTitle(gid) {
  const g = SCHEMA.groups.find(x => x.id === gid);
  return g ? g.title : gid;
}

function jumpToParam(d) {
  const entry = NAV_INDEX.find(x => x.g.id === d.group && x.sub === (d.subgroup || ""));
  if (entry) selectSubgroup(entry.g, entry.sub, entry.items);
  const el = $("pr_" + cssId(d.flag));
  if (el) {
    el.scrollIntoView({ block: "center" });
    el.style.outline = "1px solid var(--accent)";
    setTimeout(() => { el.style.outline = ""; }, 1200);
  }
}

/* --------------------- 依赖评估(EvaluateDepUI 复刻) --------------------- */
function isOn(d) {
  if (d.type === "Bool") return !!UI_BOOL[d.flag];
  const rec = UI_VAL[d.flag] || {};
  return !!rec.Enabled && String(rec.Value ?? "").trim().length > 0;
}
function effVal(d) {
  if (d.type === "Bool") return UI_BOOL[d.flag] ? "true" : "false";
  const rec = UI_VAL[d.flag] || {};
  const en = !!rec.Enabled, v = String(rec.Value ?? "").trim();
  if (en && v.length) return v;
  return d.offValue || d.default || "";
}
function ruleMet(r) {
  const d = SCHEMA.params.find(p => p.flag === r.flag);
  if (!d) return true;
  const op = r.op || "enabled";
  if (op === "enabled") return isOn(d);
  if (op === "disabled") return !isOn(d);
  const a = parseFloat(effVal(d)), b = parseFloat(r.value);
  let c;
  if (!isNaN(a) && !isNaN(b)) c = a === b ? 0 : (a < b ? -1 : 1);
  else c = (effVal(d) < r.value ? -1 : effVal(d) > r.value ? 1 : 0);
  return { "==": c === 0, "!=": c !== 0, ">": c > 0, "<": c < 0, ">=": c >= 0, "<=": c <= 0 }[op] ?? true;
}
function requiresOk(d) {
  if (!d.requires || !d.requires.length) return true;
  return d.requires.every(ruleMet);
}
function depEval() {
  for (const d of SCHEMA.params) {
    if (d.hidden || !d.implies || !isOn(d)) continue;
    for (const t of d.implies) {
      // 状态表优先: collectProfile 读的是 UI_BOOL/UI_VAL, 只改 DOM checked 会被采数漏掉;
      // 目标参数不在当前子组(DOM 未挂载)时状态表更新照样生效
      const td = SCHEMA.params.find((p) => p.flag === t);
      if (!td) continue;
      if (td.type === "Bool") {
        UI_BOOL[td.flag] = true;
        const tb = $("pb_" + cssId(t));
        if (tb) tb.checked = true;
      } else {
        const rec = UI_VAL[td.flag] || (UI_VAL[td.flag] = { Enabled: false, Value: td.default || "" });
        rec.Enabled = true;
        const te = $("pe_" + cssId(t));
        if (te) te.checked = true;
      }
    }
  }
  for (const d of SCHEMA.params) {
    if (d.hidden || !d.requires || !d.requires.length) continue;
    const ok = requiresOk(d);
    const row = $("pr_" + cssId(d.flag));
    if (row) {
      row.classList.toggle("dep-off", !ok);
      const why = d.requires.map(r => describeRule(r)).join(" 且 ");
      for (const id of ["pb_" + cssId(d.flag), "pe_" + cssId(d.flag), "pv_" + cssId(d.flag)]) {
        const el = $(id); if (el) { el.disabled = !ok; el.title = ok ? (d.tooltip || "") : (d.tooltip || "") + "\n⚠ 前置未满足: " + why; }
      }
    }
  }
}
const describeRule = (r) => (r.op === "enabled" ? `--${r.flag} 已启用` :
  r.op === "disabled" ? `--${r.flag} 已停用` : `--${r.flag} ${r.op} ${r.value}`);

/* ------------------- 逐参数真实启动参数回显(48a9a2f) ------------------- */
function updateArgEcho() {
  // 只遍历当前挂载的回显行(导航式渲染下其余子组本就不在 DOM)
  const byId = {};
  for (const d of SCHEMA.params) byId[cssId(d.flag)] = d;
  for (const el of document.querySelectorAll(".argEcho")) {
    const d = byId[el.id.slice(3)];
    if (!d) continue;
    const emitted = FLAG_ARGS[d.flag];
    if (emitted && emitted.length) {
      el.textContent = emitted.join(" ");
      el.classList.add("on");
    } else {
      const ok = requiresOk(d);
      let txt;
      if (d.type === "Bool") {
        txt = d.offFlag && !ok ? "" : "--" + d.flag;
      } else {
        const v = effVal(d);
        txt = "--" + d.flag + (v ? " " + v : "");
      }
      el.textContent = txt;
      el.classList.remove("on");
    }
  }
}

/* ============================== 命令预览 ================================ */
let previewTimer = null, previewSeq = 0;
function schedulePreview() {
  clearTimeout(previewTimer);
  previewTimer = setTimeout(refreshPreview, 300);
}
async function refreshPreview() {
  const seq = ++previewSeq;   // 乱序保护: 旧响应不得覆盖新结果(estimate 走子进程, 延迟真实存在)
  try {
    const r = await api("preview", { profile: collectProfile() }, 20000);
    if (seq !== previewSeq) return;
    $("cmdPreview").value = r.fmt_cmd || "";
    FLAG_ARGS = r.flag_args || {};
    updateArgEcho();
  } catch (e) {
    if (seq === previewSeq) $("cmdPreview").value = "Error:" + e.message;
  }
}

/* ------------------- 自定义参数(仅追加) ------------------- */
function updateCustomPreview() {
  const args = (PROF && PROF.CustomArgs) || [];
  const el = $("cmdCustomPreview");
  if (args.length) {
    el.style.display = "";
    el.textContent = "+ " + args.join(" ");
    $("btnCancelCmd").style.display = "";
  } else {
    el.style.display = "none";
    $("btnCancelCmd").style.display = "none";
  }
}
async function editCustomArgs() {
  const box = document.createElement("div");
  const cur = (PROF && PROF.CustomArgs || []).join("\n");
  box.innerHTML = `<div class="tiny" style="margin-bottom:6px">每行一条,原样追加到命令行末尾(示意 --x=y 或位置参数):</div>
    <textarea id="customArgs" class="mono" style="width:100%;height:120px;resize:vertical">${mEsc(cur)}</textarea>`;
  const v = await showModal({
    title: "✏ 编辑命令(仅追加自定义参数)", body: "", extra: box,
    buttons: [{ label: "取消", value: null }, { label: "保存", cls: "primary", value: "__ok__" }]
  });
  if (v !== "__ok__") return;
  PROF.CustomArgs = box.querySelector("#customArgs").value.split("\n")
    .map(s => s.trim()).filter(Boolean);
  CFG.Profiles[CFG.CurrentProfile] = PROF;
  updateCustomPreview();
  refreshPreview();
}

/* ================================ 日志 ================================== */
async function pollLogs() {
  try {
    const r = await api("logs", { after: LOG_AFTER });
    // 游标 seq 每次服务端重启都从 1 重来: 手上的 after 会永远大于新的 seq_last,
    // 于是日志面板静默冻结(看不出是没日志还是收不到了)。boot 变了或 gap=true
    // 都表示游标作废, 归零重收并清掉面板, 免得把旧内容再堆一份。
    if ((r.boot && r.boot !== LOG_BOOT) || r.gap) {
      LOG_BOOT = r.boot || "";
      LOG_AFTER = 0;
      LOG_LINES = [];
      $("logArea").value = "";
      return;
    }
    if (r.lines && r.lines.length) {
      LOG_AFTER = r.after;
      for (const l of r.lines) LOG_LINES.push((l.level && l.level !== "INFO") ? ("[" + l.level + "] " + l.text) : l.text);
      if (LOG_LINES.length > 4000) LOG_LINES = LOG_LINES.slice(-3500);
      $("logArea").value = LOG_LINES.join("\n");
      if ($("chkAutoScroll").checked) { $("logArea").scrollTop = $("logArea").scrollHeight; }
    }
  } catch (e) { /* ignore */ }
}

/* ============================ 服务状态轮询 ============================== */
function setStatus(el, st) {
  const map = {
    running: ["运行中", "st-run"], running_admin: ["运行中(提权)", "st-run"],
    taken_over: ["接管运行中", "st-run"], starting: ["启动中...", "st-start"],
    rebuilding: ["🔨 Rebuilding...", "st-start"], stopped: ["已停止", "st-stop"],
    restarting: ["重启中…", "st-start"], stopping: ["停止中...", "st-start"],
    failed: ["启动失败", "st-fail"], crashed: ["启动失败/崩溃", "st-fail"],
    // 进程还在(杀不掉, 常见于以 root 启动): 不能显示成"已停止", 也不能点亮 Start
    stop_failed: ["⚠ 停止失败(进程仍在)", "st-fail"],
  };
  const [t, c] = map[st] || map.stopped;
  el.className = "status " + c;
  // 图标是固定 img(与托盘 logo 同源, mask 随状态类染色); 文字只写尾部文本节点——
  // textContent 会连 img 一起抹掉(2026-12-07 状态行图标同步托盘改造)。
  if (el.lastChild && el.lastChild.nodeType === 3) el.lastChild.nodeValue = t;
  else el.appendChild(document.createTextNode(t));
}
let LAST_STATUS = null;
function llamaBusyNow() {
  return !!LAST_STATUS && ["running", "starting", "taken_over", "stop_failed"].includes(LAST_STATUS.llama.status);
}
function dshBusyNow() {
  return !!LAST_STATUS && ["running", "running_admin", "starting", "taken_over", "rebuilding",
                           "stop_failed"].includes(LAST_STATUS.dsh.status);
}
async function pollStatus() {
  let s;
  try { s = await api("status"); } catch (e) { return; }
  LAST_STATUS = s;
  setStatus($("lblLlamaStatus"), s.llama.status);
  setStatus($("lblDshStatus"), s.dsh.rebuilding ? "rebuilding" : s.dsh.status);
  const llamaBusy = ["running", "starting", "taken_over", "stop_failed"].includes(s.llama.status);
  $("btnLlamaStart").disabled = llamaBusy;
  $("btnLlamaStop").disabled = !llamaBusy;
  $("btnLlamaRestart").disabled = !llamaBusy || RESTART_BUSY.llama;
  const dshBusy = ["running", "running_admin", "starting", "taken_over", "rebuilding",
                   "stop_failed"].includes(s.dsh.status);
  $("btnDshStart").disabled = dshBusy;
  $("btnDshStop").disabled = !dshBusy;
  $("btnDshRestart").disabled = !dshBusy || RESTART_BUSY.dsh;
  // 与 Windows v1.2.2 对齐: 打开 Web 不跟运行态走(方式决定可用性;Linux 无桌面壳方式 → 常驻可点)。
  // host 未运行时浏览器显示无法连接页, 即如实反馈。
  $("btnOpenDsh").disabled = false;
  const lw = $("lblLightweight");
  if (lw) lw.style.display = s.lightweight ? "" : "none";
}

/* ============================== 监测页 ================================= */
const FT = (t) => (t == null ? null : (t < 10 ? (Math.round(t * 10) / 10) : Math.round(t)));
const fmtN = (x, d = 1) => (x == null ? "—" : Number(x).toFixed(d));
const fmtTok = (n) => (n == null ? "—" :
  n >= 1e9 ? (n / 1e9).toFixed(1) + "B" :
  n >= 1e6 ? (n / 1e6).toFixed(1) + "M" :
  n >= 1e3 ? (n / 1e3).toFixed(1) + "K" : String(Math.round(n)));
const fmtEta = (sec) => {
  if (sec == null || sec < 0) return "—";
  sec = Math.round(sec);
  if (sec < 60) return sec + "s";
  if (sec < 3600) return Math.floor(sec / 60) + "m" + String(sec % 60).padStart(2, "0") + "s";
  return Math.floor(sec / 3600) + "h" + String(Math.floor((sec % 3600) / 60)).padStart(2, "0") + "m";
};
const setTxt = (id, t) => { $(id).textContent = t; };

let monTimer = null;
async function pollMonitor() {
  if (MON_TAB !== "mon") return;  // 页面不可见由采样端降频(这里不主动拉)
  let m;
  try { m = await api("monitor", { visible: true }); } catch (e) { return; }
  renderMonitor(m);
}

function renderMonitor(m) {
  /* ---- 帧龄: 轻量化驻留时服务端故意不重新采样, 旧帧必须自己说明自己多旧,
     否则几小时前的显存/CPU 会被读成"现在"。阈值取正常 3s 采样的若干倍。 ---- */
  const age = (typeof m.sampled_at === "number") ? (Date.now() / 1000 - m.sampled_at) : null;
  setTxt("monStale", (age != null && age > 15)
    ? `本帧已 ${fmtEta(age)}未刷新${m.lightweight ? "(轻量化驻留)" : "(采样可能已停)"}` : "");
  /* ---- 摘要条 ---- */
  const gpus = m.gpus || [];
  const utils = gpus.map(g => g.util).filter(v => v != null);
  const mems = gpus.map(g => g.vram_used).filter(v => v != null);
  const temps = gpus.map(g => g.temp).filter(v => v != null);
  const pws = gpus.map(g => g.power_w).filter(v => v != null);
  setTxt("stripGpu", utils.length ? fmtN(utils.reduce((a, b) => a + b, 0) / utils.length, 0) + "%" : "—");
  setTxt("stripMem", mems.length ? fmtN(mems.reduce((a, b) => a + b, 0) / GIB) + " GB" : "—");
  setTxt("stripTemp", temps.length ? fmtN(Math.max(...temps), 0) + "°C" : "—");
  setTxt("stripPower", pws.length ? fmtN(pws.reduce((a, b) => a + b, 0), 0) + " W" : "—");

  /* ---- 核心指标卡 ---- */
  const gen = m.speeds?.gen ?? 0, prompt = m.speeds?.prompt ?? 0;
  const gd = m.gen_detail || {};
  setTxt("genSub", m.phase === "decoding" ? "decoding" : "");
  setTxt("pfSub", m.phase === "prompt_processing" ? "prefilling" : "");
  setTxt("genVal", FT(gen) != null ? FT(gen) : "—");
  setTxt("pfVal", FT(prompt) != null ? FT(prompt) : "—");
  setTxt("genFoot", (m.phase === "decoding" && gd.tg != null)
    ? `tg ${fmtN(gd.tg, 2)} · tg3 ${fmtN(gd.tg3, 2)} tok/s`
    : (m.online ? "来源 " + (m.speeds.source === "log" ? "日志" : "/slots 差分") : ""));
  setTxt("pfFoot", (m.phase === "prompt_processing" && m.progress?.log)
    ? "" : (gd.last_prefill != null ? `上次预填充 ${fmtN(gd.last_prefill)} tok/s` : ""));
  if (m.progress && m.progress.prompt_elapsed != null) {
    setTxt("pfFoot", `已耗时 ${fmtN(m.progress.prompt_elapsed)}s · 总量 ${fmtTok(m.progress.prompt_total)} tok`);
  }
  const actSlot = (m.slots || []).find(s => s.processing);
  if (actSlot && actSlot.n_decoded != null && actSlot.n_remain > 0) {
    const pct = Math.min(100, actSlot.n_decoded * 100 / (actSlot.n_decoded + actSlot.n_remain));
    $("genBar").style.width = pct.toFixed(1) + "%";
    $("genMax").textContent = fmtTok(actSlot.n_decoded + actSlot.n_remain) + " tok";
  } else { $("genBar").style.width = "0"; $("genMax").textContent = "—"; }
  if (m.progress && m.progress.prompt_progress != null) {
    $("pfBar").style.width = (m.progress.prompt_progress * 100).toFixed(1) + "%";
    $("pfMax").textContent = fmtTok(m.progress.prompt_total) + " tok";
  } else { $("pfBar").style.width = "0"; $("pfMax").textContent = "—"; }

  // 上下文卡
  const cu = m.ctx || {};
  const pct = cu.pct;
  const cv = $("ctxVal");
  cv.style.color = pct == null ? "var(--bright)" : pct >= 90 ? "var(--err)" : pct >= 70 ? "var(--warn)" : "var(--bright)";
  cv.innerHTML = `<span>${cu.used >= 0 ? fmtTok(cu.used) : "—"}</span><span class="munit">tok</span>`;
  $("ctxBar").style.width = pct != null ? Math.min(100, pct).toFixed(1) + "%" : "0";
  $("ctxBar").style.background = pct == null ? "var(--ok)" : pct >= 90 ? "var(--err)" : pct >= 70 ? "var(--warn)" : "var(--ok)";
  setTxt("ctxMax", cu.total > 0 ? fmtTok(cu.total) + " tok" : "—");
  setTxt("ctxFoot", pct != null ? `${fmtN(pct)}% · 剩余 ${fmtTok(Math.max(0, cu.total - cu.used))} tokens`
    : (m.online ? "无请求记录" : ""));
  $("ctxBadge").style.display = pct != null && pct >= 90 ? "" : "none";

  // MTP 环
  const acc = m.mtp?.acc;
  const ring = $("mtpRing");
  ring.setAttribute("pathLength", 100);
  if (acc != null) {
    ring.style.strokeDasharray = `${Math.max(0.02, 24.74 * acc).toFixed(2)} 100`;
    ring.style.stroke = acc < 0.65 ? "var(--err)" : acc < 0.8 ? "var(--warn)" : "var(--cyan)";
    ring.style.opacity = 1;
    setTxt("mtpVal", (acc * 100).toFixed(1) + "%");   // b3d3527: 显示统一 ×100
    let sub = `${m.mtp.accepted} / ${m.mtp.generated} · mean ${fmtN(m.mtp.mean_len, 2)}`;
    if (m.mtp.graphs != null) sub += ` · graphs ${m.mtp.graphs}`;
    setTxt("mtpSub", sub);
  } else {
    ring.style.strokeDasharray = "0 100";
    ring.style.opacity = 0.25;
    setTxt("mtpVal", "—");
    setTxt("mtpSub", "启用投机解码后显示");
  }
  drawSpark($("sparkGen"), (m.hists?.tps || [[], []])[0], (m.hists?.tps || [[], []])[1], null, "#7cd0ff", "t/s");
  drawSpark($("sparkPf"), (m.hists?.pf || [[], []])[0], (m.hists?.pf || [[], []])[1], null, "#34d399", "t/s");
  drawSpark($("sparkCtx"), (m.hists?.ctx || [[], []])[0], (m.hists?.ctx || [[], []])[1], cu.total > 0 ? cu.total : null, "#f5b53d", "tok");
  drawSpark($("sparkMtp") || null, [], [], null, "#7cd0ff", "");

  /* ---- GPU 按卡面板 ---- */
  renderGpuPanels(gpus);

  /* ---- 相位卡 ---- */
  renderPhaseCard(m);

  /* ---- 事件流(按单调序号判增量) ---- */
  if (m.total_events !== LAST_TOTAL_EVENTS || !$("monEventFeed").childElementCount) {
    LAST_TOTAL_EVENTS = m.total_events;
    const feed = $("monEventFeed");
    feed.innerHTML = "";
    for (const ev of (m.events || []).slice(0, 200)) {
      const div = document.createElement("div");
      div.className = "evt evt-" + (ev.level || "info");
      div.textContent = `${ev.ts}  ${ev.msg}`;
      feed.appendChild(div);
    }
    setTxt("monEventCount", `${m.total_events} / 200`);
  }

  /* ---- 系统资源 ---- */
  renderSystem(m.sys || {});

  /* ---- 模型与 Slot ---- */
  renderModelSlots(m);

  /* ---- 趋势图 ---- */
  renderTrends(m);
}

function renderGpuPanels(gpus) {
  const host = $("gpuPanelsHost");
  if (!gpus.length) {
    host.innerHTML = `<div class="gpuNone">▣ 数据不可用</div>`;
    return;
  }
  host.innerHTML = "";
  for (const g of gpus) {
    const card = document.createElement("div");
    card.className = "gpuCard";
    const util = g.util;
    const vu = g.vram_used, vt = g.vram_total;
    const vpct = (vu != null && vt > 0) ? vu / vt * 100 : null;
    const ringColor = util == null ? "var(--muted)" : util >= 90 ? "var(--err)" : util >= 70 ? "var(--warn)" : "var(--ok)";
    card.innerHTML = `
      <div class="gpuHead">${mEsc("GPU" + g.index + " · " + (g.name || "GPU"))}</div>
      <div class="gpuBody">
        <div class="utilRingWrap">
          <svg viewBox="0 0 104 104">
            <circle cx="52" cy="52" r="44" pathLength="100" fill="none" stroke="var(--track)" stroke-width="8"
              stroke-dasharray="75 100" transform="rotate(135 52 52)" stroke-linecap="round"/>
            <circle cx="52" cy="52" r="44" pathLength="100" fill="none" stroke="${ringColor}" stroke-width="8"
              stroke-dasharray="${(0.75 * (util || 0)).toFixed(2)} 100" transform="rotate(135 52 52)" stroke-linecap="round"/>
          </svg>
          <div class="utilCenter"><div class="utilVal">${util == null ? "—" : Math.round(util)}</div><div class="utilSub">利用率</div></div>
        </div>
        <div>
          <div class="gvram">显存 ${vu != null ? fmtN(vu / GIB) : "—"} / ${vt > 0 ? fmtN(vt / GIB) : "—"} GB${vpct != null ? " (" + vpct.toFixed(1) + "%)" : ""}</div>
          <div class="mbar" style="margin-top:4px"><div class="mbarfill" style="width:${vpct != null ? Math.min(100, vpct).toFixed(1) : 0}%;
            background:${vpct != null && vpct >= 90 ? "var(--err)" : vpct != null && vpct >= 70 ? "var(--warn)" : "var(--ok)"}"></div></div>
          <div class="gpuKv">
            <div><span class="mlbl">温度</span><span class="mvalS" style="${g.temp != null && g.temp >= 85 ? "color:var(--err)" : ""}">${g.temp != null ? Math.round(g.temp) + "°C" : "—"}</span></div>
            <div><span class="mlbl">功耗</span><span class="mvalS">${g.power_w != null ? fmtN(g.power_w) + (g.power_limit_w != null ? " / " + fmtN(g.power_limit_w) : "") : "—"} W</span></div>
            <div><span class="mlbl">风扇</span><span class="mvalS">${g.fan_pct != null ? Math.round(g.fan_pct) + "%" : "—"}</span></div>
            <div><span class="mlbl">频率</span><span class="mvalS">${g.clock_mhz != null ? Math.round(g.clock_mhz) + " MHz" : "—"}</span></div>
            <div><span class="mlbl">PCIe</span><span class="mvalS">${g.pcie_gen != null ? "gen " + g.pcie_gen + " x" + (g.pcie_width ?? "?") : "—"}</span></div>
            <div><span class="mlbl">P-State</span><span class="mvalS">${mEsc(g.pstate || "—")}</span></div>
            <div><span class="mlbl">驱动</span><span class="mvalS">${mEsc(g.driver || "—")}</span></div>
            <div><span class="mlbl">显存占比</span><span class="mvalS">${vpct != null ? vpct.toFixed(1) + "%" : "—"}</span></div>
            <div><span class="mlbl">来源</span><span class="mvalS">${mEsc(g.src || "—")}${g.synthetic ? "(合成)" : ""}</span></div>
          </div>
        </div>
      </div>`;
    host.appendChild(card);
  }
}

function renderPhaseCard(m) {
  // 模型名: /props 别名 > boot.model 基名
  const mi = m.model || {};
  const name = mi.name || (m.boot?.model || "").split(/[\\/]/).pop() || "";
  setTxt("monModelName", name || "未加载模型");
  const pill = $("monPhasePill");
  setTxt("monPhaseText", m.pill?.text || "—");
  pill.style.background = m.pill?.bg || "#8b9aa91a";
  pill.style.color = m.pill?.fg || "#8b9aa9";

  const api = m;
  const phase = m.phase;
  const act = (m.slots || []).find(s => s.processing);
  const s1l = $("stat1Lbl"), s1v = $("stat1Val"), s2l = $("stat2Lbl"), s2v = $("stat2Val"),
        s3l = $("stat3Lbl"), s3v = $("stat3Val");
  const bar = $("monBar");
  /* CS SetMonBar 同语义: 条只摆真实量, 上方标签声明当前语义; 进度不可知就摆上下文占用,
     再不可知就空条 —— 绝不摆写死的假进度(原实现"生成中无上限"写死 40%, 正是被点名删掉的那种)。 */
  const TONE_INFO = "#3aa9ff", TONE_ACCENT = "#34d399", TONE_ACCENT2 = "#24946b";
  const setMonBar = (caption, tone, pct) => {
    $("monBarCaption").textContent = pct == null ? "" : caption;
    bar.style.background = tone;
    bar.style.width = pct == null ? "0" : Math.max(0, Math.min(100, pct)).toFixed(1) + "%";
  };
  const ctxPct = m.ctx.total > 0 && m.ctx.used >= 0 ? Math.min(100.0, m.ctx.used * 100.0 / m.ctx.total) : null;
  const cacheHit = act && act.n_prompt_tokens > 0 && act.n_prompt_cache > 0
    ? ` · 缓存命中 ${Math.min(100, act.n_prompt_cache * 100 / act.n_prompt_tokens).toFixed(1)}%` : "";
  const ctxTxt = `上下文 ${m.ctx.used >= 0 ? fmtTok(m.ctx.used) : "—"}/${m.ctx.total > 0 ? fmtTok(m.ctx.total) : "—"}${m.ctx.pct != null ? " (" + m.ctx.pct + "%)" : ""}`;
  const t0 = m.task_started_at ? (Date.now() / 1000 - m.task_started_at) : null;
  let s1 = 0, s2 = 0, s3 = 0;
  if (phase === "prompt_processing") {
    s1l.textContent = "已处理 Prompt"; s2l.textContent = "Prompt 速度"; s3l.textContent = "已耗时";
    s1 = (act && act.n_prompt_processed > 0) ? act.n_prompt_processed :
      (m.progress?.prompt_total && m.progress?.prompt_progress != null
        ? Math.round(m.progress.prompt_total * m.progress.prompt_progress) : 0);
    s2 = (m.gen_detail?.log_prompt ?? 0);
    s3 = m.progress?.prompt_elapsed ?? 0;
    s1v.className = "statval c-cyan"; s2v.className = "statval c-cyan"; s3v.className = "statval c-light";
    s1v.textContent = fmtTok(s1); s2v.textContent = fmtN(s2) + " t/s"; s3v.textContent = fmtN(s3) + "s";
    // Prompt 预填充进度(slots) → 拿不到真进度时 fallback 上下文占用 → 空条
    if (m.progress?.prompt_progress != null) {
      setMonBar("Prompt 预填充进度", TONE_INFO, m.progress.prompt_progress * 100.0);
    } else {
      setMonBar("上下文占用", TONE_ACCENT, ctxPct);
    }
    const eta = (m.progress?.prompt_progress != null && m.progress.prompt_progress > 0 && m.gen_detail?.log_prompt)
      ? fmtEta((1 - m.progress.prompt_progress) * m.progress.prompt_total / m.gen_detail.log_prompt) : "—";
    setTxt("monPhaseLabel", `Prompt 处理中 · 任务 #${m.task ?? "—"}`);
    setTxt("monPhaseDetail", `prompt ${fmtTok(m.progress?.prompt_total)} tokens · ${ctxTxt} · 预计剩余 ${eta}${cacheHit}`);
  } else if (phase === "decoding") {
    s1l.textContent = "已解码"; s2l.textContent = "实时速度 (3s)"; s3l.textContent = "任务均速";
    s1 = m.task?.decoded_tokens ?? 0; // 日志解码数由 detail 通道提供
    s1 = m.gen_detail?.decoded ?? s1;
    s2 = m.gen_detail?.tg3 ?? 0; s3 = m.gen_detail?.tg ?? 0;
    s1v.className = "statval c-cyan"; s2v.className = "statval c-cyan"; s3v.className = "statval c-light";
    s1v.textContent = fmtTok(s1); s2v.textContent = fmtN(s2) + " t/s"; s3v.textContent = fmtN(s3) + " t/s";
    if (act && act.n_remain > 0 && act.n_decoded != null) {
      const pct = Math.min(100, act.n_decoded * 100 / (act.n_decoded + act.n_remain));
      setMonBar("生成配额进度", TONE_INFO, pct);
      const eta = m.speeds?.gen > 0 ? fmtEta(act.n_remain / m.speeds.gen) : "—";
      setTxt("monPhaseDetail", `剩余 ${fmtTok(act.n_remain)} tokens · ${ctxTxt} · 预计完成 ${eta}${cacheHit}`);
    } else {
      // 没设 token 上限(最常见): 摆上下文占用(随生成真实上升, 与右标签同源)
      setMonBar("上下文占用", TONE_ACCENT, ctxPct);
      setTxt("monPhaseDetail", `剩余 不限 tokens · ${ctxTxt} · 预计完成 —${cacheHit}`);
    }
    setTxt("monPhaseLabel", `生成中 · 任务 #${m.task?.task_id ?? act?.task_id ?? "—"}`);
  } else {
    s1l.textContent = "上次输出"; s2l.textContent = "任务均速"; s3l.textContent = "上下文占用";
    s1 = m.task ? (m.task.total_tokens ?? m.task.decoded_tokens ?? 0) : 0;
    s2 = m.task ? (m.task.gen_speed ?? m.task.avg_tps ?? 0) : 0;
    s3 = m.ctx.used >= 0 ? m.ctx.used : 0;
    s1v.className = "statval c-cyan"; s2v.className = "statval c-cyan"; s3v.className = "statval c-light";
    s1v.textContent = fmtTok(s1); s2v.textContent = fmtN(s2) + " t/s"; s3v.textContent = fmtTok(s3);
    // 空闲: 暗绿摆上次任务的上下文占用(退隐色); 没有记录就空条
    setMonBar(m.llama_alive ? "上下文占用" : "", TONE_ACCENT2, m.llama_alive ? ctxPct : null);
    if (m.breaker_triggered) {
      setTxt("monPhaseLabel", "已熔断");
      setTxt("monPhaseDetail", "显存使用超限,已自动停止 Llama");
    } else if (!m.llama_alive) {
      setTxt("monPhaseLabel", "llama 未启动");
      setTxt("monPhaseDetail", ctxTxt);
    } else {
      setTxt("monPhaseLabel", "空闲 · 等待新请求");
      const lt = m.task;
      setTxt("monPhaseDetail", lt ? `上次 #${lt.task_id}: ${fmtTok(lt.total_tokens ?? lt.decoded_tokens ?? 0)} tokens · ${lt.duration ?? 0}s · 均速 ${fmtN(lt.avg_tps)} t/s · 预填充 ${fmtN(lt.prompt_speed)} t/s${lt.truncated ? " · 已截断" : ""} · ${ctxTxt}` : ctxTxt);
    }
  }
  // 已运行后缀
  if (m.online && phase !== "idle" && t0 != null) {
    $("monPhaseLabel").textContent += ` · 已运行 ${fmtEta(t0)}`;
  }
}

function renderSystem(sys) {
  setTxt("cpuHeadSub", sys.cpu_model || "");
  const cpu = sys.cpu;
  const cv = $("cpuBigVal");
  setTxt("cpuBigVal", cpu != null ? cpu.toFixed(0) + "%" : "—");
  cv.className = "bigVal" + (cpu >= 90 ? " err" : cpu >= 70 ? " warn" : "");
  const host = $("cpuCoresHost");
  const cores = sys.cpu_cores || [];
  const dense = cores.length > 16;
  if (host.childElementCount !== cores.length) {
    host.innerHTML = "";
    for (let i = 0; i < cores.length; i++) {
      const col = document.createElement("div");
      col.className = "coreCol" + (dense ? " dense" : "");
      col.innerHTML = `<div class="fill"></div>`;
      host.appendChild(col);
    }
  }
  [...host.children].forEach((col, i) => {
    const v = cores[i] ?? 0;
    col.firstChild.style.height = Math.min(100, v).toFixed(0) + "%";
    col.firstChild.style.background = v >= 90 ? "var(--err)" : v >= 70 ? "var(--warn)" : "var(--ok)";
  });
  // 内存
  const mu = sys.mem_used, mt = sys.mem_total;
  const mpct = mt > 0 ? mu / mt * 100 : 0;
  const mv = $("memBigVal");
  setTxt("memBigVal", mt > 0 ? mpct.toFixed(0) + "%" : "—");
  mv.className = "bigVal" + (mpct >= 90 ? " err" : mpct >= 70 ? " warn" : "");
  $("memStackUsed").style.width = mpct.toFixed(1) + "%";
  $("memStackUsed").style.background = mpct >= 90 ? "var(--err)" : mpct >= 70 ? "var(--warn)" : "var(--ok)";
  setTxt("memUsedSub", mu != null ? `${fmtN(mu / GIB)} / ${fmtN((mt || 0) / GIB)} GB` : "");
  setTxt("memLegendUsed", `已用 ${fmtN((mu || 0) / GIB)} GB`);
  setTxt("memLegendAvail", `可用 ${fmtN(((mt || 0) - (mu || 0)) / GIB)} GB`);
  // 磁盘
  const disks = sys.disks || [];
  // 表头速率用服务端按全部盘算的 io_total(服务端只截显示行, 不截这些盘的读写)
  const ioAll = sys.io_total || [disks.reduce((a, d) => a + (d.read_mb || 0), 0),
                                 disks.reduce((a, d) => a + (d.write_mb || 0), 0)];
  setTxt("diskHeadSub", disks.length ? `读 ${fmtN(ioAll[0])} MB/s · 写 ${fmtN(ioAll[1])} MB/s` : "—");
  const dh = $("diskRowsHost");
  dh.innerHTML = "";
  for (const d of disks) {
    const row = document.createElement("div");
    row.className = "drow";
    const color = d.pct >= 90 ? "var(--err)" : d.pct >= 70 ? "var(--warn)" : "var(--ok)";
    row.innerHTML = `<span class="dname">${mEsc(d.dev)}</span>
      <div class="dbar"><div class="dbarfill" style="width:${Math.min(100, d.pct).toFixed(1)}%;background:${color}"></div></div>
      <span class="dinfo">${fmtN(d.used / GIB, 0)}G / ${fmtN(d.total / GIB, 0)}G (${d.pct}%)</span>`;
    dh.appendChild(row);
  }
  if (!disks.length) dh.innerHTML = `<div class="tiny">${sys.disks_pending ? "磁盘信息还没采到…" : "—"}</div>`;
  else if (sys.disks_dropped > 0) {
    const more = document.createElement("div");
    more.className = "tiny";
    more.textContent = `另有 ${sys.disks_dropped} 块挂载未列出(按根挂载与容量排序后截断)`;
    dh.appendChild(more);
  }
  // 网络
  const net = sys.net || {};
  const keys = Object.keys(net);
  setTxt("netHeadSub", keys.length ? `${keys.length} 个网卡` : "—");
  const nh = $("netRowsHost");
  nh.innerHTML = "";
  for (const k of keys.slice(0, 6)) {
    const row = document.createElement("div");
    row.className = "nrow";
    row.innerHTML = `<span class="nname">${mEsc(k)}</span>
      <span class="nrx">↓ ${fmtN(net[k][0], 2)} MB/s</span><span class="ntx">↑ ${fmtN(net[k][1], 2)} MB/s</span>`;
    nh.appendChild(row);
  }
  if (!keys.length) nh.innerHTML = `<div class="tiny">—</div>`;
}

function renderModelSlots(m) {
  const mi = m.model || {};
  setTxt("miName", mi.name || mi.path ? (mi.name || (mi.path || "").split("/").pop()) : "—");
  setTxt("miPath", mi.path ? "路径 " + mi.path : "");
  setTxt("miFtype", mi.ftype || "");  // C# 同语义恒 "", 空时隐藏徽章
  $("miFtype").style.display = mi.ftype ? "" : "none";
  setTxt("miParams", mi.n_params != null ? fmtTok(mi.n_params) : "—");
  setTxt("miSize", mi.size != null ? (mi.size >= GIB ? fmtN(mi.size / GIB, 2) + " GB" : fmtN(mi.size / 1048576, 0) + " MB") : "—");
  setTxt("miEmbd", mi.n_embd ?? "—");
  setTxt("miVocab", mi.n_vocab ?? "—");
  const nctx = mi.n_ctx ?? m.boot?.n_ctx_slot ?? (m.slots || []).find(s => s.n_ctx > 0)?.n_ctx;
  setTxt("miCtx", nctx ?? "—");
  setTxt("miCtxTrain", mi.n_ctx_train ?? (nctx ? "≥ " + nctx : "—"));
  setTxt("miVocabType", mi.vocab_type || "—");
  const mods = [mi.vision && "vision", mi.video && "video", mi.audio && "audio"].filter(Boolean);
  setTxt("miModal", mods.length ? mods.join(" · ") : (mi.capabilities || []).join(" · ") || "—");
  // Slot 卡
  const host = $("slotCardsHost");
  const slots = m.slots || [];
  const proc = slots.filter(s => s.processing).length;
  setTxt("monSlotSummary", !m.online ? "llama 未启动" : slots.length ? `${slots.length} 槽 · ${proc} 处理中` : "无活动槽位");
  host.innerHTML = "";
  for (const s of slots) {
    const box = document.createElement("div");
    box.className = "slotBox";
    const ctxTxt = `${s.ctx_used} / ${s.n_ctx}${s.ctx_pct != null ? " (" + s.ctx_pct + "%)" : ""}`;
    const ctxCls = s.ctx_pct != null ? (s.ctx_pct >= 90 ? "ctxErr" : s.ctx_pct >= 70 ? "ctxWarn" : "") : "";
    box.innerHTML = `
      <div class="slotHead"><span class="slotTitle">Slot ${s.id}</span>
        <span class="slotPill ${s.processing ? "busy" : "idle"}">${s.processing ? "处理中" : "空闲"}</span></div>
      <div class="slotKv">
        <div><span class="mlbl">任务</span><span class="mvalS mono">#${s.task_id ?? "—"}</span></div>
        <div><span class="mlbl">n_ctx</span><span class="mvalS mono">${s.n_ctx}</span></div>
        <div><span class="mlbl">Prompt</span><span class="mvalS mono">${fmtTok(s.n_prompt_tokens)}</span></div>
        <div><span class="mlbl">已处理·缓存</span><span class="mvalS mono">${fmtTok(s.n_prompt_processed)} · ${fmtTok(s.n_prompt_cache)}</span></div>
        <div><span class="mlbl">已解码</span><span class="mvalS mono">${fmtTok(s.n_decoded)}</span></div>
        <div><span class="mlbl">剩余</span><span class="mvalS mono">${s.n_remain > 0 ? fmtTok(s.n_remain) : "不限"}</span></div>
        <div><span class="mlbl">上下文占用</span><span class="mvalS mono ${ctxCls}">${ctxTxt}</span></div>
        <div><span class="mlbl">投机解码</span><span class="mvalS mono">${s.speculative ? "on" : "—"}</span></div>
      </div>
      <div class="slotFoot">gen ${fmtN(s.gen_speed)} t/s · prompt ${fmtN(s.prompt_speed)} t/s</div>`;
    host.appendChild(box);
  }
}

/* --------------------------- 图表(SVG) --------------------------- */
function svgEl(tag, attrs) {
  const e = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const k in attrs) e.setAttribute(k, attrs[k]);
  return e;
}

/* 时间映射(584f243 真实时间轴): stamps 跨度>0.01s 才按时间映射 */
function xAt(i, n, stamps, w) {
  if (stamps && stamps.length === n && stamps.length > 1 && stamps[stamps.length - 1] - stamps[0] > 0.01) {
    return (stamps[i] - stamps[0]) / (stamps[stamps.length - 1] - stamps[0]) * w;
  }
  return n > 1 ? i / (n - 1) * w : 0;
}

function drawSpark(svg, values, stamps, max, tone, unit) {
  if (!svg) return;
  const W = 100, H = 32, base = 30;
  svg.innerHTML = "";
  const n = values.length;
  let top = max;
  if (top == null || top <= 0) {
    top = Math.max(0, ...values.filter(v => v != null));
    if (top <= 0) top = 1e-9;
  }
  // 面积 + 折线(按 null 断点分段; 面积**每段独立**闭合 —— 修前把整条多段 path 首尾
  // 连成一个大多边形, 跨 null 段画出横贯全图的大斜面, 是"曲线紊乱"的图形侧根因之一)
  let dLine = "";
  let started = false;
  const segs = [];
  let seg = [];
  for (let i = 0; i < n; i++) {
    const v = values[i];
    if (v == null) {
      if (seg.length > 1) segs.push(seg);
      seg = [];
      started = false;
      continue;
    }
    const x = xAt(i, n, stamps, W);
    const y = base - (v / top) * 26;
    seg.push([x, y]);
    dLine += (started ? "L" : "M") + x.toFixed(2) + " " + y.toFixed(2) + " ";
    started = true;
  }
  if (seg.length > 1) segs.push(seg);
  for (const sg of segs) {
    const first = sg[0], last = sg[sg.length - 1];
    const dArea = `M ${first[0].toFixed(2)} ${base} L ` +
      sg.map(p => `${p[0].toFixed(2)} ${p[1].toFixed(2)}`).join(" L ") +
      ` L ${last[0].toFixed(2)} ${base} Z`;
    svg.appendChild(svgEl("path", { d: dArea, fill: tone, class: "area" }));
  }
  if (dLine.trim()) {
    svg.appendChild(svgEl("path", { d: dLine, stroke: tone, class: "series" }));
  } else {
    svg.appendChild(svgEl("line", { x1: 0, y1: base, x2: W, y2: base, stroke: "#2a3036", "stroke-dasharray": "3 3" }));
  }
}

function drawTrend(svg, unit, series, stamps, yMin, yMax, legendHost) {
  const W = 320, H = 160;
  svg.innerHTML = "";
  const pad = 3;
  // 面积渐变(CS TrendChart 同款: 垂直 alpha 0x33→0x05, 好过整块平涂)
  const gradOf = {};
  const defs = svgEl("defs");
  (series || []).forEach((s, i) => {
    if (gradOf[s.color] != null) return;
    const gid = "grad_" + (svg.id || "t") + "_" + i;
    const g = svgEl("linearGradient", { id: gid, x1: "0", y1: "0", x2: "0", y2: "1" });
    g.appendChild(svgEl("stop", { offset: "0%", "stop-color": s.color, "stop-opacity": "0.2" }));
    g.appendChild(svgEl("stop", { offset: "100%", "stop-color": s.color, "stop-opacity": "0.02" }));
    defs.appendChild(g);
    gradOf[s.color] = gid;
  });
  svg.appendChild(defs);
  const all = series.flatMap(s => s.data.filter(v => v != null));
  let top = yMax, bot = yMin;
  if (top == null || isNaN(top)) top = all.length ? Math.max(...all) : 1;
  if (bot == null || isNaN(bot)) bot = Math.min(0, all.length ? Math.min(...all) : 0);
  if (top - bot <= 1e-9) top = bot + 1;
  // 3 条网格线
  for (let i = 1; i <= 3; i++) {
    const y = H * i / 4;
    svg.appendChild(svgEl("line", { x1: 0, y1: y, x2: W, y2: y, class: "gridline" }));
  }
  for (const s of series) {
    const vals = s.data;
    let dLine = "", started = false;
    const segs = [];
    let seg = [];
    for (let i = 0; i < vals.length; i++) {
      const v = vals[i];
      if (v == null) {
        if (seg.length > 1) segs.push(seg);
        seg = [];
        started = false;
        continue;
      }
      const x = xAt(i, vals.length, stamps, W);
      const y = H - ((v - bot) / (top - bot)) * (H - 6) - pad;
      seg.push([x, y]);
      dLine += (started ? "L" : "M") + x.toFixed(2) + " " + y.toFixed(2) + " ";
      started = true;
    }
    if (seg.length > 1) segs.push(seg);
    for (const sg of segs) {
      const first = sg[0], last = sg[sg.length - 1];
      const dArea = `M ${first[0].toFixed(2)} ${H - pad} L ` +
        sg.map(p => `${p[0].toFixed(2)} ${p[1].toFixed(2)}`).join(" L ") +
        ` L ${last[0].toFixed(2)} ${H - pad} Z`;
      svg.appendChild(svgEl("path", { d: dArea, fill: gradOf[s.color] ? "url(#" + gradOf[s.color] + ")" : s.color, class: "area" }));
    }
    if (dLine.trim()) svg.appendChild(svgEl("path", { d: dLine, stroke: s.color, class: "series" }));
  }
  if (!all.length) {
    svg.appendChild(svgEl("line", { x1: 0, y1: H - pad, x2: W, y2: H - pad, stroke: "#93a7c926", "stroke-dasharray": "3 3" }));
  }
  // 底部时间标签(真实跨度) + 悬停十字线
  let windowSec = 60;
  if (stamps && stamps.length > 1 && stamps[stamps.length - 1] - stamps[0] > 0.01) {
    windowSec = stamps[stamps.length - 1] - stamps[0];
  }
  const box = svg.closest(".trendBox");
  let axis = box.querySelector(".taxis");
  if (!axis) {
    axis = document.createElement("div");
    axis.className = "taxis";
    box.appendChild(axis);
  }
  axis.innerHTML = `<span>-${Math.round(windowSec)}s</span><span>-${Math.round(windowSec / 2)}s</span><span>now</span>`;
  // 悬停十字线 + 读数
  svg.onmousemove = (ev) => {
    const rect = svg.getBoundingClientRect();
    const fx = (ev.clientX - rect.left) / rect.width * W;
    const frac = Math.max(0, Math.min(1, fx / W));
    let hover = svg.querySelector(".hoverline");
    if (!hover) {
      hover = svgEl("line", { y1: 0, y2: H, class: "hoverline" });
      svg.appendChild(hover);
    }
    hover.setAttribute("x1", frac * W);
    hover.setAttribute("x2", frac * W);
    // 反查最近样本点
    // frac 是"时间占比": 样本节奏混档(3s/30s)时按线性序号反查会指到错的样本,
    // 必须换算回时刻再取最近的一条 stamps(与 xAt 的时间映射同口径)。
    const timedAxis = stamps && stamps.length > 1 && stamps[stamps.length - 1] - stamps[0] > 0.01;
    const tHover = timedAxis ? stamps[0] + frac * (stamps[stamps.length - 1] - stamps[0]) : null;
    let parts = [];
    for (const s of series) {
      const vals = s.data;
      if (!vals.length) continue;
      let idx;
      if (timedAxis && stamps.length === vals.length) {
        idx = 0;
        let best = Infinity;
        for (let i = 0; i < stamps.length; i++) {
          const dd = Math.abs(stamps[i] - tHover);
          if (dd < best) { best = dd; idx = i; }
        }
      } else {
        idx = Math.max(0, Math.min(vals.length - 1, Math.round(frac * (vals.length - 1))));
      }
      let v = vals[idx], step = 1;
      while (v == null && idx >= 0 && idx < vals.length) { v = vals[idx - step] ?? vals[idx + step]; step++; if (step > 5) break; }
      parts.push(`${s.name} ${v == null ? "—" : (Math.round(v * 10) / 10) + " " + unit}`);
    }
    let ago = "";
    if (stamps && stamps.length > 1) {
      const t = stamps[0] + frac * (stamps[stamps.length - 1] - stamps[0]);
      const diff = stamps[stamps.length - 1] - t;
      ago = diff < 1.5 ? "now" : `-${Math.round(diff)}s`;
    }
    if (legendHost) legendHost.textContent = parts.join("  ") + (ago ? "  · " + ago : "");
  };
  svg.onmouseleave = () => {
    const h = svg.querySelector(".hoverline");
    if (h) h.remove();
  };
}

function renderTrends(m) {
  const H = m.hists || {};
  const pair = (k) => H[k] || [[], []];
  const cfgs = [
    ["trendGen", "Token 生成速度", "tok/s", [["生成", "#7cd0ff", pair('tps')[0]]], pair('tps')[1], null, null],
    ["trendPf", "预填充速度", "tok/s", [["预填充", "#4ade80", pair('pf')[0]]], pair('pf')[1], null, null],
    ["trendCtx", "上下文占用", "tokens", [["上下文", "#f5b53d", pair('ctx')[0]]], pair('ctx')[1], 0, (m.ctx?.total || null)],
    ["trendMtp", "MTP 接受率", "%", [["接受率", "#7cd0ff", pair('mtp')[0]]], pair('mtp')[1], 0, 100],
    ["trendGpuUtil", "GPU 利用率", "%", [["利用率", "#f0a04e", pair('gpu_util')[0]]], pair('gpu_util')[1], 0, 100],
    ["trendGpuMem", "GPU 显存", "GB", [["显存", "#f0a04e", pair('gpu_mem')[0]]], pair('gpu_mem')[1], 0, null],
    ["trendGpuTemp", "GPU 温度", "°C", [["温度", "#f5b53d", pair('gpu_temp')[0]]], pair('gpu_temp')[1], 0, 110],
    ["trendGpuPower", "GPU 功耗", "W", [["功耗", "#d29916", pair('gpu_power')[0]]], pair('gpu_power')[1], 0, null],
    ["trendCpu", "CPU", "%", [["CPU", "#58a6ff", pair('cpu')[0]]], pair('cpu')[1], 0, 100],
    ["trendMem", "内存", "GB", [["内存", "#58a6ff", pair('ram')[0]]], pair('ram')[1], 0, null],
    ["trendNet", "网络", "MB/s", [["下行", "#7cd0ff", pair('net_rx')[0]], ["上行", "#4ade80", pair('net_tx')[0]]],
      pair('net_rx')[1], 0, null],
  ];
  for (const [id, title, unit, series, stamps, ymin, ymax] of cfgs) {
    const svg = $(id);
    if (!svg) continue;
    const box = svg.closest(".trendBox");
    const tt = box.querySelector(".tt");
    // 头部: 标题 + 单位 + 图例(各序列最后一个非 null 值)
    let legend = "";
    for (const [name, color, data] of series) {
      let v = null;
      for (let i = data.length - 1; i >= 0; i--) { if (data[i] != null) { v = data[i]; break; } }
      legend += `${name} ${v == null ? "—" : Math.round(v * 10) / 10 + " " + unit}  `;
    }
    tt.innerHTML = `<span style="font-weight:700;color:var(--bright)">${mEsc(title)}</span>
      <span><span class="tlegend">${mEsc(legend.trim())}</span> · ${mEsc(unit)}</span>`;
    drawTrend(svg, unit, series.map(([name, color, data]) => ({ name, color, data })), stamps, ymin, ymax,
      tt.querySelector(".tlegend"));
  }
}

/* --------------------------- Node 环境面板 --------------------------- */
async function pollNodeEnv() {
  try {
    const st = await api("node/status", {}, 45000);   // latest_v24 首查要走网络(两个源各 20s)
    const n = st.node24 || {};
    const latest = st.latest_v24 || "";
    const cmp = (a, b) => { const x = String(a).replace(/^v/, "").split(".").map(Number), y = String(b).replace(/^v/, "").split(".").map(Number);
      for (let i = 0; i < 3; i++) { if ((x[i] || 0) !== (y[i] || 0)) return (x[i] || 0) - (y[i] || 0); } return 0; };
    let nodeTxt;
    if (n.path) {
      nodeTxt = "✅ Node " + (n.version || "版本未知");
      if (latest && cmp(latest, n.version) > 0) nodeTxt += "  ·  ⬆ 可更新";
      nodeTxt += " — " + n.path;
    } else if (st.any_node && st.any_node.path) {
      nodeTxt = "⚠️ 当前 node " + (st.any_node.version || "?") + " 不满足要求（DSH 需要 v24+）— " + st.any_node.path;
    } else {
      nodeTxt = "❌ 未找到 Node（DSH 启动/重建必需）";
    }
    if (st.version_unknown) nodeTxt += "  ⚠ 版本探测失败";
    setTxt("lblNodeStatus", nodeTxt);
    const p = st.pnpm || {};
    setTxt("lblPnpmStatus", p.path ? "✅ pnpm " + (p.version || "?") + " — " + p.path
      : "❌ 未找到 pnpm（插件安装/升级必需，可用下方按钮一并安装）");
    setTxt("lblLatestStatus", latest ? ("最新 v24.x: " + latest + (n.path && cmp(latest, n.version) <= 0 ? "  ·  当前已是最新" : ""))
      : "未能查询最新 v24.x 版本号（网络不可用或镜像不可达）");
  } catch (e) { /* ignore */ }
}
/* 任务日志落点: 引擎管理弹窗打开期间任务输出写进弹窗底部的日志框(CS MgrLog 同语义);
   弹窗没开时写进「运行日志」(CS: "日志见「运行日志」")。运行环境页不再放日志框。 */
let _jobLogEl = null;
function _jobResultText(j) {
  const r = j.result;
  if (r && typeof r === "object") return String(r.msg || r.error || JSON.stringify(r));
  return String(r ?? "");
}
async function pollJobInto(id, logEl, seen) {
  if (logEl === undefined) logEl = _jobLogEl;
  const emit = (t) => {
    if (logEl) { logEl.value += t + "\n"; logEl.scrollTop = logEl.scrollHeight; }
    else logLine("[任务] " + t);
  };
  for (;;) {
    const j = await api("job", { id });
    for (const l of j.log || []) {
      if (!seen.has(l)) { seen.add(l); emit(l); }
    }
    if (j.status !== "running") {
      emit((j.status === "done" ? "✔ 完成: " : "✘ 失败: ") + _jobResultText(j));
      await pollNodeEnv();
      return j;
    }
    await new Promise(r2 => setTimeout(r2, 1500));
  }
}

/* --------------------------- 变体面板 --------------------------- */
/* --------------------------- 变体面板 --------------------------- */
async function refreshVariants() {
  try {
    const r = await api("toolchains/variants", {}, 30000);   // 每个变体要认一次后端(build 号有缓存)
    const sel = $("comboVariant");
    sel.innerHTML = "";
    for (const v of r.variants || []) {
      const o = document.createElement("option");
      o.value = v.name;
      o.textContent = `${v.name}${v.installed ? "(b" + (v.local_build ?? "?") + ")" : "(未安装)"}`;
      sel.appendChild(o);
    }
    sel.value = r.active || "";
    if (PROF) PROF.ActiveLlamaVariant = r.active || PROF.ActiveLlamaVariant || "";
    const cb = $("comboBackend");
    cb.value = (r.backend_choice || "").toLowerCase();
    $("backendHint").dataset.auto = r.backend_auto || r.backend || "vulkan";
    // 文案同 CS BackendChoice.Hint: "生效: vulkan（自动检测）" / "生效: rocm（手动）"
    $("backendHint").textContent = r.backend_choice
      ? "生效: " + r.backend + "（手动）"
      : "生效: " + (r.backend || "?") + "（自动检测）";
  } catch (e) { /* ignore */ }
}
/* 变体表是每方案独立、且由服务端(安装/添加/扫描/切换/移除)改写的: 客户端手里那份 PROF 会陈旧。
   之后的 collectProfile() 再把陈旧列表写回配置就会把刚加的变体抹掉, 所以变体操作之后只把
   **变体相关三个字段**按服务端现状对齐, 不碰页面上其它未保存的编辑。 */
async function syncVariantFields() {
  const b = await api("bootstrap", {}, 20000);
  const name = (b.config && b.config.CurrentProfile) || CFG.CurrentProfile;
  const sp = (b.config && b.config.Profiles && b.config.Profiles[name]) || null;
  if (!sp) return;
  CFG.Profiles = CFG.Profiles || {};
  CFG.Profiles[name] = Object.assign(CFG.Profiles[name] || {}, {
    LlamaVariants: sp.LlamaVariants, ActiveLlamaVariant: sp.ActiveLlamaVariant, LlamaDir: sp.LlamaDir });
  Object.assign(PROF, { LlamaVariants: sp.LlamaVariants, ActiveLlamaVariant: sp.ActiveLlamaVariant });
  if ((sp.LlamaDir || "") !== (PROF.LlamaDir || "") || $("inLlamaDir").value.trim() !== (sp.LlamaDir || "")) {
    PROF.LlamaDir = sp.LlamaDir || "";
    $("inLlamaDir").value = PROF.LlamaDir;
    refreshPreview();
  }
}
async function installVariantDialog() {
  const box = document.createElement("div");
  box.innerHTML = `
    <div class="tiny" style="margin-bottom:4px">仓库链接(完整 URL,自动解析 owner/repo,兼容 .git 与 /tree//releases 链接):</div>
    <input type="text" id="vRepo" class="mono" style="width:100%">
    <div class="tiny" style="margin:6px 0 4px">名称(自动带出可改):</div>
    <input type="text" id="vName" style="width:100%">
    <div class="tiny" style="margin:6px 0 4px">目录(自动建议,与现有 llama.cpp 并排):</div>
    <div style="display:flex;gap:6px">
      <input type="text" id="vDir" class="mono fill">
      <button id="vBrowse">浏览…</button>
    </div>
    <div class="tiny" id="vHint" style="margin-top:6px"></div>`;
  const repoIn = box.querySelector("#vRepo"), nameIn = box.querySelector("#vName"),
        dirIn = box.querySelector("#vDir"), hint = box.querySelector("#vHint");
  repoIn.addEventListener("change", async () => {
    if (!repoIn.value.trim()) return;
    try {
      const r = await api("toolchains/parse_repo", { url: repoIn.value.trim() });
      if (r.error) { hint.textContent = r.error; return; }
      nameIn.value = r.name;
      dirIn.value = r.dir;
      hint.textContent = `仓库 ${r.repo} · 后端 ${r.backend}`;
    } catch (e) { hint.textContent = e.message; }
  });
  box.querySelector("#vBrowse").onclick = async () => {
    const v = await browsePicker("dir");
    if (v) dirIn.value = v;
  };
  const v = await showModal({
    title: "＋ 安装新变体", body: "", extra: box,
    buttons: [{ label: "取消", value: null }, { label: "安装", cls: "primary", value: "__ok__" }]
  });
  if (v !== "__ok__") return;
  const job = await api("toolchains/variants/install", {
    repo: repoIn.value.trim(), name: nameIn.value.trim(), dir: dirIn.value.trim()
  });
  const seen = new Set();
  const r = await pollJobInto(job.job, undefined, seen);
  await syncVariantFields();
  await refreshVariants();
  if (r.status === "done" && r.result?.ok) showNotice(String(r.result.msg).split("\n")[0], "success");
  else if (r.status !== "done") showNotice("变体安装失败", true);
}

/* 「＋ 添加已安装」: 把磁盘上已有的 llama.cpp 目录登记为变体(与 Windows 版同语义)。
   目录文件由用户自行管理,「检查更新」按所填仓库进行; fork 填自己的仓库,官方构建留空。 */
async function addInstalledVariantDialog() {
  const box = document.createElement("div");
  box.innerHTML = `
    <div class="tiny" style="margin-bottom:4px">程序目录(含 llama-server,也找过 bin、build/bin 等子目录):</div>
    <div style="display:flex;gap:6px">
      <input type="text" id="vDir2" class="mono fill">
      <button id="vBrowse2">浏览…</button>
    </div>
    <div class="tiny" style="margin:6px 0 4px">名称:</div>
    <input type="text" id="vName2" style="width:100%">
    <div class="tiny" style="margin:6px 0 4px">仓库(owner/repo,可选;fork 填自己的仓库,官方构建留空=默认 ggml-org/llama.cpp):</div>
    <input type="text" id="vRepo2" style="width:100%">
    <div class="tiny" id="vHint2" style="margin-top:6px"></div>`;
  const dirIn = box.querySelector("#vDir2"), nameIn = box.querySelector("#vName2"),
        repoIn = box.querySelector("#vRepo2"), hint = box.querySelector("#vHint2");
  box.querySelector("#vBrowse2").onclick = async () => {
    const v = await browsePicker("dir");
    if (v) {
      dirIn.value = v;
      if (!nameIn.value.trim()) nameIn.value = v.split("/").filter(Boolean).pop() || "";
    }
  };
  const v = await showModal({
    title: "＋ 添加已安装", body: "", extra: box,
    buttons: [{ label: "取消", value: null }, { label: "添加", cls: "primary", value: "__ok__" }]
  });
  if (v !== "__ok__") return;
  const r = await api("toolchains/variants/add_installed", {
    dir: dirIn.value.trim(), name: nameIn.value.trim(), repo: repoIn.value.trim()
  });
  if (r.error) { showNotice(r.error, true); return; }
  await syncVariantFields();
  await refreshVariants();
  showNotice(r.msg, "success");
}

/* ============================ 启动/停止流程 ============================= */
let START_BUSY = false;
async function startLlama() {
  if (START_BUSY) return;
  START_BUSY = true;
  try { await _startLlamaInner(); }
  catch (e) { showNotice("启动失败: " + (e.message || e), true); }
  finally { START_BUSY = false; }
}
async function _startLlamaInner() {
  const prof = collectProfile();
  let r;
  try { r = await api("llama/start", { profile: prof }); }
  catch (e) { showNotice("启动失败: " + e.message, true); return; }
  if (r.need_confirm) {
    const k = r.need_confirm.kind;
    if (k === "safetensors") {
      const v = await showModal({
        title: "自动转换 safetensors → GGUF",
        body: mEsc(r.need_confirm.message),
        buttons: [{ label: "取消", value: "cancel" }, { label: "Q8_0(省一半)", value: "q8_0" }, { label: "F16(精度优先)", cls: "primary", value: "f16" }]
      });
      if (v === "cancel") { logLine("--- 已取消:模型为 safetensors,未转换 ---"); return; }
      const rr = await api("llama/start", { profile: prof, confirm: { done: true, convert_dir: r.need_confirm.dir, outtype: v } });
      if (rr.error) showNotice("启动失败: " + rr.error, true);
      return;
    }
    if (k === "build_error") { showNotice(r.need_confirm.message, true); return; }
    if (k === "empty") { showNotice("Empty", true); return; }
    // confirm:参数剔除 → 显存 → qwen35(一次汇总,顺序与 CS 一致;装得下也确认,信息级)
    const nc = r.need_confirm;
    let msg = "";
    if (nc.violations && nc.violations.length) {
      msg += "以下参数未通过依赖/校验检查,将被剔除:\n\n" + nc.violations.map(v => " • " + v).join("\n") + "\n\n";
    }
    // vram_fits 三态: true=在范围内 / false=超出 / null|undefined=探针没读到显存(不得替用户
    // 断言"装得下", 也不能报"超出" —— 对齐 CS 的"未取到显卡显存信息,无法判断")
    const vramUnknown = !!nc.vram && nc.vram_fits !== true && nc.vram_fits !== false;
    const vramOver = !!nc.vram && nc.vram_fits === false;
    if (nc.vram) {
      msg += nc.vram + "\n\n判断: " + (vramOver
        ? "超出可用范围,llama-server 很可能因显存耗尽而崩溃(bad allocation / GGML_ASSERT)"
        : (vramUnknown ? "未取到显卡显存信息,无法判断(按下面的估算自行确认)"
                       : "在可用范围内")) + "\n\n";
    }
    if (nc.qwen35) msg += "⚠ " + nc.qwen35 + "\n\n";
    const v = await showModal({
      title: vramOver ? "显存不足" : "显存预算",
      body: mEsc(msg.trim()),
      buttons: [{ label: "否,取消启动", value: "no" }, { label: vramOver ? "仍然启动" : "继续启动", cls: vramOver ? "danger" : "primary", value: "yes" }]
    });
    if (v !== "yes") { logLine("--- 启动已取消 ---"); return; }
    const rr = await api("llama/start", { profile: prof, confirm: { done: true } });
    if (rr.error) showNotice("启动失败: " + rr.error, true);
  }
}

/* 停止/重启(CS StopLlama_Click / RestartLlama_Click / RestartDsh_Click 同语义):
   停止要确认; 重启 = 等彻底退出(超时后重探真实状态)再按当前参数重拉(确认弹窗会再出一次)。 */
const RESTART_BUSY = { llama: false, dsh: false };
async function stopLlama() {
  if (!llamaBusyNow()) return;
  const v = await showModal({
    title: "停止 Llama", body: mEsc("确定要停止 Llama 服务吗？\n\n正在生成的内容会中断，模型加载/推理进度将丢失。"),
    buttons: [{ label: "取消", value: null }, { label: "停止", cls: "danger", value: "yes" }]
  });
  if (v !== "yes") return;
  setStatus($("lblLlamaStatus"), "stopping");
  const r = await api("llama/stop", {}, 30000);   // 停止链最坏 ≈13s(端口探针 10s + 杀树 3s)
  if (r.status === "stop_failed") showNotice("Llama 未能停止(进程仍在), 可再次点停止或手动结束进程", "error");
  await pollStatus();
}
async function waitGone(kind, timeoutMs) {
  const t0 = Date.now();
  for (;;) {
    let s; try { s = await api("status"); } catch (e) { s = null; }
    if (s) {
      LAST_STATUS = s;
      const busy = kind === "llama" ? llamaBusyNow() : dshBusyNow();
      if (!busy) return true;
    }
    if (Date.now() - t0 > timeoutMs) return false;
    await new Promise(r => setTimeout(r, 500));
  }
}
async function restartLlama() {
  if (RESTART_BUSY.llama) return;
  const v = await showModal({
    title: "重启 Llama", body: mEsc("停止后立即按当前参数重启。\n\n正在生成的内容会中断，模型加载/推理进度将丢失。"),
    buttons: [{ label: "取消", value: null }, { label: "重启", cls: "primary", value: "yes" }]
  });
  if (v !== "yes") return;
  RESTART_BUSY.llama = true;
  $("btnLlamaStart").disabled = $("btnLlamaStop").disabled = $("btnLlamaRestart").disabled = true;
  try {
    if (llamaBusyNow()) {
      logLine("--- [重启] 停止 Llama（等待彻底退出）…");
      setStatus($("lblLlamaStatus"), "restarting");
      await api("llama/stop", {}, 30000);
      // 超时兜底: stop 有"进程恰在检查与停止之间自行退出"的早退分支, 无界等待会让重启永久卡死
      const stopped = await waitGone("llama", 25000);
      if (!stopped) {
        logLine("--- [重启] Llama 未能在 20 秒内退出，已取消重启（可再次点停止后重启）---");
        showNotice("Llama 未能停止, 已取消重启", "error");
        return;
      }
    }
    logLine("--- [重启] 启动 Llama …");
    await startLlama();
  } catch (e) { showNotice("重启失败: " + (e.message || e), "error"); }
  finally { RESTART_BUSY.llama = false; await pollStatus(); }
}
async function restartDsh() {
  if (RESTART_BUSY.dsh) return;
  const v = await showModal({
    title: "重启 DSH", body: mEsc("全部停止后按当前界面方式重新拉起 DSH。\n\n确认重启?"),
    buttons: [{ label: "取消", value: null }, { label: "重启", cls: "primary", value: "yes" }]
  });
  if (v !== "yes") return;
  RESTART_BUSY.dsh = true;
  $("btnDshStart").disabled = $("btnDshStop").disabled = $("btnDshRestart").disabled = true;
  try {
    if (dshBusyNow()) {
      logLine("--- [重启] 停止 DSH（等待彻底退出）…");
      setStatus($("lblDshStatus"), "restarting");
      await api("dsh/stop", {}, 30000);
      const stopped = await waitGone("dsh", 40000);
      if (!stopped) {
        logLine("--- [重启] DSH 未能在 30 秒内退出，已取消重启（可再次点停止后重启）---");
        showNotice("DSH 未能停止, 已取消重启", "error");
        return;
      }
    }
    logLine("--- [重启] 启动 DSH …");
    await startDsh();
  } catch (e) { showNotice("重启失败: " + (e.message || e), "error"); }
  finally { RESTART_BUSY.dsh = false; await pollStatus(); }
}
/* 📷 监测页截图(CS Snapshot_Click 同语义): 页面把监测区矩形发给服务 → 窗口壳(WebKit)原生快照
   裁剪成 PNG 存「图片」目录。纯浏览器模式(无窗口壳)拿不到原生快照 —— 浏览器禁止导出
   foreignObject 画布 —— 回落为下载 SVG 矢量快照(内容相同, 矢量可无限放大)。 */
function _tsPad(n) { return String(n).padStart(2, "0"); }
async function snapshotMonitor() {
  if (MON_TAB !== "mon") $("mainTabMon").click();
  const scroller = $("monitorRoot");
  scroller.scrollTop = 0;
  await new Promise(r => setTimeout(r, 450));     // 等标签切换/滚动/一拍渲染落定
  const rc = $("monitorRoot").getBoundingClientRect();
  const j = await api("snapshot", { x: rc.left + window.scrollX, y: rc.top + window.scrollY,
                                    w: rc.width, h: rc.height });
  if (j.error) { showNotice("截图请求失败: " + j.error, "error"); return; }
  const t0 = Date.now();
  while (Date.now() - t0 < 6000) {
    await new Promise(r => setTimeout(r, 500));
    const r = await api("snapshot", { poll: true });
    if (r.done) {
      if (r.ok) { logLine("已保存监测快照: " + r.path); showNotice("已保存监测快照: " + r.path, "success"); }
      else if (r.fallback === "svg") return snapshotSvgFallback(r.error || "");
      else showNotice("保存监测快照失败: " + (r.error || ""), "error");
      return;
    }
  }
  // 无窗口壳(纯浏览器模式): 回落 SVG 矢量快照
  return snapshotSvgFallback("");
}

/* 矢量快照回落: 无窗口壳, 或窗口壳缺 python3-gi-cairo 导不出 PNG */
async function snapshotSvgFallback(why) {
  const rc = $("monitorRoot").getBoundingClientRect();
  const snap = $("monitorRoot").cloneNode(true);
  const src = $("monitorRoot").querySelectorAll("*"), dst = snap.querySelectorAll("*");
  const PROPS = ["display", "position", "color", "background-color", "font-size", "font-weight",
    "font-family", "line-height", "border", "border-radius", "padding", "margin", "width", "height",
    "flex", "flex-direction", "flex-wrap", "gap", "grid-template-columns", "align-items",
    "justify-content", "overflow", "text-align", "white-space", "min-height", "min-width", "opacity"];
  for (let i = 0; i < src.length; i++) {
    const cs = getComputedStyle(src[i]);
    let t = "";
    for (const p of PROPS) { const v = cs.getPropertyValue(p); if (v) t += p + ":" + v + ";"; }
    dst[i].setAttribute("style", t);
    if (src[i] instanceof SVGElement) dst[i].setAttribute("style", t + "fill:" + cs.fill + ";stroke:" + cs.stroke + ";");
  }
  const W = Math.ceil(rc.width), H = Math.ceil($("monitorRoot").scrollHeight);
  snap.style.cssText += ";width:" + W + "px;height:" + H + "px;overflow:visible;max-height:none;background:" +
    getComputedStyle(document.body).backgroundColor;
  const svg = '<svg xmlns="http://www.w3.org/2000/svg" width="' + W + '" height="' + H + '">' +
    '<foreignObject width="100%" height="100%">' + new XMLSerializer().serializeToString(snap) + "</foreignObject></svg>";
  const ts = new Date();
  const name = "monitor-" + ts.getFullYear() + _tsPad(ts.getMonth() + 1) + _tsPad(ts.getDate()) + "-" +
    _tsPad(ts.getHours()) + _tsPad(ts.getMinutes()) + _tsPad(ts.getSeconds()) + ".svg";
  const a = document.createElement("a");
  a.href = URL.createObjectURL(new Blob([svg], { type: "image/svg+xml;charset=utf-8" }));
  a.download = name; a.click();
  logLine("已保存监测快照(矢量): " + name);
  showNotice("已保存矢量快照 " + name + "。" + (why ? " " + why + "。" : "浏览器模式无原生截图能力, 窗口模式下为 PNG。"), "warn");
}

async function startDsh() {
  if (START_BUSY) return;
  START_BUSY = true;
  try { await _startDshInner(); }
  catch (e) { showNotice("DSH 启动失败: " + (e.message || e), true); }
  finally { START_BUSY = false; }
}
async function _startDshInner() {
  const prof = collectProfile();
  let r;
  try { r = await api("dsh/start", { profile: prof }, 45000); }   // 端口/git 探测最坏 25s
  catch (e) { showNotice("DSH 启动失败: " + e.message, true); return; }
  if (r.need_rebuild) {
    const v = await showModal({
      title: "DSH 仓库已升级",
      body: mEsc(r.need_rebuild.message),
      buttons: [{ label: "否,跳过重建直接启动", value: "no" }, { label: "是,自动重建后启动", cls: "primary", value: "yes" }]
    });
    const rr = await api(v === "yes" ? "dsh/rebuild_and_start" : "dsh/start_inner", { profile: prof }, 45000);
    if (rr.error) showNotice("DSH: " + rr.error, true);
    return;
  }
  if (r.error) showNotice("DSH: " + r.error, true);
}

function logLine(t) { LOG_LINES.push(t); $("logArea").value = LOG_LINES.join("\n"); }

/* ============================== 方案操作 ================================ */
function renderProfileCombo() {
  const sel = $("comboProfile");
  sel.innerHTML = "";
  for (const name of Object.keys(CFG.Profiles || {})) {
    const o = document.createElement("option"); o.value = name; o.textContent = name;
    sel.appendChild(o);
  }
  sel.value = CFG.CurrentProfile;
}
let _switchChain = Promise.resolve();
async function switchProfile(name) {
  // 串行化: 上一次切换的 saveConfigFile 未返回时再次切换, 会把仍是上一方案的 UI 状态
  // collectProfile() 写进新方案名并持久化(方案串写污染)。排队执行保证先落盘再切。
  const run = _switchChain.then(async () => {
    await saveProfileToCfg(false);
    CFG.CurrentProfile = name;
    PROF = CFG.Profiles[name];
    const r = await saveConfigFile(false);
    // 服务端已做变体目录对账(激活变体 Dir 为权威): 以返回的 config 为准,
    // 否则带着客户端旧文本框值切方案会把目录串到新方案的激活变体上(Windows 修过的同款 bug)
    if (r && r.config) {
      CFG = r.config;
      PROF = CFG.Profiles[name] || PROF;
    }
    applyProfile(PROF);
    await refreshVariants();  // 方案切换后变体列表必须跟着换(变体表是每方案独立的)
    refreshPreview();
  });
  _switchChain = run.catch(() => {});
  return run;
}
async function saveProfileToCfg(refresh = true) {
  const name = CFG.CurrentProfile;
  if (!CFG.Profiles[name]) CFG.Profiles[name] = {};
  CFG.Profiles[name] = collectProfile();
  if (refresh) await saveConfigFile();
}
async function saveConfigFile(notify = true) {
  const r = await api("config/save", { config: CFG });
  if (notify) logLine("[配置] 已保存: " + r.path);
  return r;  // 服务端对账后的 config; switchProfile 用它覆盖客户端旧状态
}

/* ============================== 更新检查 ================================ */
async function checkUpdateLlama(name) {
  name = String(name || $("comboVariant").value || "").trim();
  if (!name) { showNotice("还没有任何版本: 请在「🗂 管理引擎版本」里安装或添加", "warn"); return; }
  showNotice("正在查询上游版本(GitHub API 直连+镜像, 通常几秒)…");
  // 服务端一次上游查询的预算约 22s, 前端必须比它更耐心, 否则先被浏览器中止
  const r = await api("toolchains/check_update", { name }, 30000);
  if (r.error) {
    logLine(`[更新] 版本「${name}」检查失败: ` + r.error);
    if (r.cause === "no_releases") {
      // 仓库确实没有 Releases(源码 fork)≠ 网络问题: 中性提示引导 git 更新, 不当报错吓人
      await showModal({
        title: "该仓库没有 Releases(源码 fork)",
        body: mEsc(r.error),
        buttons: [{ label: "知道了", cls: "primary", value: "ok" }]
      });
    } else if (r.hint) {
      await showModal({
        title: "llama.cpp 无法检查更新",
        body: mEsc(r.error + "\n\n" + r.hint),
        buttons: [{ label: "知道了", cls: "primary", value: "ok" }]
      });
    } else {
      showNotice(r.error, true);
    }
    return;
  }
  if (!r.installed) {
    logLine(`[更新] 版本「${name}」尚未安装(${r.dir || "未设目录"}), 没有可更新的程序`);
    showNotice(`版本「${name}」尚未安装(目录里没有 llama-server): 请用「＋ 安装新变体」, 或移除这条登记。`, "warn");
    return;
  }
  if ((r.shared_with || []).length) {
    // 同一目录被多个版本登记: 更新谁都是一起改, 服务端也会拒绝, 这里先把话说明白
    logLine(`[更新] 版本「${name}」的目录另被 ${r.shared_with.join("、")} 登记, 未检查`);
    showNotice(`版本「${name}」的目录同时被 ${r.shared_with.join("、")} 登记:\n${r.dir}\n更新会一并改掉它们。请先在「🗂 管理引擎版本」里移除多余登记(保留一个)。`, "warn");
    return;
  }
  const bsrc = r.backend_source === "detected" ? "按目录里已装的" : "按显卡/手选";
  if (r.up_to_date && !r.mismatch) {
    logLine(`[更新] 版本「${name}」已是最新(build ${r.local} ≥ ${r.latest}, 后端 ${r.backend})`);
    showNotice(`版本「${name}」已是最新(build ${r.local} ≥ 上游 ${r.latest})`, "success"); return;
  }
  // git checkout(fork/自建): 预编译覆盖必然被后端拒绝, 直接给出正确路径, 不弹注定失败的确认框
  if (r.in_git_checkout) {
    logLine(`[更新] 版本「${name}」目录在 git checkout 里, 预编译覆盖不适用(${r.dir})`);
    showNotice("该版本的目录在 git checkout 里(fork/自建): 本地 build 号与上游 release 不可比, "
      + "预编译包覆盖已被禁止; 更新请 git pull 后自行重建(checkout 根有 BUILD-*.md)", true);
    return;
  }
  let extra = "";
  if (r.mismatch) extra = `\n\n⚠ 本地 build ${r.local} 与上游 ${r.latest} 不一致(可能是分支/CI 构建)。若加载模型报 ggml type 错误,请删除该目录后重新安装。`;
  // 后端与检查/更新一致: 目录探测得到的后端优先于显卡自动(AMD 机上 ROCm 安装不会被 Vulkan 包覆盖)
  const v = await showModal({
    title: "llama.cpp 更新(版本「" + name + "」· " + (r.repo || "") + ")",
    body: mEsc(`变体: ${name}\n目录: ${r.dir ?? "?"}\n本地 build: ${r.local ?? "未知"}\n上游最新: ${r.latest}(${r.tag})\n后端: ${r.backend}(${bsrc})\n资产: ${r.asset_name}(${fmtN((r.size || 0) / GIB, 1)} GB)${extra}\n\n将下载并整目录覆盖到:\n  ${r.dir ?? "?"}\n\n（仅更新二进制,不触碰模型）`),
    buttons: [{ label: "取消", value: "no" }, { label: "更新", cls: "primary", value: "yes" }]
  });
  if (v !== "yes") return;
  logLine(`[更新] 版本「${name}」${r.local ?? "?"} → ${r.latest}, 后端 ${r.backend}(${bsrc}): 开始更新 ${r.dir}`);
  // 点名变体: 更新落到弹窗里展示的那个版本, 而不是"此刻的激活变体"
  const j = await api("toolchains/update", { name });
  if (j.error) { showNotice(j.error, true); return; }
  // 下载面板(CS DlPanel 同语义): 任务跑着的同时 1s 轮进度, 空闲即收
  const dlTimer = setInterval(async () => {
    try {
      if (!renderDlPanel((await api("toolchains/dl_state")).dl)) clearInterval(dlTimer);
    } catch { /* 状态查询失败不打断下载轮询 */ }
  }, 1000);
  try {
    const rr = await pollJobInto(j.job, undefined, new Set());
    if (rr.status === "done" && rr.result?.ok) showNotice(String(rr.result.msg).split("\n")[0], "success");
    else showNotice("更新失败: " + (rr.result?.msg || rr.result?.error || ""), "error");
  } finally {
    clearInterval(dlTimer);
    renderDlPanel(null);
    await syncVariantFields();
    await refreshVariants();
  }
}

/* 下载面板: 标题「下载中 P%（a/bMB）· 源 …」+ 进度条 + 速度; 无在途下载时收面板 */
function renderDlPanel(dl) {
  const p = $("dlPanel");
  if (!dl || !dl.active) { p.style.display = "none"; return false; }
  p.style.display = "";
  const tot = dl.total || 0, got = dl.got || 0;
  const pct = dl.pct != null ? dl.pct : (tot > 0 ? got * 100 / tot : null);
  $("dlTitle").textContent = pct != null
    ? `下载中 ${fmtN(pct, 0)}%（${fmtN(got / 1048576, 1)}/${fmtN(tot / 1048576, 1)}MB）· 源 ${dl.src || "?"}`
    : `下载中 ${fmtN(got / 1048576, 1)}MB · 源 ${dl.src || "?"}`;
  $("dlFill").style.width = pct != null ? Math.min(100, pct).toFixed(1) + "%" : "0";
  $("dlSpeed").textContent = dl.bps > 0 ? fmtN(dl.bps / 1048576, 2) + " MB/s" : "…";
  return true;
}
/* 🔍 扫描本机(CS LlamaScanService 同语义): 服务端全盘找 llama-server 安装,
   弹窗勾选 + 可改名, 逐个走 toolchains/add_installed 登记(血缘/目标闸在同端点生效) */
async function scanLlamaInstalls() {
  showNotice("正在全盘扫描 llama-server 安装(上限 60s), 结果出来后弹窗勾选登记…");
  const j = await api("toolchains/scan");
  if (j.error) { showNotice(j.error, true); return; }
  const rr = await pollJobInto(j.job, undefined, new Set());
  if (rr.status !== "done" || !rr.result?.ok) return;
  const hits = rr.result.hits || [];
  if (!hits.length) { showNotice("扫描完成: 本机没有发现 llama-server 安装", "warn"); return; }
  const box = document.createElement("div");
  const rows = [];
  for (const h of hits) {
    const row = document.createElement("div");
    row.className = "scanRow";
    const info = `${h.dir}${h.build ? " · b" + h.build : ""}` +
      `${h.is_git_checkout ? " · git checkout" + (h.repo ? ": " + h.repo : "") : ""}` +
      `${h.already_registered ? " · 已登记" : ""}`;
    row.innerHTML = `<input type="checkbox" ${h.already_registered ? "disabled" : "checked"}>
      <input type="text" class="scanName" value="${mEsc(h.name)}" ${h.already_registered ? "disabled" : ""}>
      <span class="scanInfo" title="${mEsc(h.dir)}">${mEsc(info)}</span>`;
    rows.push({ hit: h, row });
    box.appendChild(row);
  }
  const unreg = hits.filter(h => !h.already_registered).length;
  const head = document.createElement("div");
  head.className = "tiny";
  head.style.marginBottom = "6px";
  head.textContent = `发现 ${hits.length} 处引擎安装（未登记 ${unreg} 处）。勾选要登记为版本的项：`;
  head.innerHTML += `<div style="margin-top:4px;color:var(--weak)">登记只加进版本列表、不复制/移动任何文件，也不切换当前选中的版本；Llama 运行中可登记。git checkout 目录（fork 自建）不适用预编译「检查更新」覆盖，其更新方式是 git pull 后重建。</div>`;
  box.insertBefore(head, box.firstChild);
  const v = await showModal({
    title: "扫描本机引擎安装",
    extra: box,
    buttons: [{ label: "取消", value: "no" }, { label: `✓ 登记所选 (${unreg})`, cls: "primary", value: "yes" }]
  });
  if (v !== "yes") return;
  let added = 0; const errs = []; let picked = 0; const addedNames = new Set();
  for (const { hit, row } of rows) {
    const cb = row.querySelector("input[type=checkbox]");
    if (!cb.checked) continue;
    picked++;
    // 名称去重(CS UniqueVariantName): 冲突追加「 (2)」「 (3)」
    let name = row.querySelector(".scanName").value.trim();
    if (!name) { errs.push("(未命名): 名称不能为空"); continue; }
    // 名称去重按**服务端现状**(同 CS UniqueVariantName): 循环里刚登记的名字也在内
    const taken = new Set([...(PROF.LlamaVariants || []).map(x => x.Name), ...addedNames]);
    if (taken.has(name)) {
      let n = 2; while (taken.has(name + " (" + n + ")")) n++;
      name = name + " (" + n + ")";
    }
    addedNames.add(name);
    logLine(`[变体] 扫描登记「${name}」→ ${hit.dir}（仓库 ${hit.repo || "ggml-org/llama.cpp"}）`);
    // 路由全名是 toolchains/variants/add_installed(2026-12-05 真机: 这里写成了
    // toolchains/add_installed → 服务端 "unknown api" → 扫到的版本一个都登记不上)。
    // 不带 profile: 登记只改服务端的变体表, 客户端那份陈旧方案不该参与。
    const r = await api("toolchains/variants/add_installed",
      { name, dir: hit.dir, repo: hit.repo || "", activate: false });
    if (r.error) errs.push(name + ": " + String(r.error).split("\n")[0]);
    else added++;
  }
  await syncVariantFields();
  await refreshVariants();
  if (!picked) { showNotice("没有勾选任何条目, 未登记"); return; }
  if (errs.length) showNotice(`已登记 ${added} 个; ${errs.length} 个失败:\n${errs.join("\n")}`, "warn");
  else if (added) showNotice(`已登记 ${added} 个版本(未切换当前版本)`, "success");
}

/* 🗂 管理引擎版本(CS LlamaManagerWindow 同构): 表头行(刷新 + 摘要) / 变体列表 /
   按钮行(安装·添加已安装·扫描本机·检查更新·设为当前·移除) / 下载面板 / 日志。
   「检查更新」「设为当前」「移除」都作用于**列表里选中的那一行**(双击行 = 设为当前)。
   2026-12-05 用户反馈: 这些按钮原先全挤在主页「变体」一行里, 且更新只认激活变体。 */
async function llamaManager() {
  const box = document.createElement("div");
  box.style.cssText = "display:flex;flex-direction:column;flex:1 1 auto;min-height:0";
  box.innerHTML = `
    <div class="mgrHead"><button id="mgrRefresh" class="envBtn" title="重新读取各版本的安装状态/build/后端">⟳ 刷新</button>
      <span class="mgrHeadText" id="mgrHead">正在读取变体状态...</span></div>
    <div class="mgrList"><table class="mgrTable">
      <thead><tr><th>变体</th><th>状态</th><th>Build</th><th>后端</th><th>仓库</th><th>目录</th></tr></thead>
      <tbody id="mgrRows"></tbody></table></div>
    <div class="mgrOps">
      <button id="mgrInstall" class="envBtn w120" title="从 GitHub Releases 下载安装其它 llama.cpp 分支，与现有版本并存">＋ 安装新变体</button>
      <button id="mgrAdd" class="envBtn w120" title="把已有 llama.cpp 程序目录注册为版本">＋ 添加已安装</button>
      <button id="mgrScan" class="envBtn w110" title="检索本机全部 llama-server 安装，勾选登记为版本">🔍 扫描本机</button>
      <button id="mgrUpd" class="envBtn w110" title="更新选中的版本（进度见下方面板；git checkout 被拒绝；保持该目录已装的后端）">🔄 检查更新</button>
      <button id="mgrActive" class="envBtn w110" title="设为当前版本（Llama 运行中不可切换）">⭐ 设为当前</button>
      <button id="mgrRemove" class="envBtn w110" title="移除选中版本（不删文件；至少保留一个）">🗑 移除变体</button>
    </div>
    <div id="mgrDl"></div>
    <textarea id="mgrLog" class="mgrLog mono" readonly spellcheck="false"></textarea>`;
  const q = (id) => box.querySelector("#" + id);
  const logEl = q("mgrLog");
  const mlog = (t) => { logEl.value += t + "\n"; logEl.scrollTop = logEl.scrollHeight; };
  let data = null, busy = false, selName = "";
  const selected = () => (data && (data.variants || []).find(v => v.name === selName)) || null;

  const buttons = () => {
    const vs = (data && data.variants) || [], hasSel = !!selected();
    const running = !!(data && data.running);
    q("mgrUpd").disabled = !hasSel || busy;
    q("mgrActive").disabled = !hasSel || busy || running;
    q("mgrRemove").disabled = !hasSel || busy || vs.length <= 1;
    for (const id of ["mgrInstall", "mgrAdd", "mgrScan", "mgrRefresh"]) q(id).disabled = busy;
  };
  const render = () => {
    const vs = (data && data.variants) || [], running = !!(data && data.running);
    const tb = q("mgrRows");
    tb.innerHTML = "";
    for (const v of vs) {
      const tr = document.createElement("tr");
      const state = v.name === data.active ? "★ 当前" : (v.installed ? "" : "未安装");
      const backend = v.installed ? ({ rocm: "ROCm", cuda: "CUDA", sycl: "SYCL", vulkan: "Vulkan" }[v.backend] || "CPU") : "";
      const cells = [v.name, state,
        v.installed ? ("b" + (v.local_build ?? "?")) : "—", backend, v.repo || "", v.dir || ""];
      cells.forEach((c, i) => {
        const td = document.createElement("td");
        td.textContent = c;
        if (i === 5) { td.className = "mgrDir"; td.title = v.dir || ""; }
        if (i === 0 && v.git_checkout) td.title = "目录在 git checkout 里: 不适用预编译覆盖更新";
        tr.appendChild(td);
      });
      if (v.name === selName) tr.classList.add("sel");
      tr.onclick = () => { selName = v.name; tb.querySelectorAll("tr").forEach(x => x.classList.remove("sel")); tr.classList.add("sel"); buttons(); };
      tr.ondblclick = () => { selName = v.name; render(); q("mgrActive").click(); };
      tb.appendChild(tr);
    }
    q("mgrHead").textContent = "当前激活: " + ((data && data.active) || "(无)") + " · 变体 " + vs.length + " 个"
      + (running ? " · ⚠ 引擎运行中（切换/更新被禁）" : "");
    buttons();
  };
  const reload = async () => {
    try { data = await api("toolchains/variants", {}, 30000); }
    catch (e) { mlog("读取变体状态失败: " + e.message); data = null; }
    if (data && !selected()) selName = (data.variants || [{}])[0]?.name || "";
    render();
  };
  const after = async () => { await reload(); await syncVariantFields(); await refreshVariants(); };
  const run = (fn) => async () => {
    if (busy) return;
    busy = true; buttons();
    try { await fn(); }
    catch (e) { mlog("出错: " + (e.message || e)); showNotice(e.message || String(e), "error"); }
    finally { busy = false; await after(); }
  };
  q("mgrRefresh").onclick = run(async () => {});
  q("mgrInstall").onclick = run(() => installVariantDialog());
  q("mgrAdd").onclick = run(() => addInstalledVariantDialog());
  q("mgrScan").onclick = run(() => scanLlamaInstalls());
  q("mgrUpd").onclick = run(() => checkUpdateLlama(selName));
  q("mgrActive").onclick = run(async () => {
    const v = selected(); if (!v) return;
    const r = await api("toolchains/variants/switch", { name: v.name });
    if (r.error) { showNotice(r.error, true); return; }
    mlog("[版本] 已切换当前版本: " + v.name + "（仓库 " + (v.repo || "") + "）");
    showNotice(r.msg || ("已切换到 " + v.name));
    refreshPreview();
  });
  q("mgrRemove").onclick = run(async () => {
    const v = selected(); if (!v) return;
    const r0 = await showModal({ title: "移除版本",
      body: mEsc(`从列表移除版本「${v.name}」？\n（不删除磁盘上的程序文件；至少保留一个版本）`),
      buttons: [{ label: "取消", value: null }, { label: "移除", cls: "danger", value: "yes" }] });
    if (r0 !== "yes") return;
    const r = await api("toolchains/variants/remove", { name: v.name });
    if (r.error) { showNotice(r.error, true); return; }
    mlog("[版本] 已移除: " + v.name);
    selName = "";
  });

  // 下载面板挪进弹窗(CS 的 DlPanel 就在管理窗口里), 关闭时放回主页占位处
  const home = $("dlPanelHome"), dl = $("dlPanel"), dlPrev = dl.parentNode;
  q("mgrDl").appendChild(dl);
  const prevLog = _jobLogEl;
  _jobLogEl = logEl;
  busy = true; buttons();
  try {
    await reload();
    busy = false; buttons();
    await showModal({ title: "🦙 引擎版本管理（llama.cpp）", body: "", extra: box, wide: true,
      buttons: [{ label: "关闭", cls: "primary", value: "close" }] });
  } finally {
    _jobLogEl = prevLog;
    busy = false;
    dl.style.display = "none";
    (home || dlPrev).appendChild(dl);
    await syncVariantFields();
    await refreshVariants();
  }
}

/* 模型自动填充(CS AutoFill 同语义): alias 只在为空或仍等于上次自动值时覆盖(用户手改过的不动);
   目录/分片/safetensors 提示; 同目录恰有 1 个 mmproj*.gguf 且 mmproj 框为空时自动关联。 */
let _lastAutoAlias = "";
async function autoFillModel() {
  const raw = $("inModel").value.trim();
  const base = raw.split(/[\\/]/).pop() || "";
  const stem = base.replace(/\.[^.]+$/, "");
  const aliasD = SCHEMA.params.find(x => x.role === "alias");
  if (aliasD && stem) {
    const cur = String(UI_VAL["alias"]?.Value ?? "");
    if (!cur || cur === _lastAutoAlias) {
      UI_VAL["alias"] = { Enabled: true, Value: stem };
      _lastAutoAlias = stem;
      const el = $("pv_" + cssId("alias"));
      if (el) el.value = stem;
      schedulePreview();
    }
  }
  const hints = [];
  if (/\.safetensors$/i.test(base)) {
    hints.push(`[提示] ${base} 是 safetensors, 需先转 GGUF: python convert_hf_to_gguf.py "<目录>" --outfile model.gguf`);
  } else if (/-\d{5}-of-\d{5}\.gguf$/i.test(base)) {
    hints.push(`[提示] 检测到分片 GGUF: llama.cpp 会自动加载同目录其余分片，请勿移动/改名`);
  }
  // mmproj 自动关联: 仅当 mmproj 路径框为空
  if (raw && !$("inMmproj").value.trim()) {
    try {
      const dirPath = raw.includes("/") ? raw.slice(0, raw.lastIndexOf("/")) : ".";
      const b = await api("browse", { path: dirPath }, 15000);
      const mms = (b.files || []).map(f => f.name).filter(n => /^mmproj.*\.gguf$/i.test(n));
      if (mms.length === 1) {
        $("inMmproj").value = (b.path || dirPath).replace(/\/$/, "") + "/" + mms[0];
        hints.push(`[提示] 已自动关联同目录多模态投影仪: ${mms[0]}`);
        schedulePreview();
      } else if (mms.length > 1) {
        hints.push(`[提示] 同目录发现 ${mms.length} 个 mmproj 文件，请手动选择(浏览...)`);
      }
    } catch (e) { /* 目录读不到: 不提示, 不打断输入 */ }
  }
  for (const h of hints) logLine(h);
}

/* 📦 备份 / 📥 恢复插件环境(CS DshBackupService 同语义; 服务端 dshbackup.py 执行) */
function _tsName() {
  const t = new Date(), pad = n => String(n).padStart(2, "0");
  return "" + t.getFullYear() + pad(t.getMonth() + 1) + pad(t.getDate()) + "-" + pad(t.getHours()) + pad(t.getMinutes()) + pad(t.getSeconds());
}
async function backupDshEnv() {
  const profName = "web";
  const box = document.createElement("div");
  box.innerHTML = `<div class="tiny">备份文件(zip)保存路径(目录须已存在;只读磁盘, DSH 运行中也可备份):</div>
    <input type="text" id="bkOut" class="mono" style="width:100%" value="${mEsc((CFG_DIR || "") + "/DSH-plugin-backup-" + profName + "-" + _tsName() + ".zip")}">
    <div class="tiny" style="margin-top:6px">内容: profile 配置层(package.json / cordis.patch.yml / 市场状态 / 豁免表 / 锁定表 / 本地 tgz) + node_modules 整树(排除 pnpm 机器元数据), 带逐文件 sha256 清单, 可带到其它电脑(含 Linux)离线恢复。</div>`;
  const v = await showModal({ title: "📦 备份 DSH 插件环境", body: "", extra: box,
    buttons: [{ label: "取消", value: null }, { label: "开始备份", cls: "primary", value: "__ok__" }] });
  if (v !== "__ok__") return;
  const out = box.querySelector("#bkOut").value.trim();
  if (!out) { showNotice("请填写备份文件路径", "warn"); return; }
  const j = await api("dsh/backup", { profile: profName, out });
  if (j.error) { showNotice(j.error, "error"); return; }
  const rr = await pollJobInto(j.job, undefined, new Set());
  if (rr.status === "done" && rr.result?.ok) showNotice(rr.result.msg, "success");
  else showNotice("备份失败: " + (rr.result?.msg || rr.result?.error || ""), "error");
}
async function restoreDshEnv() {
  const box = document.createElement("div");
  box.innerHTML = `<div class="tiny">备份包(zip)路径:</div>
    <div style="display:flex;gap:6px"><input type="text" id="rsZip" class="mono fill"><button id="rsBrowse">浏览…</button></div>
    <div class="tiny" id="rsInfo" style="margin-top:6px">叠加恢复: 同名覆盖、本机独有保留, 覆盖前自动留底, 完成后自动兼容校验。<b>需先停止 DSH。</b></div>`;
  const zipIn = box.querySelector("#rsZip");
  box.querySelector("#rsBrowse").onclick = async () => { const v2 = await browsePicker("file"); if (v2) zipIn.value = v2; };
  zipIn.addEventListener("change", async () => {
    try {
      const r = await api("dsh/backup", { profile: "web", inspect: zipIn.value.trim() });
      const i = r.info || {};
      if (r.error || !i.ok) { box.querySelector("#rsInfo").textContent = "读取备份包失败: " + (r.error || i.error || ""); return; }
      box.querySelector("#rsInfo").textContent = `备份时间 ${i.created || "?"} · 来源 ${i.source_platform || "?"} · profile ${i.profile || "?"} · DSH ${i.dsh_head || "?"} · 文件 ${i.file_count} 个(${(i.total_bytes / 1048576).toFixed(1)} MB)`;
    } catch (e) { /* 留给提交时再校验 */ }
  });
  const v = await showModal({ title: "📥 恢复 DSH 插件环境", body: "", extra: box,
    buttons: [{ label: "取消", value: null }, { label: "恢复", cls: "primary", value: "__ok__" }] });
  if (v !== "__ok__") return;
  const zip = zipIn.value.trim();
  if (!zip) { showNotice("请选择备份包", "warn"); return; }
  const v2 = await showModal({ title: "确认恢复",
    body: mEsc(`恢复备份到 DSH「web」profile：同名覆盖、本机独有保留，覆盖前自动留底，完成后自动兼容校验。\n\n继续？（${zip.split("/").pop()}）`),
    buttons: [{ label: "取消", value: null }, { label: "恢复", cls: "primary", value: "yes" }] });
  if (v2 !== "yes") return;
  const j = await api("dsh/restore", { profile: "web", zip });
  if (j.error) { showNotice(j.error, "error"); return; }
  const rr = await pollJobInto(j.job, undefined, new Set());
  if (rr.status === "done" && rr.result?.ok) showNotice(rr.result.msg, rr.result.completed ? "success" : "warn");
  else showNotice("恢复失败: " + (rr.result?.msg || rr.result?.error || ""), "error");
}

async function checkUpdateDsh(dirArg) {
  // dirArg: 「指向上游并检查」递归复查时把刚指过上游的目录传进来 —— 弹窗开着时用户可能改了
  // 输入框, 重读会指向另一个目录(2026-12-06 审查)
  const dir = String(dirArg || $("inDshDir").value || "").trim();
  // 首次检查要抓全量历史: 实测 54s(直连被黑洞 → 20s 守卫 → 镜像) ~ 4 分钟+(直连细水长流,
  // 服务端 120s 封顶后转镜像)。以前给 30s, 前端必然先弃单, 用户只看到"请求超时", 后台其实
  // 还在查 —— 预算与服务端同量级(120s 直连 + 最多 3 个镜像 × 120s), 按钮期间置忙防重复点。
  const btn = $("btnUpdDsh");
  const oldTxt = btn ? btn.textContent : "";
  if (btn) { btn.disabled = true; btn.textContent = "⏳ 检查中..."; }
  try {
    return await _checkUpdateDshInner(dir);
  } finally {
    if (btn) { btn.disabled = false; btn.textContent = oldTxt; }
  }
}
async function _checkUpdateDshInner(dir) {
  const r = await api("update/check", { target: "dsh", dir }, 900000);
  if (r.error) {
    // "查不到" 不等于 "网络坏了": cause=not_dir/not_repo/no_remote/detached 时给出出路
    // (含该仓库的构建基线 commit), 否则用户会反复点按钮, 看起来就是功能不稳定。
    logLine("[更新] DSH 检查失败(cause=" + (r.cause || "?") + "): " + r.error);
    if (r.cause === "no_remote" && r.adoptable) {
      // 本地源码快照(单提交、无远端): 启动器知道上游是谁, 给一键指向而不是只报错
      const v = await showModal({
        title: "DSH 无法检查更新",
        body: mEsc(r.error + "\n\n" + r.hint),
        buttons: [{ label: "取消", value: null },
                  { label: "指向上游并检查", cls: "primary", value: "adopt" }]
      });
      if (v !== "adopt") return;
      const sr = await api("update/dsh_remote", { dir, url: r.upstream || "" });
      if (sr.error) { showNotice(sr.error, "error"); return; }
      logLine("[更新] " + sr.msg);
      return checkUpdateDsh(dir);
    }
    if (r.hint) {
      await showModal({
        title: "DSH 无法检查更新",
        body: mEsc(r.error + "\n\n" + r.hint),
        buttons: [{ label: "知道了", cls: "primary", value: "ok" }]
      });
    } else {
      showNotice("git 检查失败: " + r.error, true);
    }
    return;
  }
  if (r.behind === 0) { logLine("[更新] DSH 已是最新(branch " + r.branch + ")"); return; }
  if (r.shallow) {
    logLine(`[更新] DSH 是浅克隆(branch ${r.branch}, behind ${r.behind}): 深化后拉取`);
    const v = await showModal({
      title: "DSH 更新(浅克隆)",
      body: mEsc(`该目录是浅克隆(只抓了最近的历史), 与上游有共同历史, 可正常更新。\n\n将先 git fetch --deepen 补全历史再 pull --ff-only。\n继续?`),
      buttons: [{ label: "取消", value: "no" }, { label: "深化并拉取", cls: "primary", value: "yes" }]
    });
    if (v !== "yes") return;
    const rr = await api("update/do", { target: "dsh", dir }, 900000);
    logLine("[更新] DSH 浅克隆深化拉取: " + (rr.msg || rr.ok));
    showNotice(rr.msg || String(rr.ok), rr.ok ? "success" : "error");
    return;
  }
  if (r.snapshot) {
    // 单提交本地快照: 与上游无共同祖先, pull --ff-only 永远不成。更新=备份分支+对齐到上游
    const v = await showModal({
      title: "DSH 更新(本地快照)",
      body: mEsc(`该目录是本地源码快照(${r.head}):与上游历史无关联, 普通的 git pull 无法更新它, 落后 ${r.behind} 个提交。\n\n`
        + `将把 ${r.branch} 强制对齐到上游(git reset --hard;旧快照保留为 launcher-snapshot-* 分支)。\n`
        + `要求工作区完全干净;⚠ 已忽略的本地文件若与上游文件同名会被覆盖;完成后需「🔨 重建 DSH」。\n\n继续?`),
      buttons: [{ label: "取消", value: "no" }, { label: "对齐到上游", cls: "primary", value: "yes" }]
    });
    if (v !== "yes") return;
    const rr = await api("update/do", { target: "dsh", dir }, 900000);
    logLine("[更新] DSH 快照对齐: " + (rr.msg || rr.ok));
    showNotice(rr.msg || String(rr.ok), rr.ok ? "success" : "error");
    return;
  }
  if (r.ahead > 0 && !r.snapshot) { showNotice(`本地有 ${r.ahead} 个未推送提交,不自动更新;请先处理本地改动。`, "warn"); return; }
  if (r.cause === "no_upstream_branch") { showNotice(r.error + "\n上游没有同名分支, 无法比对; 请在 DSH 目录手动处理分支。", "error", 25000); return; }
  const v = await showModal({
    title: "DSH 更新",
    body: mEsc(`branch ${r.branch}:落后 ${r.behind} 个提交。\n\n执行 git pull --ff-only?(升级后可能需要"🔨 重建 DSH")`),
    buttons: [{ label: "取消", value: "no" }, { label: "拉取", cls: "primary", value: "yes" }]
  });
  if (v !== "yes") return;
  // 服务端是同步 git pull(--ff-only 240s + 镜像 fetch 回退), 12s 默认必然前端先弃单
  const rr = await api("update/do", { target: "dsh", dir }, 900000);
  logLine("[更新] DSH pull: " + (rr.msg || rr.ok));
}

/* ============================== 插件管理 ================================ */
/* 🗂 插件管理 —— 同构 CS PluginManagerWindow:
   表头徽标行 / 列表(插件·版本·状态·依赖声明·peer 问题, 选中一行) /
   按钮行(⟳ 刷新·✅ 激活·⏻ 停用并锁定·⬆ 升级到最新·⚖ 版本豁免·🗑 卸载·📁 打开目录·📦 安装本地插件)。
   2026-12-05 之前是"每行一串小按钮 + 说明列", 与 Windows 形态不同; 现改为**作用于选中行**,
   操作后在弹窗内原地刷新(不再叠一层新弹窗)。 */
async function pluginManager() {
  const prof = collectProfile();
  let data = null, selName = "", busy = false;
  const box = document.createElement("div");
  box.style.cssText = "display:flex;flex-direction:column;flex:1 1 auto;min-height:0";
  box.innerHTML = `
    <div class="mgrHead"><button id="pmRefresh" class="envBtn" title="重新读取插件状态">⟳ 刷新</button>
      <span class="mgrHeadText" id="pmHead">正在读取插件状态...</span></div>
    <div class="mgrList"><table class="pmTable">
      <thead><tr><th>插件</th><th>版本</th><th>状态</th><th>依赖声明</th><th>peer 问题</th></tr></thead>
      <tbody id="pmRows"></tbody></table></div>
    <div class="ehint flush" id="pmDetail" style="margin:6px 0 0;max-height:64px;overflow:auto"></div>
    <div class="mgrOps">
      <button id="pmActivate" class="envBtn" title="把选中插件加回 bundles 并解除锁定">✅ 激活</button>
      <button id="pmToggle" class="envBtn" title="从 bundles 移除并写入锁定列表（启动器审计会自动维持停用）">⏻ 停用并锁定</button>
      <button id="pmUpgrade" class="envBtn" title="升级到注册表最新版（先预检门禁）">⬆ 升级到最新</button>
      <button id="pmExempt" class="envBtn" title="写入精确版本豁免：只跳过版本校验">⚖ 版本豁免</button>
      <button id="pmUninstall" class="envBtn" title="pnpm remove（需先停止 DSH）">🗑 卸载</button>
      <button id="pmOpenDir" class="envBtn" title="打开插件所在目录">📁 打开目录</button>
      <button id="pmInstall" class="envBtn" title="从本地目录 / tgz 安装插件">📦 安装本地插件</button>
    </div>`;
  const q = (id) => box.querySelector("#" + id);
  const selected = () => (data && (data.plugins || []).find(p => p.name === selName)) || null;

  const buttons = () => {
    const p = selected(), has = !!p;
    q("pmActivate").disabled = !has || busy || !(p.locked || !p.in_bundles);
    q("pmToggle").disabled = !has || busy || !(p.in_bundles && !p.locked);
    q("pmUpgrade").disabled = !has || busy || !(p.spec && !String(p.spec).startsWith("file:"));
    q("pmExempt").disabled = !has || busy || !(p.compatible === false && !p.exempted);
    q("pmUninstall").disabled = !has || busy;
    q("pmOpenDir").disabled = !has || busy || !p.dir;
    q("pmInstall").disabled = busy;
    q("pmRefresh").disabled = busy;
  };
  const render = () => {
    const items = (data && data.plugins) || [];
    const nErr = items.filter(p => (p.errors || []).length).length;
    const nPinned = items.filter(p => p.locked).length;
    q("pmHead").textContent = `DSH ${data.version || "?"} · 插件 ${items.length} 个 · 错误 ${nErr} · 锁定停用 ${nPinned} 个`
      + (data.dsh_running ? " · ⚠ DSH 运行中（升级/卸载/安装被拒）" : "");
    const tb = q("pmRows");
    tb.innerHTML = "";
    for (const p of items) {
      const tr = document.createElement("tr");
      const stateCls = p.state_label === "已启用" ? "" : (p.state_label === "被外部重新激活" ? "warnBadge" : "");
      const peerTxt = [
        ...(p.peer_issues || []).map(x => `${x.dep} ${x.range}(装 ${x.installed})`),
        ...((p.dead_peers || []).length ? ["死依赖: " + p.dead_peers.join(", ")] : []),
        ...((p.missing_specs || []).length ? ["缺依赖: " + p.missing_specs.join(", ")] : []),
        ...((p.peer_unknown || []).length ? ["未判定(需 DSH 源码树): " + p.peer_unknown.join(", ")] : []),
      ].join("\n") || "—";
      const cells = [
        `<td class="pmName"><b>${mEsc(p.name)}</b></td>`,
        `<td>${mEsc(p.version || "?")}${String(p.spec || "").startsWith("file:") ? ' <span class="mbadge">本地</span>' : ""}${p.exempted ? ' <span class="mbadge">已豁免</span>' : ""}</td>`,
        `<td><div class="pmBadges"><span class="mbadge ${stateCls}">${mEsc(p.state_label)}</span>${p.compatible ? "" : '<span class="mbadge warnBadge">peer 不兼容</span>'}${(p.dead_peers || []).length ? `<span class="mbadge warnBadge">死依赖 ${p.dead_peers.length}</span>` : ""}</div></td>`,
        `<td class="pmSpec" title="${mEsc(p.spec || "")}">${mEsc(p.spec || "(bundle)")}</td>`,
        `<td class="pmNote">${mEsc(peerTxt)}</td>`];
      tr.innerHTML = cells.join("");
      if (p.name === selName) tr.classList.add("sel");
      tr.onclick = () => { selName = p.name; render(); };
      tr.ondblclick = () => { selName = p.name; render(); if (!q("pmOpenDir").disabled) q("pmOpenDir").click(); };
      tb.appendChild(tr);
    }
    const p = selected();
    const notes = p ? (p.errors && p.errors.length ? p.errors : []) : [];
    q("pmDetail").textContent = p
      ? `${p.name}: ${(p.errors || []).length ? (p.errors || []).join("; ") : (p.dir || "")}`
      : "点击一行选中插件; 双击 = 打开目录";
    buttons();
  };
  const load = async () => {
    try {
      const r = await api("dsh/plugins/audit", { profile: prof });
      if (r.error) { showNotice(r.error, true); if (!data) throw new Error(r.error); return; }
      data = r;
      const items = data.plugins || [];
      if (!selected()) selName = (items[0] || {}).name || "";
    } catch (e) { if (!data) throw e; }
    render();
  };
  const act = (fn) => async () => {
    const p = selected();
    if (!p || busy) return;
    busy = true; buttons();
    try { await fn(p); }
    catch (e) { showNotice(e.message || String(e), "error"); }
    finally { busy = false; await load(); }
  };
  q("pmRefresh").onclick = act(async () => {});
  q("pmActivate").onclick = act(async (p) => {
    const rr = await api("dsh/plugins/set_active", { profile: prof, name: p.name, active: true });
    if (rr.error) { showNotice(rr.error, "error"); return; }
    showNotice(rr.msg || (p.locked ? "已启用并解锁" : "已激活"), "success");
  });
  q("pmToggle").onclick = act(async (p) => {
    const v2 = await showModal({
      title: "停用并锁定", body: mEsc(`停用并锁定 "${p.name}"?\n\n将从 dsh.profile.bundles 移除并写入锁定列表:\n· 即使被 DSH 网页端插件管理/市场插件写回,启动器审计也会自动移除\n· 适合 peer 版本错位、client 模块加载失败等需要长期停用的插件`),
      buttons: [{ label: "取消", value: null }, { label: "确认停用并锁定", cls: "danger", value: 1 }]
    });
    if (!v2) return;
    const rr = await api("dsh/plugins/set_active", { profile: prof, name: p.name, active: false });
    if (rr.error) { showNotice(rr.error, "error"); return; }
    showNotice(rr.msg || "已停用并锁定", "success");
  });
  q("pmUpgrade").onclick = act(async (p) => {
    const pv = await api("dsh/plugins/preview_update", { profile: prof, name: p.name }, 45000);   // registry 两个源各 15s
    if (pv.error) { showNotice(pv.error, true); return; }
    if (pv.up_to_date) { showNotice(`已是最新(${pv.installed})`); return; }
    let confirmMsg = `升级 ${p.name}: ${pv.installed} → ${pv.latest}?`;
    if (pv.gate_blocked) confirmMsg += `\n\n⚠ ${pv.concern || "可能被 DSH 门禁拒绝"}`;
    else if (pv.concern) confirmMsg += `\n\n⚠ ${pv.concern}`;
    const vv = await showModal({ title: "升级插件", body: mEsc(confirmMsg),
      buttons: [{ label: "取消", value: null }, { label: "升级", cls: "primary", value: 1 }] });
    if (!vv) return;
    const rr = await api("dsh/plugins/upgrade", { profile: prof, name: p.name }, 900000);   // pnpm add 上限 900s
    showNotice(rr.ok ? rr.msg : rr.error, !rr.ok ? "error" : "success");
  });
  q("pmExempt").onclick = act(async (p) => {
    const rr = await api("dsh/plugins/exempt", { profile: prof, name: p.name, version: p.version });
    if (rr.error) { showNotice(rr.error, "error"); return; }
    showNotice(rr.msg || "已写入版本豁免", "success");
  });
  q("pmUninstall").onclick = act(async (p) => {
    if (data.dsh_running) {
      await showModal({ title: "需要先停止 DSH", body: mEsc("该操作需要先停止 DSH（会运行 pnpm 修改插件目录）。"),
        buttons: [{ label: "确定", cls: "primary", value: 1 }] });
      return;
    }
    const v3 = await showModal({
      title: "卸载插件",
      body: mEsc(`卸载 "${p.name}"?\n\n将从 dsh.profile.bundles 移除并执行 pnpm remove ${p.name}。\n若其他插件依赖它（peer），那些插件会转为"缺依赖"状态。`),
      buttons: [{ label: "取消", value: null }, { label: "卸载", cls: "danger", value: "yes" }]
    });
    if (v3 !== "yes") return;
    const rr = await api("dsh/plugins/uninstall", { profile: prof, name: p.name }, 620000);   // pnpm remove 上限 600s
    if (!rr.ok) selName = "";
    showNotice(rr.ok ? rr.msg : rr.error, !rr.ok ? "error" : "success");
  });
  q("pmOpenDir").onclick = act(async (p) => {
    const rr = await api("dsh/plugins/open_dir", { dir: p.dir });
    if (rr.error) showNotice(rr.error, "error");
  });
  q("pmInstall").onclick = act(async () => {
    const v2 = await browsePicker("plugin_src");
    if (!v2) return;
    const rr = await api("dsh/plugins/install_local", { profile: prof, source: v2 }, 1500000);   // pnpm pack 600s + add 900s
    showNotice(rr.ok ? (rr.msg || "已安装") : (rr.error || rr.msg || "安装失败"), !(rr.ok) ? "error" : "success");
  });
  busy = true;
  try {
    await load();
    busy = false; buttons();
    await showModal({ title: "🗂 插件管理", body: "", extra: box, wide: true,
      buttons: [{ label: "关闭", cls: "primary", value: "close" }] });
  } finally { busy = false; }
}

/* ============================== 事件绑定 ================================ */
function wire() {
  // 浏览器式标签切换
  document.querySelectorAll(".btab").forEach(b => b.addEventListener("click", () => {
    document.querySelectorAll(".btab").forEach(x => x.classList.remove("active"));
    b.classList.add("active");
    for (const sec of ["path", "param", "cmd"]) {
      $("sec" + sec.charAt(0).toUpperCase() + sec.slice(1)).style.display = b.dataset.sec === sec ? "" : "none";
    }
    if (b.dataset.sec === "cmd") refreshPreview();
    if (b.dataset.sec === "path") syncLanPanel();
  }));
  // 主标签(监测/日志)
  document.querySelectorAll(".mtab").forEach(b => b.addEventListener("click", () => {
    document.querySelectorAll(".mtab").forEach(x => x.classList.remove("active"));
    b.classList.add("active");
    MON_TAB = b.dataset.tab;
    $("tabMon").style.display = MON_TAB === "mon" ? "" : "none";
    $("tabLog").style.display = MON_TAB === "log" ? "" : "none";
    if (MON_TAB === "mon") pollMonitor();
    else api("monitor", { visible: false }).catch(() => {});
  }));
  // 路径输入 → 预览
  for (const id of ["inModel", "inMtp", "inMmproj", "inMmprojUrl", "inLlamaDir", "inDshDir"]) {
    $(id).addEventListener("input", schedulePreview);
  }
  let _afTimer = null;
  $("inModel").addEventListener("input", () => { clearTimeout(_afTimer); _afTimer = setTimeout(autoFillModel, 250); });
  for (const id of ["chkNoMmprojOffload", "comboDshMode", "chkDshAdmin", "chkBreaker", "comboBreakerType", "txtBreakerVal"]) {
    $(id).addEventListener("change", schedulePreview);
  }
  // 浏览按钮
  document.querySelectorAll("[data-br]").forEach(b => b.addEventListener("click", async () => {
    const v = await browsePicker(b.dataset.mode);
    if (v) { $(b.dataset.br).value = v; schedulePreview(); }
  }));
  // 配置按钮
  $("btnSaveCfg").onclick = () => saveProfileToCfg();
  // 另存为: CS 用原生 SaveFileDialog, WebKit2 WebView 里 blob+<a download> 点了没反应
  // (WebView 没有下载处理), 所以改为弹窗指定 目录+文件名, 由服务端 config/export 落盘。
  $("btnExportCfg").onclick = async () => {
    await saveProfileToCfg(false);
    const box = document.createElement("div");
    box.innerHTML = `<div class="tiny" style="margin-bottom:4px">文件名:</div>
      <input type="text" id="expName" class="mono" style="width:100%" value="LlamaDSH_Launcher_config.json">
      <div class="tiny" style="margin:6px 0 4px">目录:</div>
      <div style="display:flex;gap:6px"><input type="text" id="expDir" class="mono" style="flex:1" value="${mEsc(CFG_DIR)}">
      <button id="expBrowse" type="button">浏览…</button></div>
      <label class="tiny" style="display:block;margin-top:8px"><input type="checkbox" id="expOver"> 覆盖已存在的同名文件</label>`;
    box.querySelector("#expBrowse").onclick = async () => {
      const v = await browsePicker("dir");
      if (v) box.querySelector("#expDir").value = v;
    };
    const v = await showModal({
      title: "📤 另存配置为", body: "", extra: box,
      buttons: [{ label: "取消", value: null }, { label: "保存", cls: "primary", value: "__ok__" }]
    });
    if (v !== "__ok__") return;
    const name = box.querySelector("#expName").value.trim();
    const dir = box.querySelector("#expDir").value.trim();
    const overwrite = box.querySelector("#expOver").checked;
    if (!name) { showNotice("文件名不能为空", true); return; }
    const r = await api("config/export", { config: CFG, dir, name, overwrite });
    if (r.error) showNotice(r.error + (r.exists ? "(勾选\"覆盖\"可替换)" : ""), true);
    else showNotice("已另存为: " + r.path);
  };
  $("btnImportCfg").onclick = () => $("fileImport").click();
  $("fileImport").onchange = async (e) => {
    const f = e.target.files[0];
    if (!f) return;
    try {
      const data = JSON.parse(await f.text());
      const r = await api("config/save", { config: data });
      await loadAll();
      logLine("[配置] 已导入: " + r.path);
    } catch (err) { showNotice("导入失败: " + err.message, true); }
    e.target.value = "";
  };
  $("btnChangePath").onclick = async () => {
    const box = document.createElement("div");
    box.innerHTML = `<input type="text" id="cfgDir" class="mono" style="width:100%" value="${mEsc(CFG_DIR)}">`;
    const v = await showModal({
      title: "更改配置目录", body: "配置文件(LlamaDSH_Launcher_config.json)所在目录:", extra: box,
      buttons: [{ label: "取消", value: null }, { label: "确定", cls: "primary", value: "__ok__" }]
    });
    if (v !== "__ok__") return;
    const dir = box.querySelector("#cfgDir").value.trim();
    if (!dir) return;
    const r = await api("config/setdir", { dir });
    if (r.error) showNotice(r.error, true);
    else { await loadAll(); logLine("[配置] 配置目录: " + r.dir); }
  };
  // 方案操作
  $("comboProfile").onchange = () => switchProfile($("comboProfile").value);
  $("btnProfSave").onclick = () => saveProfileToCfg();
  $("btnProfNew").onclick = async () => {
    const name = prompt("新方案名称:", "方案 " + (Object.keys(CFG.Profiles).length + 1));
    if (!name) return;
    if (CFG.Profiles[name]) { showNotice("同名方案已存在", true); return; }
    CFG.Profiles[name] = collectProfile();
    CFG.CurrentProfile = name;
    renderProfileCombo();
    await saveConfigFile();
    applyProfile(CFG.Profiles[name]);
  };
  $("btnProfRename").onclick = async () => {
    const old = CFG.CurrentProfile;
    const name = prompt("重命名方案:", old);
    if (!name || name === old) return;
    if (CFG.Profiles[name]) { showNotice("同名方案已存在", true); return; }
    CFG.Profiles[name] = CFG.Profiles[old];
    delete CFG.Profiles[old];
    CFG.CurrentProfile = name;
    renderProfileCombo();
    await saveConfigFile();
  };
  $("btnProfDel").onclick = async () => {
    if (Object.keys(CFG.Profiles).length <= 1) { showNotice("至少保留一个方案", true); return; }
    if (!confirm(`删除方案 "${CFG.CurrentProfile}"?`)) return;
    delete CFG.Profiles[CFG.CurrentProfile];
    CFG.CurrentProfile = Object.keys(CFG.Profiles)[0];
    renderProfileCombo();
    applyProfile(CFG.Profiles[CFG.CurrentProfile]);
    await saveConfigFile();
  };
  // 命令预览
  $("btnRefreshCmd").onclick = refreshPreview;
  $("btnReloadSchema").onclick = async () => {
    const prof = collectProfile();
    const r = await api("schema/reload", { profile: prof });
    SCHEMA = r.schema;
    initState();
    // 保留当前 UI 编辑值(schema 重载不丢改动)
    const saved = prof;
    buildNav();
    applyProfile(Object.assign({}, saved, { BoolParams: collectProfile().BoolParams, ValueParams: collectProfile().ValueParams }));
    refreshPreview();
    logLine("[参数] 配置已重载,来源: " + r.schema.source + ",参数 " + r.schema.params.length + " 项 / 组 " + r.schema.groups.length + " 个");
    if (r.messages && r.messages.length) {
      showModal({ title: "参数配置提示", body: mEsc(r.messages.join("\n")), buttons: [{ label: "确定", cls: "primary", value: 1 }] });
    }
  };
  $("btnCopyCmd").onclick = async () => {
    try { await navigator.clipboard.writeText($("cmdPreview").value); logLine("Copied"); }
    catch (e) { const t = $("cmdPreview"); t.select(); document.execCommand("copy"); logLine("Copied"); }
  };
  $("btnEditCmd").onclick = editCustomArgs;
  $("btnCancelCmd").onclick = () => {
    PROF.CustomArgs = [];
    CFG.Profiles[CFG.CurrentProfile] = PROF;
    updateCustomPreview(); refreshPreview();
  };
  // 服务按钮
  $("btnLlamaStart").onclick = startLlama;
  $("btnLanShare").onclick = () => lanShareToggle().catch(e => showNotice(e.message, "error"));
  $("inLanApiKey").addEventListener("input", lanKeyChanged);
  $("btnLlamaStop").onclick = () => stopLlama().catch(e => showNotice(e.message, "error"));
  $("btnLlamaRestart").onclick = () => restartLlama();
  $("btnDshRestart").onclick = () => restartDsh();
  $("btnSnapshot").onclick = () => snapshotMonitor().catch(e => showNotice("保存监测快照失败: " + (e.message || e), "error"));
  $("btnDshStart").onclick = startDsh;
  $("btnDshStop").onclick = () => api("dsh/stop", {}, 30000);   // 停止链最坏 ≈19s(杀树 + sudo kill 15s)
  $("btnOpenDsh").onclick = async () => {
    // 主窗口是 WebKit2 客户端, 弹窗会被吞掉 → 优先让服务端交系统默认浏览器;
    // 服务端交不出去(无桌面/无浏览器)时才回落到前端 window.open(浏览器模式下可用)。
    // via 固定 browser: 本按钮是 Web 通道, 不受界面方式下拉影响。
    try {
      const r = await api("open/dsh", { via: "browser" });
      if (!r.opened && r.url && !window.open(r.url, "_blank")) {
        showNotice("打不开浏览器, 请手动访问 " + r.url, true);
      }
    } catch (e) { showNotice("打开 DSH 失败: " + e.message, true); }
  };
  $("btnOpenDshShell").onclick = async () => {
    // 固定 shell 通道: 壳不可用/拉起失败时服务端回退浏览器——必须明说, 不能让用户
    // 对着「点了壳却开了浏览器」猜(审查教训)。
    try {
      const r = await api("open/dsh", { via: "shell" });
      if (r.opened && r.via === "browser") {
        showNotice("桌面壳不可用, 已回退系统浏览器", false);
      } else if (!r.opened && r.url && !window.open(r.url, "_blank")) {
        showNotice("打不开浏览器, 请手动访问 " + r.url, true);
      }
    } catch (e) { showNotice("打开 DSH 失败: " + e.message, true); }
  };
  $("selDshOpenVia").onchange = async () => {
    const via = $("selDshOpenVia").value;
    try {
      await api("dsh/open-via", { via: via });
      // 客户端镜像同步: collectProfile 以 PROF 为底 spread, 镜像陈旧会把旧值写回服务端。
      if (typeof PROF === "object" && PROF) PROF.DshOpenVia = via;
      if (CFG.Profiles && CFG.Profiles[CFG.CurrentProfile]) CFG.Profiles[CFG.CurrentProfile].DshOpenVia = via;
      applyDshOpenViaUi(via);
    } catch (e) {
      showNotice("界面方式切换失败: " + (e.message || e), true);
      applyDshOpenViaUi(_dshOpenViaApplied);
    }
  };
  $("btnRebuildDsh").onclick = async () => {
    // 同 CS RebuildDsh_Click: 重建完成后**自动启动**(以前调的是 dsh/rebuild, 重建完就停在那里,
    // 与 Windows 的"完成后自动重启"不一致, 按钮提示却写着会重启)
    const running = dshBusyNow();
    const v = await showModal({
      title: "重建 DSH",
      body: mEsc("将全量重建 DSH 编译产物（clean + build:lib + build:web）\n"
        + (running ? "\nDSH 正在运行，会先停止。\n" : "") + "\n重建完成后自动做兼容性检查并启动。\n继续？"),
      buttons: [{ label: "取消", value: "no" }, { label: "开始重建", cls: "primary", value: "yes" }]
    });
    if (v !== "yes") return;
    const r = await api("dsh/rebuild_and_start", { profile: collectProfile() });
    if (r.error) showNotice(r.error, true);
    else logLine("[DSH] 重建已开始(进度见运行日志), 完成后自动启动");
  };
  // 维护工具
  $("btnCompat").onclick = () => showCompatModal().catch(e => showNotice(e.message, true));

/* ===================== 维护工具: 结构化兼容性报告 ===================== */
const CATS_ORDER = ["环境", "配置", "插件", "补丁", "链接", "豁免", "注入", "检查器"];
const LV_ICON = { error: "✕", warn: "⚠", ok: "✓", info: "ℹ" };
const LV_CLS = { error: "evt-error", warn: "evt-warn", ok: "evt-ok", info: "" };
function compatReportDom(rep) {
  const box = document.createElement("div");
  const probes = rep.probes || {};
  const counts = rep.counts || {};
  const badge = (label, val) => {
    const bad = val === false || val === null || val === undefined;
    const shown = val === true ? "✓" : val === false ? "✗" : (val == null ? "?" : String(val));
    return '<span class="' + (bad ? "mbadge warnBadge" : "mbadge") + '">' + mEsc(label + " " + shown) + "</span>";
  };
  let head = '<div class="tiny" style="margin:0 0 6px;display:flex;flex-wrap:wrap;gap:4px">' +
    badge("DSH " + (rep.version || "?"), true) +
    badge("git", probes.git) + badge("编译产物", probes.bin) +
    badge("node24", probes.node24 || false) + badge("pnpm", probes.pnpm || false) +
    (probes.dump === null || probes.dump === undefined ? "" : badge("dump-config", probes.dump)) +
    '<span class="mbadge">✗ ' + (counts.errors || 0) + "</span>" +
    '<span class="mbadge warnBadge">⚠ ' + (counts.warns || 0) + "</span>" +
    '<span class="mbadge">🔧 ' + (counts.fixables || (rep.fixables || []).length) + "</span>" +
    ((counts.unreadable || 0) ? '<span class="mbadge warnBadge">未核对 ' + counts.unreadable + "</span>" : "") +
    "</div>";
  box.innerHTML = head;
  const byCat = new Map();
  for (const it of (rep.items || [])) {
    const c = it.cat || "其它";
    if (!byCat.has(c)) byCat.set(c, []);
    byCat.get(c).push(it);
  }
  const cats = [...byCat.keys()].sort((a, b) => {
    const ia = CATS_ORDER.indexOf(a), ib = CATS_ORDER.indexOf(b);
    return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib);
  });
  for (const c of cats) {
    const sec = document.createElement("div");
    sec.style.cssText = "margin:8px 0 2px;font-weight:700;font-size:12px;color:var(--tone-info)";
    sec.textContent = c;
    box.appendChild(sec);
    for (const it of byCat.get(c)) {
      const row = document.createElement("div");
      row.className = LV_CLS[it.level] || "";
      row.style.cssText = "display:flex;gap:6px;padding:2px 0;font-size:12px;align-items:baseline";
      row.innerHTML = '<span style="flex:none">' + (LV_ICON[it.level] || "·") + "</span>" +
        '<span style="min-width:0;word-break:break-all">' + mEsc(it.text) + "</span>";
      box.appendChild(row);
    }
  }
  return box;
}
async function showCompatModal() {
  let r = await api("dsh/compat", { profile: collectProfile() }, 240000);   // audit 里 --dump-config 上限 180s
  if (r.error) { showNotice(r.error, true); return; }
  for (const l of r.log || []) logLine(l);
  for (;;) {
    const rep = r.report || {};
    const nFix = (rep.fixables || []).length;
    const box = compatReportDom(rep);
    const btns = [];
    if (nFix) btns.push({ label: "🔧 一键修复(" + nFix + " 项)", value: "fix" });
    btns.push({ label: "🗂 插件管理", value: "mgr" });
    btns.push({ label: "关闭", cls: "primary", value: "close" });
    const act = await showModal({ title: "🩺 DSH 维护工具 · 兼容性报告", body: "", extra: box, buttons: btns });
    if (act === "mgr") { pluginManager(); return; }
    if (act !== "fix") return;
    const rr = await api("dsh/compat/repair", { profile: collectProfile() }, 480000);
    if (rr.error) { showNotice(rr.error, true); return; }
    for (const l of (rr.log || [])) logLine(l);
    // 修复后仍不兼容的插件: 放行与否由用户逐次决定(工具不代替用户接受风险)
    const stillBad = ((rr.report || {}).plugins || []).filter(
      p => p.peer_issues && p.peer_issues.length && !p.exempted && !String(p.spec || "").startsWith("file:"));
    if (stillBad.length) {
      const exBox = document.createElement("div");
      exBox.innerHTML = '<div class="tiny" style="margin-bottom:6px">修复 ' + (rr.fixed || 0) +
        ' 项后, 以下插件仍与 DSH ' + mEsc(rr.report.version || "?") +
        ' 不兼容。放行 = 写入精确版本豁免(只跳过版本校验, 真不兼容仍可能崩);保持现状 = 稍后在插件管理里处理。</div>';
      for (const p of stillBad) {
        const row = document.createElement("div");
        row.style.cssText = "display:flex;gap:6px;align-items:center;padding:3px 0;font-size:12px";
        row.innerHTML = '<span style="flex:1;min-width:0;word-break:break-all">' +
          mEsc(p.name + "@" + (p.version || "?")) + "</span>";
        const bYes = document.createElement("button");
        bYes.textContent = "放行"; bYes.style.padding = "2px 8px"; bYes.style.fontSize = "11px";
        bYes.onclick = async () => {
          try {
            const x = await api("dsh/plugins/exempt", { profile: {}, name: p.name, version: p.version });
            showNotice(x.msg || (x.ok ? "已放行" : "失败"));
            bYes.disabled = true; bYes.textContent = "已放行";
          } catch (e) { showNotice(e.message, true); }
        };
        row.appendChild(bYes);
        exBox.appendChild(row);
      }
      const v = await showModal({
        title: "🩺 修复完成(" + (rr.fixed || 0) + " 项) · 复检" +
          ((rr.report.counts || {}).errors ? "仍有错误 " + rr.report.counts.errors : "无错误"),
        body: "", extra: exBox,
        buttons: [{ label: "再看报告", value: "again", cls: "primary" }, { label: "关闭", value: "close" }]
      });
      if (v === "again") { r = { report: rr.report, log: rr.log || [] }; continue; }
      return;
    }
    r = { report: rr.report, log: rr.log || [] };
    showNotice("兼容性修复完成 " + (rr.fixed || 0) + " 项 · 复检" +
      ((rr.report.counts || {}).errors ? "仍有错误 " + rr.report.counts.errors : "无错误") +
      " —— 报告已刷新");
  }
}
  $("btnPlugins").onclick = async () => {
    const r = await api("dsh/plugins", { profile: collectProfile() });
    const c = r.counts || {};
    const html = r.report.items.map(i => {
      const cls = i.level === "error" ? "evt-error" : i.level === "warn" ? "evt-warn" : "";
      const badge = i.level === "error" ? '<span class="mbadge warnBadge">✗</span> '
        : i.level === "warn" ? '<span class="mbadge warnBadge">⚠</span> ' : '<span class="mbadge">✓</span> ';
      return '<div style="display:flex;gap:6px;align-items:baseline;padding:2px 0;font-size:12px" class="' + cls + '">' +
        badge + '<span style="font-weight:600;flex:none">' + mEsc(i.name) + "</span>" +
        '<span class="tiny" style="min-width:0;word-break:break-all">' + mEsc(i.note || "") + "</span></div>";
    }).join("");
    const head = '<div class="tiny" style="margin-bottom:6px;display:flex;flex-wrap:wrap;gap:4px">' +
      '<span class="mbadge">插件 ' + r.report.count + " 个</span>" +
      '<span class="' + (c.abnormal ? "mbadge warnBadge" : "mbadge") + '">异常 ' + (c.abnormal || 0) + "</span>" +
      '<span class="mbadge">市场停用 ' + (c.market < 0 ? "?" : c.market) + "</span>" +
      '<span class="' + (c.links ? "mbadge warnBadge" : "mbadge") + '">失效链接 ' + (c.links || 0) + "</span></div>";
    const box = document.createElement("div");
    box.innerHTML = head + '<div style="max-height:340px;overflow:auto">' + (html || "(无插件)") + "</div>";
    await showModal({ title: "🧩 插件智能检测", body: "", extra: box,
                      buttons: [{ label: "关闭", cls: "primary", value: 1 }, { label: "🗂 打开插件管理", value: "mgr" }] })
      .then(v => { if (v === "mgr") pluginManager(); });
    for (const l of r.log) logLine(l);
  };
  $("btnPluginMgr").onclick = () => pluginManager().catch(e => showNotice(e.message, true));
  // 检索/更新
  $("btnSearchLlama").onclick = async () => {
    logLine("[检索] 正在检索 llama-server(最长 45s)...");
    const r = await api("search", { target: "llama" }, 60000);   // 服务端 BFS 上限 45s
    if (r.result) {
      $("inLlamaDir").value = r.result; logLine("[检索] 找到: " + r.result); refreshPreview();
      // 程序化赋值不触发 change 事件: 检索结果要像手改一样落进当前版本的目录(CS TextChanged 同语义)
      PROF.LlamaDir = r.result;
      api("toolchains/variants/dir_writeback", { dir: r.result }).catch(() => {});
    }
    else showNotice("未找到 llama-server", true);
  };
  $("btnSearchDsh").onclick = async () => {
    logLine("[检索] 正在检索 DSH 项目(最长 45s)...");
    const r = await api("search", { target: "dsh" }, 60000);
    if (r.result) { $("inDshDir").value = r.result; logLine("[检索] 找到: " + r.result); refreshPreview(); }
    else showNotice("未找到 DSH 项目", true);
  };
  $("btnUpdLlama").onclick = () => checkUpdateLlama().catch(e => showNotice(e.message, true));
  $("btnDlCancel").onclick = async () => {
    const r = await api("toolchains/dl_cancel");
    showNotice(r.cancelled ? "已请求取消下载, 服务端正在中止…" : "当前没有在途下载");
  };
  $("btnUpdDsh").onclick = () => checkUpdateDsh().catch(e => showNotice(e.message, true));
  // 版本(变体): 下拉切换 + 「🗂 管理引擎版本」(安装/添加/扫描/更新/移除都在管理弹窗里, 同 CS)
  $("comboVariant").onchange = async () => {
    const name = $("comboVariant").value;
    const r = await api("toolchains/variants/switch", { name });
    if (r.error) { showNotice(r.error, true); refreshVariants(); return; }
    if (r.ok) {
      PROF.ActiveLlamaVariant = name;
      PROF.LlamaDir = r.new_dir ?? PROF.LlamaDir;
      $("inLlamaDir").value = PROF.LlamaDir || "";
      showNotice(r.msg);
      refreshPreview();
    }
  };
  $("btnManageLlama").onclick = () => llamaManager();
  // Node 环境
  $("btnInstallNodeEnv").onclick = async () => {
    const job = await api("node/install");
    await pollJobInto(job.job, null, new Set());   // Node 安装日志进「运行日志」  // seen 随 job 新建(全局 Set 会吞合法重复行)
  };
  $("btnRefreshNodeEnv").onclick = pollNodeEnv;
  $("btnCopyNodeDiag").onclick = async () => {
    // CS CopyDiagInfo 同语义: 服务端组好诊断文本(版本/BootId/系统/日志目录 + run/error/crash 各末 40 行, 已脱敏)
    let txt;
    try { const r = await api("diag", {}, 15000); txt = r && r.text ? r.text : JSON.stringify(r, null, 2); }
    catch (e) { txt = "诊断文本取失败: " + (e.message || e); }
    try { await navigator.clipboard.writeText(txt); showNotice(`📋 诊断信息已复制到剪贴板（${txt.length} 字符），可直接粘贴给维护者。`, "success"); }
    catch (e) { logLine(txt); showNotice("复制到剪贴板失败，诊断文本已写入「📜 运行日志」", "warn"); }
  };
  // 备份/恢复插件环境(CS BackupDshPlugins_Click / RestoreDshPlugins_Click 同语义)
  $("btnDshBackupCfg").onclick = () => backupDshEnv().catch(e => showNotice(e.message, "error"));
  $("btnDshRestoreCfg").onclick = () => restoreDshEnv().catch(e => showNotice(e.message, "error"));
  // 后端选择 → 提示即时更新(生效 = 手动选择或自动检测)
  $("comboBackend").addEventListener("change", () => {
    const auto = ($("backendHint").dataset.auto || "vulkan");
    const v = $("comboBackend").value;
    $("backendHint").textContent = v ? ("生效: " + v + "(手动)") : ("生效: " + auto + "(自动检测)");
    logLine("[后端] llama.cpp 预编译后端已设为 " + (v || "(自动)"));
    saveProfileToCfg(false);
  });
  // 参数过滤
  $("inputParamFilter").addEventListener("input", applyParamFilter);
  $("btnClearParamFilter").addEventListener("click", () => { $("inputParamFilter").value = ""; applyParamFilter(); });
  // 日志
  $("btnClearLog").onclick = async () => { await api("logs/clear"); LOG_LINES = []; $("logArea").value = ""; };
  $("btnOpenLogDir").onclick = async () => {
    const r = await api("open/logs");
    if (!r.ok) logLine("[日志] 目录: " + (await api("bootstrap")).log_dir);
  };
  $("noticeClose").onclick = () => $("noticeBar").classList.remove("show");
}

/* ================================ 启动 ================================== */
async function loadAll() {
  const b = await api("bootstrap");
  SCHEMA = b.schema;
  CFG = b.config;
  CFG_DIR = b.config_dir || "";
  if (!CFG.Profiles || !Object.keys(CFG.Profiles).length) {
    CFG = { Profiles: {}, CurrentProfile: "默认方案" };  // 空 {} 也兜住: 否则 PROF=undefined, init 静默死
  }
  renderProfileCombo();
  PROF = CFG.Profiles[CFG.CurrentProfile] || Object.values(CFG.Profiles)[0];
  if (!PROF) PROF = {};
  CFG.Profiles[CFG.CurrentProfile] = PROF;
  initState();
  buildNav();
  applyProfile(PROF);
  await refreshPreview();
  await refreshVariants();
  pollNodeEnv();
  if (b.schema.errors && b.schema.errors.length) {
    logLine("[参数] ⚠ schema 错误: " + b.schema.errors.join("; "));
  }
}

(async function init() {
  wire();
  await loadAll();
  pollStatus(); pollLogs(); pollMonitor();
  setInterval(() => pollGuard("status", pollStatus), 2000);
  setInterval(() => pollGuard("logs", pollLogs), 1000);
  setInterval(() => pollGuard("mon", pollMonitor), 3000);
  setInterval(() => pollGuard("node", pollNodeEnv), 15000);
})();

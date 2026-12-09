// WebKitGTK 图像粘贴桥 v3 —— 修「粘贴截图无效」(Linux 壳侧注入, 其它引擎上惰性)。
//
// 引擎级行为差(WebKitGTK 2.52, 诊断 harness 逐项坐实):
//   ① 剪贴板是图像时, paste 事件的 clipboardData 完全为空(items 无 file/string、
//      files 0、getData 全空)——DSH 前端只认 file item(PASTE_COMMAND→clipboardFiles),
//      截图粘贴静默无效;
//   ② 页面侧拿不到图像字节的三条路全是死路(活体判别 P3/P4):
//      - 原生 blob 插入只在"无人消费 paste"时发生(纯 contenteditable 探针页有);
//        真实应用里 Lexical plain-text 的 PASTE_COMMAND 会 preventDefault 掉,
//        插入被拦(v1 桥只盯野 img, 在真应用里永远等不到);
//      - stopPropagation 放行原生插入也失败: 停止传播同时拦掉了 WebKit 的默认
//        动作(v2 判别: gate 命中但野 img 始终不出现);
//      - navigator.clipboard.read() 在 wry 下无权限管线, 直接 NotAllowedError。
//
// v3 主通道 = 壳进程字节通道: 空载荷 paste(图像剪贴板签名)时经 Tauri IPC 调
// read_clipboard_image_png(arboard 直读系统剪贴板 → RGBA → PNG → base64),
// 页面解码构造 File, 以带 clipboardData 的合成 paste 事件重发——Lexical
// PASTE_COMMAND 鸭子类型收 clipboardData(应用 jsdom 测试同形态), 文档级 paste
// 路由见 defaultPrevented/EDITABLE 会让路, 不双吃。非壳环境(无 __TAURI__)
// 自动落到次通道。
//
// 次通道 = 观测者(v1 机制保留): composer 内冒出 blob: 野 img(无应用消费 paste
// 的上下文)→ fetch 取字节 → 同样的合成 paste。两通道按"本次 paste"时间戳互斥,
// 先到先服务, 后到丢弃, 不会双附件。
//
// 闸门只认"完全空载荷": 文本粘贴有 string item、文件管理器复制有 uri-list、
// 正常文件粘贴有 file item——都原样放行, 应用行为不变; 空剪贴板 Ctrl+V 会白
// 跑一次 IPC(剪贴板无图像 → Err → 静默), 无害。WebView2/Chromium 的 paste
// 自带 file item, 闸门恒开, 本桥全程惰性。
(() => {
  if (window.__dshPasteBridge) return;
  window.__dshPasteBridge = true;
  // 诊断留痕(环形, 上限 50): 注入脚本没有控制台出口, 活体判别全靠它
  window.__dshPasteBridgeLog = [];
  const blog = (m) => {
    try {
      const l = window.__dshPasteBridgeLog;
      l.push(m + '@' + Date.now());
      if (l.length > 50) l.splice(0, l.length - 50);
    } catch (e) { /* 留痕永不影响主流程 */ }
  };
  const COMPOSER = '[data-composer-input]';
  const WINDOW_MS = 2000; // paste 后多久之内出现的野 img 仍算「粘贴引起」
  let lastPasteAt = 0;
  let ipcDispatchAt = 0;    // 主通道合成 paste 派发时刻(与次通道去重)
  let watcherDispatchAt = 0;

  // "" = 完全空(图像剪贴板签名); 否则 = 放行原因
  const payloadEmpty = (cd) => {
    try {
      if (cd.files && cd.files.length > 0) return 'files:' + cd.files.length;
      if (cd.items) {
        for (const it of cd.items) {
          if (it.kind === 'file' || it.kind === 'string') return 'item:' + it.kind + '/' + it.type;
        }
      }
      if (cd.getData('text/plain')) return 'text/plain';
      if (cd.getData('text/uri-list')) return 'text/uri-list';
      return '';
    } catch (e) {
      return 'probe-error:' + String(e).slice(0, 60); // 读不动就按旧行为放行
    }
  };

  const dispatchSyntheticPaste = (root, file) => {
    const dt = new DataTransfer();
    dt.items.add(file);
    const ev = new Event('paste', { bubbles: true, cancelable: true });
    Object.defineProperty(ev, 'clipboardData', { value: dt });
    (root || document).dispatchEvent(ev);
  };

  const tauriInvoke = () => {
    try {
      return window.__TAURI__ && window.__TAURI__.core && window.__TAURI__.core.invoke;
    } catch (e) { return null; }
  };

  // —— 主通道: 壳进程读剪贴板图像 ——
  document.addEventListener('paste', (ev) => {
    lastPasteAt = Date.now();
    const cd = ev.clipboardData;
    if (cd === null || cd === undefined) { blog('gate: no clipboardData'); return; }
    const why = payloadEmpty(cd);
    if (why !== '') { blog('gate: pass (' + why + ')'); return; }
    const inv = tauriInvoke();
    if (!inv) { blog('gate: no Tauri IPC, rely on watcher'); return; }
    const path = typeof ev.composedPath === 'function' ? ev.composedPath() : [];
    let root = null;
    for (const n of path) {
      if (n instanceof Element && n.matches && n.matches(COMPOSER)) { root = n; break; }
    }
    blog('ipc: read clipboard image (target=' + (root ? 'composer' : 'document') + ')');
    inv('read_clipboard_image_png').then((b64) => {
      if (watcherDispatchAt > lastPasteAt) { blog('ipc: watcher served first, skip'); return; }
      const bin = atob(String(b64));
      const bytes = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
      const file = new File([bytes], 'pasted-image.png', { type: 'image/png' });
      ipcDispatchAt = Date.now();
      dispatchSyntheticPaste(root, file);
      blog('ipc: synthetic paste dispatched (' + bytes.length + 'B png)');
    }).catch((e) => {
      blog('ipc: no image/failed (' + String(e).slice(0, 90) + ')');
    });
  }, true);

  // —— 次通道: 观测者(野 blob img → fetch → 合成 paste) ——
  const extOf = (type) => {
    const m = /^image\/([a-z0-9.+-]+)/i.exec(type || '');
    const ext = m ? m[1] : 'png';
    return ext === 'jpeg' ? 'jpg' : ext;
  };
  const bridge = async (img, root) => {
    img.dataset.dshPasteBridged = '1';
    if (ipcDispatchAt > lastPasteAt) {
      img.remove();
      blog('watcher: ipc served first, drop img');
      return;
    }
    const url = img.getAttribute('src') || '';
    blog('watcher: stray blob img, fetch ' + url.slice(0, 48));
    try {
      const resp = await fetch(url);
      const blob = await resp.blob();
      blog('watcher: fetched blob ' + blob.size + 'B ' + blob.type);
      const file = new File([blob], 'pasted-image.' + extOf(blob.type), { type: blob.type || 'image/png' });
      watcherDispatchAt = Date.now();
      dispatchSyntheticPaste(root, file);
      img.remove();
      blog('watcher: synthetic paste dispatched');
    } catch (e) {
      blog('watcher: FAILED ' + String(e).slice(0, 120));
      console.warn('dsh: paste bridge failed', e);
    }
  };
  const mo = new MutationObserver((muts) => {
    if (Date.now() - lastPasteAt > WINDOW_MS) return;
    for (const m of muts) {
      for (const node of m.addedNodes) {
        if (node.nodeType !== 1) continue;
        const imgs = [];
        if (node.tagName === 'IMG' && (node.getAttribute('src') || '').indexOf('blob:') === 0) imgs.push(node);
        if (node.querySelectorAll) {
          for (const q of node.querySelectorAll('img[src^="blob:"]')) imgs.push(q);
        }
        for (const img of imgs) {
          if (img.dataset.dshPasteBridged) continue;
          const root = img.closest(COMPOSER);
          if (root !== null) bridge(img, root);
        }
      }
    }
  });
  mo.observe(document, { childList: true, subtree: true });
})();
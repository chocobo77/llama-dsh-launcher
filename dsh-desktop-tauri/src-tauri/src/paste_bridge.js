// WebKitGTK 引擎差桥 v4 —— 修「粘贴截图/文件无效 + 文件拖拽无效」
// (Linux 壳侧注入, 其它引擎上惰性)。全部根因均经诊断 harness 活体坐实。
//
// 【图像粘贴】WebKitGTK 的 paste 事件对图像剪贴板完全空载荷(items/files/text
// 全空, 前端 clipboardFiles 只认 file item → 静默无效); 页面侧取字节三条路皆死:
//   - Lexical plain-text 的 PASTE_COMMAND preventDefault 掉 paste → 原生 blob
//     插入被拦(v1 的野 img 观测通道在真应用里永远等不到);
//   - stopPropagation 放行原生插入也失败: 停止传播同时拦掉 WebKit 默认动作(v2);
//   - navigator.clipboard.read() 无权限管线 NotAllowedError、execCommand('Paste')
//     返回 false(P4a/P4b)。
// → 主通道: 壳进程 read_clipboard_image_png(arboard 直读剪贴板图像→PNG→base64),
//   页面构造 File 重发合成 paste。次通道保留野 img 观测(无应用消费 paste 的
//   上下文), 双通道按本次 paste 时间戳互斥去重。
//
// 【文件拖拽/文件粘贴】WebKitGTK 的 OS 文件拖拽只投递 text/uri-list(+text/html),
// types 无 'Files'、dataTransfer.files 恒空(活体取证: trusted dragover ×124,
// types=["text/uri-list","text/html"], files=0)——应用 fileTransfer 过滤直接无视;
// 更糟: 无人 preventDefault 时 WebKit 默认动作 = 拿 uri-list 导航整页(用户真机
// 实证: 拖 markdown 进窗口 → 整窗变成乱码文档)。文件管理器 Ctrl+C 的剪贴板同理
// (uri-list, 无 file item) → 粘贴文件也无效。
// → 中继: 捕获阶段识别「trusted + uri-list 且无 Files」→ dragover preventDefault
//   (放行 drop 并禁掉导航默认动作) → drop 取 file:// URI 列表 → 壳进程
//   read_file_paths 读字节(base64) → 页面重建 File → 合成 drop/paste 重放给应用
//   (应用只认 Files/file item, 合成事件带齐; P2 已证合成 drop 能正常变附件)。
//   目录/超限(64MiB)/读失败由壳侧跳过并留痕。
//
// 闸门只认各自签名, 其它一律原样放行: 文本粘贴(text item)、正常文件粘贴
// (file item)、应用内部拖拽(自有 token 类型)、WebView2/Chromium(Files 齐全,
// 所有闸门恒开) —— Windows 零影响。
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
  let ipcDispatchAt = 0;    // 图像主通道合成 paste 派发时刻(与观测通道去重)
  let watcherDispatchAt = 0;

  const tauriInvoke = () => {
    try {
      return window.__TAURI__ && window.__TAURI__.core && window.__TAURI__.core.invoke;
    } catch (e) { return null; }
  };
  const b64ToBytes = (b64) => {
    const bin = atob(String(b64));
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  };
  const composerInPath = (ev) => {
    const path = typeof ev.composedPath === 'function' ? ev.composedPath() : [];
    for (const n of path) {
      if (n instanceof Element && n.matches && n.matches(COMPOSER)) return n;
    }
    return null;
  };
  const parseFileUris = (text) => String(text || '').split(/\r?\n/)
    .map((l) => l.trim()).filter((l) => l.startsWith('file://'));
  // 逐条容错: 一条坏 base64 不该带走整批文件(atob 会 throw)
  const filesFromPayload = (list) => {
    const out = [];
    for (const f of list || []) {
      try {
        out.push(new File([b64ToBytes(f.b64)], f.name, { type: f.mime || 'application/octet-stream' }));
      } catch (e) {
        blog('payload: bad entry skipped (' + String(e).slice(0, 40) + ')');
      }
    }
    return out;
  };

  // paste 载荷分类: '' = 完全空(图像剪贴板签名); 'uri-list' = 文件管理器复制;
  // 其它字符串 = 放行原因(应用/引擎自己能处理)
  const payloadClass = (cd) => {
    try {
      if (cd.files && cd.files.length > 0) return 'files:' + cd.files.length;
      let textItem = false;
      if (cd.items) {
        for (const it of cd.items) {
          if (it.kind === 'file') return 'item:file/' + it.type;
          if (it.kind === 'string' && it.type !== 'text/uri-list') textItem = true;
        }
      }
      if (textItem) return 'item:string/text';
      if (cd.getData('text/plain')) return 'text/plain';
      if (cd.getData('text/uri-list')) return 'uri-list';
      return '';
    } catch (e) {
      return 'probe-error:' + String(e).slice(0, 60); // 读不动就按旧行为放行
    }
  };

  // —— 图像主通道: 空载荷 paste → 壳读剪贴板图像 → 合成 paste ——
  document.addEventListener('paste', (ev) => {
    lastPasteAt = Date.now();
    const cd = ev.clipboardData;
    if (cd === null || cd === undefined) { blog('gate: no clipboardData'); return; }
    const cls = payloadClass(cd);
    if (cls !== '' && cls !== 'uri-list') { blog('gate: pass (' + cls + ')'); return; }
    const inv = tauriInvoke();
    if (inv === null) { blog('gate: no Tauri IPC, rely on watcher/native'); return; }
    const root = composerInPath(ev);
    if (cls === 'uri-list') {
      // 文件粘贴中继: uri-list → 壳读字节 → File → 合成 paste(带 file item)
      const uris = parseFileUris(cd.getData('text/uri-list'));
      if (uris.length === 0) { blog('paste: uri-list without file:// entries, pass'); return; }
      blog('paste: file relay ' + uris.length + ' uris');
      inv('read_file_paths', { paths: uris }).then((list) => {
        const files = filesFromPayload(list);
        if (files.length === 0) { blog('paste: file relay got nothing readable'); return; }
        const dt = new DataTransfer();
        for (const f of files) dt.items.add(f);
        const sev = new Event('paste', { bubbles: true, cancelable: true });
        Object.defineProperty(sev, 'clipboardData', { value: dt });
        (root || document).dispatchEvent(sev);
        blog('paste: synthetic file paste dispatched (' + files.length + ')');
      }).catch((e) => blog('paste: file relay failed ' + String(e).slice(0, 90)));
      return;
    }
    // cls === '': 图像剪贴板签名
    blog('ipc: read clipboard image (target=' + (root ? 'composer' : 'document') + ')');
    inv('read_clipboard_image_png').then((b64) => {
      if (watcherDispatchAt > lastPasteAt) { blog('ipc: watcher served first, skip'); return; }
      const bytes = b64ToBytes(b64);
      const file = new File([bytes], 'pasted-image.png', { type: 'image/png' });
      ipcDispatchAt = Date.now();
      const dt = new DataTransfer();
      dt.items.add(file);
      const sev = new Event('paste', { bubbles: true, cancelable: true });
      Object.defineProperty(sev, 'clipboardData', { value: dt });
      (root || document).dispatchEvent(sev);
      blog('ipc: synthetic paste dispatched (' + bytes.length + 'B png)');
    }).catch((e) => {
      blog('ipc: no image/failed (' + String(e).slice(0, 90) + ')');
    });
  }, true);

  // —— 拖拽视觉反馈 + 跳过告知(桥自有轻量 overlay) ——
  // WebKitGTK 的 OS 拖拽没有应用层反馈(应用只认 Files, uri-list 拖拽它全无视),
  // 用户既看不出「能不能放」, 目录/超限被跳过时也看不出「为什么没反应」。
  // pointer-events:none 保证 overlay 永不拦截真实拖放。
  let overlayEl = null;
  let noticeTimer = 0;
  const ensureOverlay = () => {
    if (overlayEl !== null && overlayEl.isConnected) return overlayEl;
    overlayEl = document.createElement('div');
    overlayEl.setAttribute('data-dsh-drop-overlay', '');
    overlayEl.style.cssText = 'position:fixed;inset:0;z-index:2147483647;pointer-events:none;display:none;';
    const border = document.createElement('div');
    border.style.cssText = 'position:absolute;inset:10px;border:3px dashed rgba(70,130,240,0.9);border-radius:14px;background:rgba(70,130,240,0.07);';
    const pill = document.createElement('div');
    pill.style.cssText = 'position:absolute;left:50%;top:16%;transform:translateX(-50%);max-width:80%;padding:10px 18px;border-radius:10px;background:rgba(24,28,38,0.94);color:#eef1f6;font:14px/1.5 system-ui,sans-serif;box-shadow:0 6px 22px rgba(0,0,0,0.4);white-space:pre-line;text-align:center;';
    overlayEl.appendChild(border);
    overlayEl.appendChild(pill);
    (document.documentElement || document.body).appendChild(overlayEl);
    return overlayEl;
  };
  const showDropHint = (text) => {
    // 无 composer 的页面(登录墙/加载页)拖放本就不会发生任何事, 不误导
    if (document.querySelector(COMPOSER) === null) return;
    const o = ensureOverlay();
    o.style.display = 'block';
    o.firstElementChild.style.display = '';
    o.lastElementChild.textContent = text;
  };
  const showNotice = (text) => {
    if (document.querySelector(COMPOSER) === null) return;
    const o = ensureOverlay();
    o.style.display = 'block';
    o.firstElementChild.style.display = 'none'; // 告知不带边框, 只要 pill
    o.lastElementChild.textContent = text;
    clearTimeout(noticeTimer);
    noticeTimer = setTimeout(() => { o.style.display = 'none'; }, 2600);
  };
  const hideDropHint = () => { if (overlayEl !== null) overlayEl.style.display = 'none'; };

  // —— 文件拖拽中继: trusted + uri-list 且无 Files 的 OS 拖拽 ——
  let lastGateBlogAt = 0;
  const gateBlog = (m) => {
    if (Date.now() - lastGateBlogAt > 1000) { lastGateBlogAt = Date.now(); blog('gate: ' + m); }
  };
  const isOsUriDrag = (ev) => {
    if (!ev.isTrusted) { gateBlog('drag not trusted'); return false; }
    const dt = ev.dataTransfer;
    if (!dt) { gateBlog('no dataTransfer'); return false; }
    try {
      const types = [...dt.types];
      if (!types.includes('text/uri-list')) { gateBlog('no uri-list: ' + types.join(',')); return false; }
      if (types.includes('Files')) { gateBlog('has Files (app handles natively)'); return false; }
      return true;
    } catch (e) { gateBlog('types probe threw ' + String(e).slice(0, 40)); return false; }
  };
  // dragover 必须 preventDefault: 否则 WebKit 默认动作 = 拖放即整页导航到被拖
  // 文件(用户真机实证: 拖 markdown → 整窗变乱码文档), 且 drop 事件根本不会来。
  // dropEffect 不能硬写 'copy': 拖来源只允许 move/link 时不兼容的 dropEffect
  // 会被浏览器直接判"不可放置"(光标有着落点消失——用户真机实证), 必须顺着
  // dataTransfer.effectAllowed(来源允许的动作集)选兼容值。
  let lastDragBlogAt = 0;
  document.addEventListener('dragenter', (ev) => {
    if (!isOsUriDrag(ev)) return;
    showDropHint('松开,把文件添加到会话');
  }, true);
  document.addEventListener('dragover', (ev) => {
    if (!isOsUriDrag(ev)) return;
    ev.preventDefault();
    showDropHint('松开,把文件添加到会话');
    try {
      const dt = ev.dataTransfer;
      const ea = dt.effectAllowed || 'uninitialized';
      let de = 'copy';
      if (ea === 'move') de = 'move';
      else if (ea === 'link') de = 'link';
      else if (ea === 'none') de = 'none';
      // copy / copyMove / copyLink / all / uninitialized → copy
      dt.dropEffect = de;
      if (Date.now() - lastDragBlogAt > 1500) {
        lastDragBlogAt = Date.now();
        blog('dragover: prevented, effectAllowed=' + ea + ' → dropEffect=' + de);
      }
    } catch (e) {
      blog('dragover: effectAllowed probe failed ' + String(e).slice(0, 60));
    }
  }, true);
  document.addEventListener('dragleave', (ev) => {
    if (!isOsUriDrag(ev)) return;
    if (!ev.relatedTarget) hideDropHint(); // 离开窗口才收; 窗口内换元素不误收
  }, true);
  document.addEventListener('drop', (ev) => {
    if (!isOsUriDrag(ev)) return;
    ev.preventDefault();      // 拦掉导航默认动作
    ev.stopPropagation();     // 应用过滤本就会无视, 双保险
    hideDropHint();
    let text = '';
    try { text = ev.dataTransfer.getData('text/uri-list') || ''; } catch (e) { /* 空转 */ }
    const uris = parseFileUris(text);
    if (uris.length === 0) { blog('drop: uri-list without file:// entries'); return; }
    const inv = tauriInvoke();
    if (inv === null) { blog('drop: no IPC'); return; }
    blog('drop: relay ' + uris.length + ' uris');
    inv('read_file_paths', { paths: uris }).then((list) => {
      const files = filesFromPayload(list);
      if (files.length === 0) { blog('drop: nothing readable'); return; }
      const dt = new DataTransfer();
      for (const f of files) dt.items.add(f);
      const sev = new DragEvent('drop', { dataTransfer: dt, bubbles: true, cancelable: true });
      document.dispatchEvent(sev);
      blog('drop: synthetic drop dispatched (' + files.length + ' files)');
    }).catch((e) => blog('drop: relay failed ' + String(e).slice(0, 90)));
  }, true);

  // —— 原生 DragDropEvent 中继(Tauri 官方路径, Linux 壳) ——
  // 壳进程(handle_native_drop)读文件字节后 emit dsh-file-drop, 这里重建 File
  // 重放合成 drop —— 与上面的 DOM uri-list 兜底通道由壳侧指纹去重, 不双附件。
  // __TAURI__.event 由 wry 异步注入, init 时刻可能未就绪: 重试至就绪(≤10s)。
  const attachNative = (attempt) => {
    try {
      const api = window.__TAURI__ && window.__TAURI__.event;
      if (api && typeof api.listen === 'function') {
        const pDrop = api.listen('dsh-file-drop', (e) => {
          const files = filesFromPayload(e && e.payload);
          if (files.length === 0) { blog('native: empty payload'); return; }
          const dt = new DataTransfer();
          for (const f of files) dt.items.add(f);
          const sev = new DragEvent('drop', { dataTransfer: dt, bubbles: true, cancelable: true });
          document.dispatchEvent(sev);
          blog('native: relayed ' + files.length + ' files');
        });
        // 跳过原因(目录/超限/读失败/非 file://)→ 用户可见 toast, 不再只落日志
        const pNotice = api.listen('dsh-drop-notice', (e) => {
          const list = e && e.payload;
          if (!list || !list.length) return;
          showNotice(Array.isArray(list) ? list.slice(0, 3).join('\n') : String(list));
        });
        // listen 返回 unlisten promise: 挂上 catch, IPC 断裂时不留未处理拒绝
        if (pDrop && typeof pDrop.catch === 'function') {
          pDrop.catch((e) => blog('native: file-drop listen failed ' + String(e).slice(0, 60)));
        }
        if (pNotice && typeof pNotice.catch === 'function') {
          pNotice.catch((e) => blog('native: notice listen failed ' + String(e).slice(0, 60)));
        }
        blog('native: dsh-file-drop listener attached');
        return;
      }
    } catch (e) { blog('native: attach failed ' + String(e).slice(0, 60)); }
    if (attempt < 50) setTimeout(() => attachNative(attempt + 1), 200);
    else blog('native: __TAURI__.event never available (非壳环境?)');
  };
  attachNative(0);

  // —— 图像次通道: 观测者(野 blob img → fetch → 合成 paste) ——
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
      const dt = new DataTransfer();
      dt.items.add(file);
      const sev = new Event('paste', { bubbles: true, cancelable: true });
      Object.defineProperty(sev, 'clipboardData', { value: dt });
      img.remove();
      root.dispatchEvent(sev);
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
  blog('registered: paste/image + dragover + drop + watcher + native(retry)');
})();
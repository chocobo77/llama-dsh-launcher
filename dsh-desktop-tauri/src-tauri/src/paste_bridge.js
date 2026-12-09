// WebKitGTK 图像粘贴桥 —— 修「粘贴截图无效」(Linux 壳侧注入, 其它引擎上惰性)。
//
// 引擎级行为差(WebKitGTK 2.52 实测, 合成探针 diag-synth): 剪贴板是图像时,
// paste 事件的 clipboardData 为空(无 file item、无文本), 应用只认 file item
// (ui-conversation 的 PASTE_COMMAND / file-intake 的 clipboardFiles), 截图粘贴
// 因此静默无效; 同时引擎会把 <img src="blob:..."> 原生插进聚焦的 contenteditable,
// 在 Lexical 草稿里留下野 img(对话框异常的来源之一)。
//
// 桥接三步:
//   1. 记录每次 paste 的时刻(捕获阶段, 先于应用与 Lexical);
//   2. MutationObserver 盯 composer([data-composer-input]) 内窗口期新出现的
//      blob: 野 img —— 这是「图像剪贴板粘贴」的独有签名(文本粘贴/正常拖拽都不产生);
//   3. fetch 该 blob 取回字节 → 构造 File → 以带 clipboardData 的合成 paste 事件
//      重发给 composer(Lexical 的 PASTE_COMMAND 对事件鸭子类型,  plain Event +
//      defineProperty 即可被认领)→ 应用照常走 intakeFiles 附件链路 → 移除野 img。
//
// 不 preventDefault 原始 paste: 捕获阶段无法区分「图像剪贴板」与「空剪贴板」
// (两者的 clipboardData 都是空 items), 而原生插入产生的 blob 正是唯一可用的
// 字节来源 —— 让它发生, 再由桥接手。WebView2/Chromium 的 paste 自带 file item,
// 应用认领后原生插入被 preventDefault 掉, 野 img 不出现, 本桥全程惰性。
(() => {
  if (window.__dshPasteBridge) return;
  window.__dshPasteBridge = true;
  const COMPOSER = '[data-composer-input]';
  const WINDOW_MS = 2000; // paste 后多久之内出现的野 img 仍算「粘贴引起」
  let lastPasteAt = 0;
  document.addEventListener('paste', () => { lastPasteAt = Date.now(); }, true);
  const extOf = (type) => {
    const m = /^image\/([a-z0-9.+-]+)/i.exec(type || '');
    const ext = m ? m[1] : 'png';
    return ext === 'jpeg' ? 'jpg' : ext;
  };
  const bridge = async (img, root) => {
    img.dataset.dshPasteBridged = '1';
    const url = img.getAttribute('src') || '';
    try {
      const resp = await fetch(url);
      const blob = await resp.blob();
      const file = new File([blob], 'pasted-image.' + extOf(blob.type), { type: blob.type || 'image/png' });
      const dt = new DataTransfer();
      dt.items.add(file);
      // Lexical PASTE_COMMAND 鸭子类型收 clipboardData; 文档级 paste 路由
      // (file-intake) 见 defaultPrevented 或 EDITABLE 目标都会让路, 不会双吃。
      const ev = new Event('paste', { bubbles: true, cancelable: true });
      Object.defineProperty(ev, 'clipboardData', { value: dt });
      img.remove();
      root.dispatchEvent(ev);
    } catch (e) {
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
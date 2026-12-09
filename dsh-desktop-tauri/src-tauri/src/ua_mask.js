// WebKitGTK UA 掩码 —— 修「Shift+Enter 无法换行 / 输入时间距跳变」链
// (Linux 壳侧注入; WebView2/Chromium 上惰性)。
//
// WebKitGTK 的 UA 自带 "Version/x.y Safari/..."(实测: 诊断 harness A0 探针),
// 会误配 Lexical 的 IS_SAFARI 正则 /Version\/[\d.]+.*Safari/ —— Lexical 源码
// 注释承认 Android WebView 有同款误配, 但只排除了 Android。IS_SAFARI 且
// CAN_USE_BEFORE_INPUT 时 @lexical/plain-text 的 KEY_ENTER_COMMAND 对一切
// Enter 提前 return false: 不 preventDefault、也不走 INSERT_LINE_BREAK_COMMAND。
// 于是 Shift+Enter 的换行落到 WebKit 原生 contenteditable 插入, 绕过 Lexical
// 状态; 下一次编辑器更新(IME compositionend、继续打字等)触发 reconciliation,
// 分叉的 <br> 被改写/删除 —— 换行"无法正常", 跳动同时表现为输入框底部间距跳变。
//
// 掩码: 去掉 " Version/x.y" token(其余原样), IS_SAFARI 归 false, Enter 走
// preventDefault + INSERT_LINE_BREAK_COMMAND 的引擎无关路径(与 Chromium/
// Windows 壳一致), 且顺带关掉其余只为 Apple Safari 写的 Lexical 变通路径。
// 其它识别不受影响: IS_APPLE 看 navigator.platform(Linux x86_64, 本就 false),
// IS_CHROME/IS_FIREFOX/IS_IOS 找各自 token(本就 false), ui-primitives 的
// isMobileDevice 匹配 Android/iPhone 等 token, 掩码前后同为 false。
// WebView2/Chromium 的 UA 没有 Version token, replace 为 no-op, 全程惰性。
(() => {
  if (window.__dshUaMask) return;
  window.__dshUaMask = true;
  try {
    const orig = navigator.userAgent;
    const fixed = orig.replace(/ ?Version\/[\d.]+/, '');
    if (fixed !== orig) {
      Object.defineProperty(navigator, 'userAgent', { get: () => fixed, configurable: true });
    }
  } catch (e) {
    console.warn('dsh: UA mask failed', e);
  }
})();
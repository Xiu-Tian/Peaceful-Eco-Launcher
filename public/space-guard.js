// 普通页面不响应默认键盘滚动；保留编辑、下拉、滑块与可滚动日志的键盘操作。
export function suppressLauncherShortcuts(doc) {
  const scrollKeys = new Set(['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'PageUp', 'PageDown', 'Home', 'End']);
  const keyboardControls = 'input, textarea, select, [contenteditable]:not([contenteditable="false"]), [role="listbox"], [role="option"], [role="slider"], [role="combobox"], [role="menu"], [role="menuitem"], [tabindex]:not([tabindex="-1"])';
  doc.addEventListener('keydown', event => {
    if (event.isComposing) return;
    // 禁止 Tab / Shift+Tab 在启动器内切换焦点。
    if (event.key === 'Tab' && !event.ctrlKey && !event.altKey && !event.metaKey) {
      event.preventDefault();
      event.stopImmediatePropagation();
      return;
    }
    const key = event.key;
    const lower = key.toLowerCase();
    const browserShortcut = key === 'F5' || key === 'F7' || key === 'F12'
      || ((event.ctrlKey || event.metaKey) && !event.altKey &&
        (['r', '+', '-', '=', '0'].includes(lower) || (event.shiftKey && ['i', 'j', 'c'].includes(lower))));
    if (browserShortcut) {
      event.preventDefault();
      event.stopImmediatePropagation();
      return;
    }
    if (event.ctrlKey || event.altKey || event.metaKey || !scrollKeys.has(key)) return;
    const target = event.target;
    if (target?.isContentEditable || target?.closest?.(keyboardControls)) return;
    event.preventDefault();
  }, true);
  // MainForm disables zoom in WebView2. A cancelable document wheel listener
  // would make every scroll wait for the renderer, even without Ctrl.
  if (doc.defaultView?.chrome?.webview) return;
  doc.addEventListener('wheel', event => {
    if (event.ctrlKey || event.metaKey) event.preventDefault();
  }, { capture: true, passive: false });
}

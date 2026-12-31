// Install before WebView controls receive focus, independently of module loading.
(() => {
  const textTypes = new Set(['text', 'search', 'password', 'email', 'url', 'tel', 'number']);
  function blockSpace(event) {
    if (event.key !== ' ' && event.key !== 'Spacebar' && event.code !== 'Space') return;
    const target = event.composedPath?.()[0] ?? event.target;
    if (target?.isContentEditable || target?.closest?.('textarea, [contenteditable="true"]')) return;
    if (target?.tagName === 'INPUT' && textTypes.has((target.type || 'text').toLowerCase())) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    // A custom listbox navigates from the focused row. Suppress activation
    // without losing the starting point for Arrow keys and Enter.
    if (target?.matches?.('[role="option"]')) return;
    // Chromium switches a mouse-focused button to :focus-visible even when
    // its default Space action is cancelled. Release only that control.
    if (event.type === 'keydown' && target?.matches?.(':focus')) target.blur();
  }
  window.addEventListener('keydown', blockSpace, true);
  window.addEventListener('keyup', blockSpace, true);
})();

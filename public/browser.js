/* Trusted launcher chrome only. Never injected into the external WebView2. */
export function initializeBrowser({ native, state }) {
  const page = document.getElementById('viewDeepSeek');
  const viewport = document.getElementById('browserViewport');
  const addressInput = document.getElementById('browserAddress');
  const logVersionSelect = document.getElementById('browserLogVersion');
  const logVersionTrigger = document.getElementById('browserLogVersionTrigger');
  const logVersionCurrent = document.getElementById('browserLogVersionCurrent');
  const logVersionPanel = document.getElementById('browserLogVersionPanel');
  const logVersionOptions = document.getElementById('browserLogVersionOptions');
  const logVersionPicker = document.getElementById('browserLogSection');
  const copyLogButton = document.getElementById('browserCopyLog');
  // Keep native caret/drag selection; don't let launcher window dragging consume it.
  ['mousedown','pointerdown','dblclick'].forEach(type => addressInput.addEventListener(type, event => event.stopPropagation()));
  let lastLayout = '', lastPickerLayout = '', scheduled = false, layoutFailed = false, layoutRequest = 0;
  let copyTimer, logTargets = [], renderedLogOptions = '', manualLogKey = '', editingAddress = false;
  const status = text => { document.getElementById('browserStatus').textContent = text; };
  const normalizePath = value => String(value || '').replace(/[\\/]+$/, '').toLowerCase();
  const logTargetKey = (id, gameDir) => JSON.stringify([id || '', gameDir || '']);
  const pickerOpen = () => logVersionTrigger.getAttribute('aria-expanded') === 'true';
  function placeLogVersionPicker() {
    const rect = logVersionTrigger.getBoundingClientRect();
    const width = Math.round(Math.min(380, rect.width, window.innerWidth - 16));
    const desired = Math.min(320, 12 + logTargets.length * 50);
    const below = Math.max(0, window.innerHeight - rect.bottom - 14);
    const height = Math.floor(Math.min(desired, below));
    if (width <= 0 || height <= 0) return setLogVersionPickerOpen(false);
    const x = Math.round(Math.max(8, Math.min(rect.left, window.innerWidth - width - 8)));
    const y = Math.round(rect.bottom + 6);
    if (!native) {
      const signature = [x, y, width, height].join(',');
      if (signature === lastPickerLayout) return;
      lastPickerLayout = signature;
      Object.assign(logVersionPanel.style, { left:`${x}px`, top:`${y}px`, width:`${width}px`, height:`${height}px` });
      return;
    }
    const body = {
      action:'log-picker', open:true, x, y, width, height,
      anchorX:Math.round(rect.left), anchorY:Math.round(rect.top),
      anchorWidth:Math.round(rect.width), anchorHeight:Math.round(rect.height),
      viewportWidth:window.innerWidth, theme:document.documentElement.dataset.theme,
      reduceMotion:window.__reduceMotion === true || document.documentElement.classList.contains('reduce-motion')
        || window.matchMedia('(prefers-reduced-motion: reduce)').matches,
      selectedKey:logVersionSelect.value,
      items:[...logVersionSelect.options].map(option => ({ key:option.value, label:option.textContent, gameDir:option.title })),
    };
    const signature = JSON.stringify(body);
    if (signature === lastPickerLayout) return;
    lastPickerLayout = signature;
    void native('/sys/browser', body).catch(error => {
      if (lastPickerLayout !== signature) return;
      lastPickerLayout = '';
      logVersionTrigger.setAttribute('aria-expanded', 'false');
      status(error.message || '无法显示版本列表。');
    });
  }
  function setLogVersionPickerOpen(open, focusSelected = false) {
    const expanded = Boolean(open && logTargets.length && !page.hidden);
    if (!expanded && !pickerOpen()) return;
    logVersionTrigger.setAttribute('aria-expanded', String(expanded));
    logVersionPanel.hidden = native ? true : !expanded;
    if (!expanded) {
      lastPickerLayout = '';
      if (native) void native('/sys/browser', { action:'log-picker', open:false }).catch(() => {});
      return;
    }
    if (window.innerHeight - logVersionTrigger.getBoundingClientRect().bottom < 120)
      logVersionTrigger.scrollIntoView({ block:'nearest', inline:'nearest', behavior:'instant' });
    placeLogVersionPicker();
    if (!native && focusSelected && pickerOpen()) {
      const selected = logVersionOptions.querySelector('[aria-selected="true"]')
        || logVersionOptions.querySelector('[role="option"]');
      selected?.focus();
    }
  }
  function selectLogVersion(key) {
    const target = logTargets.find(item => item.key === key);
    if (!target) return;
    manualLogKey = target.key;
    refreshLogVersions();
    setLogVersionPickerOpen(false);
    logVersionTrigger.focus();
    status(`复制日志目标：${target.label}`);
  }
  function renderLogVersionOptions() {
    if (native) return;
    const optionTargets = logTargets.length ? [...logVersionSelect.options] : [];
    const signature = JSON.stringify(optionTargets.map(option => [option.value, option.textContent, option.title]));
    if (signature !== renderedLogOptions) {
      renderedLogOptions = signature;
      logVersionOptions.replaceChildren();
      for (const target of optionTargets) {
        const option = document.createElement('button');
        option.type = 'button';
        option.className = 'cs-option';
        option.setAttribute('role', 'option');
        option.setAttribute('aria-selected', 'false');
        option.tabIndex = -1;
        option.dataset.logKey = target.value;
        option.title = target.title;
        const label = document.createElement('span');
        label.className = 'cs-option-copy';
        const name = document.createElement('b');
        name.textContent = target.textContent;
        const path = document.createElement('small');
        path.textContent = target.title;
        label.append(name, path);
        const mark = document.createElement('span');
        mark.className = 'cs-check';
        mark.setAttribute('aria-hidden', 'true');
        option.append(label, mark);
        option.addEventListener('click', () => selectLogVersion(target.value));
        logVersionOptions.append(option);
      }
    }
    const selectedKey = logVersionSelect.value;
    for (const option of logVersionOptions.querySelectorAll('[role="option"]')) {
      const selected = option.dataset.logKey === selectedKey;
      option.classList.toggle('selected', selected);
      option.setAttribute('aria-selected', String(selected));
      option.tabIndex = selected ? 0 : -1;
    }
  }
  function refreshLogVersions() {
    // A boot snapshot can arrive many times before the browser is ever opened.
    if (page.hidden) return;
    const installed = state.boot?.installed;
    const ready = Array.isArray(installed);
    const instances = Array.isArray(state.boot?.instances) ? state.boot.instances : [];
    const byVersion = new Map();
    for (const instance of instances) {
      const key = logTargetKey(instance.id, normalizePath(instance.gameDir));
      if (!byVersion.has(key)) byVersion.set(key, instance);
    }
    const next = (ready ? installed : []).filter(version => version?.id).map(version => {
      const gameDir = version.gameDir || state.selectedGameDir || state.browserGameDir || '';
      const saved = byVersion.get(logTargetKey(version.id, normalizePath(gameDir)));
      const name = saved?.name || version.name || version.id;
      const loader = saved?.loader || version.loader || '';
      const mc = saved?.mc || version.mc || '';
      const detail = [loader, mc].filter(Boolean).join(' ');
      return { id: version.id, gameDir, name, key: logTargetKey(version.id, gameDir),
        loader, mc, detail, label: detail ? `${name} · ${detail}` : name };
    });
    const unchanged = next.length && next.length === logTargets.length &&
      next.every((item, i) => item.key === logTargets[i].key && item.label === logTargets[i].label);
    logTargets = next;
    const emptyLabel = ready ? '没有可选版本' : '正在读取版本…';
    // A fallback populated during bootstrap isn't an explicit picker choice.
    const currentId = state.selected || state.browserInstance;
    const currentDir = normalizePath(state.selected ? state.selectedGameDir : state.browserGameDir);
    const current = logTargets.find(target => target.id === currentId && normalizePath(target.gameDir) === currentDir);
    const available = key => logTargets.some(target => target.key === key);
    if (manualLogKey && !available(manualLogKey)) manualLogKey = '';
    const selectedKey = manualLogKey || current?.key
      || (available(logVersionSelect.value) ? logVersionSelect.value : logTargets[0]?.key || '');
    if (!unchanged) {
      logVersionSelect.replaceChildren();
      if (!logTargets.length) {
        const option = document.createElement('option');
        option.value = '';
        option.textContent = emptyLabel;
        logVersionSelect.append(option);
      } else {
        const duplicateLabels = new Map();
        for (const target of logTargets) duplicateLabels.set(target.label, (duplicateLabels.get(target.label) || 0) + 1);
        for (const target of logTargets) {
          const option = document.createElement('option');
          option.value = target.key;
          const directoryName = target.gameDir.split(/[\\/]/).filter(Boolean).pop() || target.gameDir;
          option.textContent = duplicateLabels.get(target.label) > 1
            ? `${target.label} · ${directoryName}` : target.label;
          option.title = target.gameDir || target.id;
          logVersionSelect.append(option);
        }
      }
    }
    logVersionSelect.value = selectedKey;
    logVersionSelect.disabled = logTargets.length === 0;
    logVersionTrigger.disabled = logTargets.length === 0;
    const selected = logTargets.find(target => target.key === selectedKey);
    logVersionCurrent.textContent = selected
      ? (logVersionSelect.selectedOptions[0]?.textContent || selected.label) : emptyLabel;
    logVersionTrigger.title = selected ? selected.gameDir || selected.id
      : ready ? '请先安装或刷新游戏版本' : emptyLabel;
    renderLogVersionOptions();
    if (!logTargets.length) setLogVersionPickerOpen(false);
    else if (pickerOpen()) schedule();
  }
  async function command(action, extra = {}) {
    if (!native) { status('内置浏览器需要使用 Windows EXE；网页开发模式请在外部浏览器打开 https://chat.deepseek.com/。'); return; }
    const request = action === 'layout' ? ++layoutRequest : 0;
    if (request) layoutFailed = false;
    try { return await native('/sys/browser', { action, ...extra }); }
    catch (e) {
      if (request && request !== layoutRequest) return;
      if (request) layoutFailed = extra.visible;
      status(e.message + '；可使用外部浏览器打开。');
    }
  }
  function sync() {
    scheduled = false;
    if (pickerOpen()) {
      if (page.hidden) setLogVersionPickerOpen(false);
      else placeLogVersionPicker();
    }
    if (!native) return;
    const r = page.hidden ? { left:0, top:0, width:0, height:0 } : viewport.getBoundingClientRect();
    // The native child sits above HTML. Hit-test the portion actually on screen
    // and keep its HWND below the sticky toolbar when the main pane scrolls.
    const barBottom = r.height ? document.querySelector('#appRoot .topbar')?.getBoundingClientRect().bottom || 0 : 0;
    const top = Math.max(0, r.top, barBottom);
    const height = Math.max(0, Math.min(r.top + r.height, window.innerHeight) - top);
    const visible = r.width > 2 && height > 2;
    const hit = visible ? document.elementFromPoint(r.left + r.width / 2, top + height / 2) : null;
    const data = { visible: visible && (hit === viewport || viewport.contains(hit)),
      x:Math.round(r.left+1), y:Math.round(top+1), width:Math.max(0,Math.round(r.width-2)), height:Math.max(0,Math.round(height-2)),
      viewportWidth:window.innerWidth, theme:document.documentElement.dataset.theme };
    const key = page.hidden ? 'hidden' : JSON.stringify(data);
    if (key === lastLayout) return;
    lastLayout = key;
    // At most one necessary child-WebView layout update per animation frame.
    // The browser viewport itself is responsive; do not rebuild log-version
    // controls while resizing (the picker refreshes on open/user interaction).
    // Always send the initial hidden state too. The native WebView2 is a
    // separate child HWND and survives trusted-page reloads; skipping this
    // message would leave it covering the newly loaded launcher page.
    void command('layout', data);
  }
  function schedule() {
    // Other pages also emit scroll, mutation and transition events. Once the
    // child HWND has been hidden, only a visible page needs another frame.
    if (scheduled || (page.hidden && lastLayout === 'hidden')) return;
    scheduled = true;
    requestAnimationFrame(sync);
  }
  document.querySelectorAll('[data-browser-action]').forEach(button => button.addEventListener('click', () => {
    const action = button.dataset.browserAction;
    if (layoutFailed && action === 'reload') { layoutFailed = false; lastLayout = ''; schedule(); }
    else void command(action);
  }));
  addressInput.addEventListener('input', () => { editingAddress = true; });
  addressInput.addEventListener('blur', () => { editingAddress = false; });
  document.getElementById('browserAddressForm').addEventListener('submit', event => {
    event.preventDefault();
    editingAddress = false;
    void command('navigate', { url:addressInput.value });
  });
  logVersionTrigger.addEventListener('click', () => {
    refreshLogVersions();
    setLogVersionPickerOpen(logVersionTrigger.getAttribute('aria-expanded') !== 'true');
  });
  logVersionTrigger.addEventListener('keydown', event => {
    if (event.key === 'Escape' && logVersionTrigger.getAttribute('aria-expanded') === 'true') {
      event.preventDefault();
      setLogVersionPickerOpen(false);
      return;
    }
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
    event.preventDefault();
    refreshLogVersions();
    setLogVersionPickerOpen(true, true);
  });
  logVersionOptions.addEventListener('keydown', event => {
    const options = [...logVersionOptions.querySelectorAll('[role="option"]')];
    const index = options.indexOf(document.activeElement);
    let next = index;
    if (event.key === 'ArrowDown') next = Math.min(options.length - 1, index + 1);
    else if (event.key === 'ArrowUp') next = Math.max(0, index - 1);
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = options.length - 1;
    else if (event.key === 'Escape') {
      event.preventDefault();
      setLogVersionPickerOpen(false);
      logVersionTrigger.focus();
      return;
    } else return;
    event.preventDefault();
    options[next]?.focus();
  });
  document.addEventListener('pointerdown', event => {
    if (!logVersionTrigger.contains(event.target) && !logVersionPanel.contains(event.target)) setLogVersionPickerOpen(false);
  });
  if (!native) document.addEventListener('focusout', event => {
    if (!logVersionPicker.contains(event.target) && !logVersionPanel.contains(event.target)) return;
    queueMicrotask(() => {
      if (document.activeElement !== logVersionTrigger && !logVersionPanel.contains(document.activeElement)) {
        setLogVersionPickerOpen(false);
      }
    });
  });
  window.addEventListener('pel-browser-log-picker-closed', event => {
    lastPickerLayout = '';
    logVersionTrigger.setAttribute('aria-expanded', 'false');
    logVersionPanel.hidden = true;
    if (!page.hidden && event.detail?.restoreFocus) logVersionTrigger.focus();
  });
  window.addEventListener('pel-browser-log-version-selected', event => {
    const key = event.detail?.key;
    if (key) selectLogVersion(key);
  });
  copyLogButton.addEventListener('click', async () => {
    refreshLogVersions();
    const target = logTargets.find(item => item.key === logVersionSelect.value);
    if (!target) { status('没有可选择的游戏版本，请先刷新游戏列表。'); return; }
    clearTimeout(copyTimer);
    copyLogButton.disabled = true;
    copyLogButton.textContent = '正在读取…';
    status(`正在读取「${target.label}」的最新游戏日志…`);
    try {
      if (!native) throw new Error('复制游戏日志需要使用 Windows EXE。');
      const result = await native('/sys/browser/copy-log', { id: target.id, gameDir: target.gameDir }, null, 30000);
      copyLogButton.textContent = '已复制';
      const file = result?.fileName ? `（${result.fileName}${result.lastWriteTime ? `，${result.lastWriteTime.replace('T', ' ')}` : ''}）` : '';
      status(`已复制「${target.label}」的最新游戏日志${file}。已隐藏常见敏感信息，请检查后再粘贴。不会自动发送。`);
      clearTimeout(copyTimer); copyTimer = setTimeout(() => { copyLogButton.textContent = '复制日志'; }, 2200);
    } catch (e) {
      copyLogButton.textContent = '复制失败';
      status(`复制日志失败：${e.message || '请稍后重试。'}`);
      clearTimeout(copyTimer); copyTimer = setTimeout(() => { copyLogButton.textContent = '复制日志'; }, 3000);
    } finally { copyLogButton.disabled = false; }
  });
  window.addEventListener('pel-browser-state', event => {
    const data = event.detail;
    const progress = document.getElementById('browserDownloadProgress');
    const progressBar = document.getElementById('browserDownloadProgressBar');
    const progressText = document.getElementById('browserDownloadProgressText');
    const formatBytes = value => value >= 1048576 ? (value / 1048576).toFixed(1) + ' MB'
      : value >= 1024 ? Math.round(value / 1024) + ' KB' : value + ' B';
    const flash = document.getElementById('browserFlash');
    const mode = data.downloadPending || data.modulePending || data.updatePending ? '' : data.flashState;
    const flashMessages = {
      offer: '检测到 Flash 游戏，需下载 Ruffle 兼容组件。',
      downloading: '正在下载 Ruffle 兼容组件…',
      failed: 'Ruffle 下载或校验失败。',
      ready: 'Flash 兼容模式已启用。',
      unsupported: '此 Flash 游戏暂不兼容。',
    };
    flash.hidden = !Object.hasOwn(flashMessages, mode);
    if (!flash.hidden) {
      const downloading = mode === 'downloading';
      const bar = document.getElementById('browserFlashProgress');
      if (flash.dataset.mode !== mode) {
        flash.dataset.mode = mode;
        document.getElementById('browserFlashMessage').textContent = flashMessages[mode];
        document.getElementById('browserFlashActions').hidden = mode === 'ready' || mode === 'unsupported';
        const install = document.getElementById('browserFlashInstall');
        install.hidden = downloading;
        install.textContent = mode === 'failed' ? '重试' : '下载并启用';
        bar.hidden = !downloading;
      }
      const total = Math.max(0, Number(data.flashTotal) || 0);
      const bytes = Math.max(0, Number(data.flashBytes) || 0);
      if (downloading && total) {
        bar.max = total;
        bar.value = Math.min(bytes, total);
      } else bar.removeAttribute('value');
      document.getElementById('browserFlashSize').textContent = downloading
        ? formatBytes(bytes) + (total ? ' / ' + formatBytes(total) : '')
        : mode === 'offer' && total ? formatBytes(total) : '';
    }
    progress.hidden = !data.downloadPending;
    if (data.downloadPending) {
      const bytes = Math.max(0, Number(data.downloadBytes) || 0);
      const total = Math.max(0, Number(data.downloadTotal) || 0);
      progressBar.removeAttribute('value');
      if (total > 0) {
        progressBar.max = total;
        progressBar.value = Math.min(bytes, total);
        progressText.textContent = data.downloadVerifying ? '正在校验…'
          : `${Math.min(100, Math.floor(bytes * 100 / total))}% · ${formatBytes(bytes)} / ${formatBytes(total)}`;
      } else progressText.textContent = data.downloadVerifying ? '正在校验…' : `${formatBytes(bytes)} · 总大小未知`;
    }
    const address = document.getElementById('browserAddress');
    const nextAddress = data.url || 'https://chat.deepseek.com/';
    // Enter leaves focus in the address bar. Only protect an unsubmitted edit.
    if ((document.activeElement !== address || !editingAddress) && address.value !== nextAddress) address.value = nextAddress;
    document.getElementById('browserBack').disabled = !data.back;
    document.getElementById('browserForward').disabled = !data.forward;
    document.getElementById('browserCancelResource').hidden = !data.downloadPending;
    const importUpdate = document.getElementById('browserImportUpdate');
    const cancelUpdate = document.getElementById('browserCancelUpdate');
    if (importUpdate) importUpdate.hidden = !data.updatePending || data.updateDownloading;
    if (cancelUpdate) cancelUpdate.hidden = !data.updatePending;
    document.getElementById('browserImportModule').hidden = !data.modulePending || data.moduleDownloading;
    document.getElementById('browserCancelModule').hidden = !data.modulePending || data.moduleDownloading;
    document.querySelector('.browser-title').textContent = data.modulePending ? '夸克联机模块下载'
      : data.updatePending ? '夸克更新下载' : data.downloadPending ? 'CurseForge 下载' : '内置浏览器';
    const quarkBytes = () => formatBytes(Number(data.updateBytes) || 0)
      + (data.updateTotal ? ' / ' + formatBytes(Number(data.updateTotal)) : '');
    status(data.error || (data.downloadPending
      ? `请在官方页面点击下载：${data.downloadName}。PEL 会校验后自动接收。`
      : data.modulePending ? data.updateHint || (data.moduleDownloading ? quarkBytes()
        : '请在夸克网页完成登录，PEL 将查找并下载联机模块 ZIP。')
      : data.updateDownloading ? '正在下载更新：' + quarkBytes()
      : data.updatePending ? data.updateHint || '请在夸克网页完成登录，PEL 将查找并下载更新包。'
      : '独立网页 · 登录状态保存在本机 · 日志仅手动复制'));
  });
  new ResizeObserver(schedule).observe(viewport);
  const geometry = new MutationObserver(schedule);
  let wasHidden;
  function syncPageVisibility() {
    // A trigger can refresh synchronously between two visibility changes.
    if (wasHidden === page.hidden && !(page.hidden && logVersionSelect.length)) return;
    wasHidden = page.hidden;
    geometry.disconnect();
    if (page.hidden) {
      setLogVersionPickerOpen(false);
      logTargets = [];
      logVersionSelect.replaceChildren();
      logVersionSelect.disabled = logVersionTrigger.disabled = true;
      if (!native) {
        renderedLogOptions = '';
        logVersionOptions.replaceChildren();
      }
    } else {
      refreshLogVersions();
      // Overlays can hide the native child. Watch them only while it is in use.
      geometry.observe(document.body, { subtree:true, attributes:true, attributeFilter:['hidden','class','style','inert','open'] });
      geometry.observe(document.documentElement, { attributes:true, attributeFilter:['data-theme'] });
    }
    schedule(); // Also send initial hidden and the final hide to the native HWND.
  }
  new MutationObserver(syncPageVisibility).observe(page, { attributes:true, attributeFilter:['hidden'] });
  window.addEventListener('resize', schedule);
  window.addEventListener('scroll', schedule, true);
  document.addEventListener('animationend', schedule);
  document.addEventListener('transitionend', schedule);
  // Use the same body-level stacking context as the Settings dropdowns.
  if (!native) document.body.append(logVersionPanel);
  syncPageVisibility();
  return { refreshLogVersions };
}

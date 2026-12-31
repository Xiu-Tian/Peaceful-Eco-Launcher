// 实例加载器管理；所有修改均由后端事务执行。
export function createLoaderManager({ api, enhanceSelect, detail, active, visit, toast, completed, openTasks }) {
  const $ = s => document.querySelector(s);
  const pane = $('#paneComponents'), dialog = $('#loaderConfirm');
  let key = '', renderedVisit = -1, generation = 0, isolationGeneration = 0, action = null, tracked = '';
  const names = { vanilla: '原版', fabric: 'Fabric', quilt: 'Quilt', forge: 'Forge', neoforge: 'NeoForge' };
  const rootBody = d => ({ id: d.id, gameDir: d.gameDir });
  const current = () => detail();
  const identity = d => d ? JSON.stringify([d.gameDir, d.id]) : '';
  const currentInstance = d => !!d && renderedVisit === visit() && identity(d) === key && identity(current()) === key;
  // 预览和恢复共用确认框。校验发起操作的实例与选择，不让旧回包接管新对话框。
  const currentAction = request => request && request === action && active() && currentInstance(request.d)
    && (request.row ? request.sequence === isolationGeneration
      : request.kind === $('#loaderKind').value && (request.kind === 'vanilla' || request.version === $('#loaderVersion').value));
  const el = (tag, text) => { const n = document.createElement(tag); n.textContent = text; return n; };
  const option = (value, label) => new Option(label, value);
  for (const select of [$('#loaderKind'), $('#loaderVersion')]) {
    enhanceSelect(select);
    select.closest('.cs').querySelector('.cs-trigger').setAttribute('aria-label', select.getAttribute('aria-label'));
  }
  function close() {
    action = null;
    if (!dialog.open || dialog.classList.contains('is-closing')) return;
    window.PelDialogs.close(dialog, () => dialog.close());
  }
  dialog.addEventListener('cancel', e => { e.preventDefault(); close(); });
  dialog.addEventListener('keydown', e => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); } });
  $('#loaderConfirmCancel').onclick = close;
  function syncPreviewButton() {
    const d = current(), kind = $('#loaderKind').value, select = $('#loaderVersion');
    const info = d && (instanceInfo(d) || d);
    const same = !!info && (info.loader || 'vanilla') === kind
      && (kind === 'vanilla' || (!!select.value && select.value === info.loaderVersion));
    const ready = !!d && (kind === 'vanilla' || (!select.disabled && !!select.value));
    const button = $('#loaderPreview');
    button.disabled = !ready || same;
    button.textContent = same ? '当前已是此版本' : '预览变更';
  }
  async function versions() {
    const d = current(), k = $('#loaderKind').value, seq = ++generation;
    action = null;
    const select = $('#loaderVersion');
    select.replaceChildren(option('', k === 'vanilla' ? '无需加载器版本' : '正在获取版本…'));
    select.disabled = true; syncPreviewButton();
    select.__csSync?.();
    if (k === 'vanilla') return;
    try {
      const r = await api('/api/loader-management/versions?mc=' + encodeURIComponent(d.mc) + '&kind=' + k);
      if (seq !== generation || !currentInstance(d)) return;
      const list = Array.isArray(r) ? r : [];
      select.replaceChildren(...list.map(v => option(v.version, v.version + (v.stable ? ' · 稳定' : ''))));
      if (!list.length) select.append(option('', '没有适合这个游戏版本的加载器'));
      select.disabled = !list.length;
      const inst = instanceInfo(d);
      if (inst?.loader === k && list.some(v => v.version === inst.loaderVersion)) select.value = inst.loaderVersion;
      syncPreviewButton();
      select.__csSync?.();
    } catch (e) {
      if (seq === generation && currentInstance(d)) { select.replaceChildren(option('', '获取失败，请重新选择')); select.__csSync?.(); toast(e.message); }
    }
  }
  let instanceInfo = () => null;
  async function isolated(d) {
    const list = $('#loaderIsolated');
    // 隔离列表与加载器版本独立刷新；切换根目录时立即移除旧行及其恢复入口。
    const sequence = ++isolationGeneration;
    const currentList = () => sequence === isolationGeneration && currentInstance(d);
    list.replaceChildren();
    $('#loaderLegacyIsolation').hidden = true;
    try {
      const rows = await api('/api/loader-management/isolated', rootBody(d));
      if (!currentList()) return;
      $('#loaderLegacyIsolation').hidden = !rows?.length;
      if (!rows?.length) { list.append(el('small', '没有需要恢复的模组')); return; }
      for (const row of rows) {
        const line = el('div', ''); line.className = 'loader-isolated-row';
        const button = el('button', '恢复'); button.type = 'button'; button.className = 'btn secondary';
        button.onclick = () => {
          if (!active() || !currentList()) return;
          action = { d, row, sequence };
          $('#loaderConfirmTitle').textContent = '把模组放回游戏？';
          $('#loaderConfirmSummary').textContent = row.file + ' 会放回游戏的 mods 文件夹。请先确认这个模组支持当前加载器。';
          $('#loaderNameRow').hidden = true;
          $('#loaderConfirmAction').textContent = '确认恢复'; dialog.showModal();
        };
        line.append(el('span', row.file), button); list.append(line);
      }
    } catch (e) {
      if (!currentList()) return;
      $('#loaderLegacyIsolation').hidden = false;
      list.replaceChildren(el('small', e.message));
    }
  }
  function render(d, lookup) {
    if (!d || !active()) return;
    instanceInfo = lookup;
    // A → B（详情尚未返回）→ A 时实例键相同，但上一次访问的操作已失效。
    if (identity(d) === key && renderedVisit === visit()) return;
    key = identity(d); renderedVisit = visit(); generation++; close();
    const info = lookup(d);
    const kind = info?.loader || d.loader || 'vanilla';
    const ver = info?.loaderVersion || d.loaderVersion || '';
    $('#loaderCurrent').textContent = 'Minecraft ' + (info?.mc || d.mc || '未知') + ' · ' + (names[kind] || kind) + (ver ? ' ' + ver : '');
    $('#loaderKind').value = names[kind] ? kind : 'vanilla';
    $('#loaderKind').__csSync?.();
    void versions(); void isolated(d);
  }
  $('#loaderKind').onchange = () => void versions();
  $('#loaderVersion').onchange = () => { action = null; syncPreviewButton(); };
  $('#loaderPreview').onclick = async () => {
    const d = current(), kind = $('#loaderKind').value, version = kind === 'vanilla' ? '' : $('#loaderVersion').value;
    if (!active() || !currentInstance(d)) return;
    const request = action = { d, kind, version };
    const seq = ++generation;
    $('#loaderPreview').disabled = true;
    try {
      const p = await api('/api/loader-management/preview', { ...rootBody(d), kind, version }, 60000);
      if (!currentAction(request)) return;
      request.preview = p;
      const label = (k, v) => (names[k] || k) + (v ? ' ' + v : '');
      $('#loaderConfirmTitle').textContent = '确认加载器变更';
      $('#loaderConfirmSummary').textContent = '确认将 ' + label(p.current, p.currentVersion) + ' 变更为 ' + label(p.target, p.targetVersion) + '？现有模组保持不变。';
      $('#loaderNameRow').hidden = false;
      $('#loaderNewName').value = p.suggestedName || d.name || d.id;
      $('#loaderConfirmAction').textContent = '确认变更';
      dialog.showModal();
    } catch (e) { if (currentAction(request)) toast(e.message); }
    finally { if (seq === generation) syncPreviewButton(); }
  };
  $('#loaderConfirmAction').onclick = async () => {
    const request = action;
    if (!dialog.open || dialog.classList.contains('is-closing') || !currentAction(request)) return close();
    const { d, row, preview: p } = request;
    $('#loaderConfirmAction').disabled = true;
    try {
      if (row) {
        await api('/api/loader-management/restore', { ...rootBody(d), transaction: row.transaction, file: row.file });
        if (!currentAction(request)) {
          // 关闭确认框不会撤销已交给后端的恢复，同一次访问仍需移除已恢复的行。
          if (!action && currentInstance(d) && request.sequence === isolationGeneration) void isolated(d);
          return;
        }
        toast('模组已恢复'); void isolated(d);
      } else if (p) {
        await api('/api/loader-management/start', { ...rootBody(d), kind: p.target, version: p.targetVersion,
          fingerprint: p.fingerprint, confirmed: true, name: $('#loaderNewName').value.trim() });
        tracked = identity(d);
        if (!currentAction(request)) return;
        close();
        openTasks();
        return;
      }
      close();
    } catch (e) { if (currentAction(request)) toast(e.message); }
    finally { $('#loaderConfirmAction').disabled = false; }
  };
  function task(t) {
    if (t?.kind === 'loader' && t.state === 'running') {
      tracked = JSON.stringify([t.gameDir, t.id]);
    } else if (tracked && t?.kind === 'loader' && t.state !== 'running') {
      const doneKey = tracked; tracked = '';
      if (t.state === 'error') toast('加载器变更失败：' + (t.error || '未知错误'));
      else if (t.warning) toast(t.warning);
      else toast(t.state === 'done' ? '加载器变更完成' : '已取消，已恢复到更改前的状态');
      void completed(t.id, t.gameDir, t.state === 'done' ? (t.resultId || t.id) : t.id);
    }
  }
  function reset() { key = ''; generation++; }
  return { render, task, reset };
}

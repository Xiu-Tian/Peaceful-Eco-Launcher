// Manual selections are pinned; an empty relay delegates to EasyRelay's automatic mode.
const key = 'pel.online.relays.v1';
const presets = [
  { name: '自动选择（默认）', address: '' },
  { name: '公共中转 · 域名', address: 'tcp://easytier.weiai.org.cn:11010' },
  { name: '公共中转 · 固定 IP', address: 'tcp://101.251.179.30:11010' },
  { name: '公共中转 · 225284', address: 'tcp://225284.xyz:11010' },
  { name: '公共中转 · OPL', address: 'tcp://p.gldhn.top:11010' },
  { name: '公共中转 · Slarker', address: 'tcp://easytier-us.slarker.me:11010' }
];

export function normalizeRelay(input) {
  if (typeof input !== 'string') return '';
  const match = input.trim().toLowerCase().match(/^(?:tcp:\/\/)?([a-z0-9.-]+):([0-9]{1,5})$/);
  if (!match) return '';
  const [, host, port] = match;
  if (host.length > 253 || +port < 1 || +port > 65535) return '';
  const parts = host.split('.');
  if (parts.some(part => !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(part))) return '';
  if (/^[0-9.]+$/.test(host) && (parts.length !== 4 || parts.some(n => +n > 255 || String(+n) !== n))) return '';
  return 'tcp://' + host + ':' + Number(port);
}

export function createRelayPicker({ showToast, showConfirm }) {
  const el = suffix => document.getElementById('onlineRelay' + suffix);
  const select = el(''), form = el('Form'), add = el('Add'), remove = el('Remove');
  const address = el('Address'), name = el('Name'), hint = el('Hint');
  let nodes = [], selected = '', active = '', locked = false;
  try {
    const saved = JSON.parse(localStorage.getItem(key) || '{}');
    if (Array.isArray(saved.nodes)) {
      for (const node of saved.nodes) {
        const url = normalizeRelay(node?.address);
        if (!url || [...presets, ...nodes].some(n => n.address === url)) continue;
        nodes.push({ name: String(node.name || '').slice(0, 24), address: url });
      }
    }
    selected = saved.selected || '';
  } catch { /* Use automatic mode if the saved list is unavailable. */ }

  function render() {
    const options = [...presets, ...nodes];
    if (!options.some(n => n.address === selected)) selected = '';
    select.replaceChildren(...options.map(n => {
      const endpoint = n.address.slice(6);
      const option = new Option(n.name && endpoint ? n.name + ' · ' + endpoint : n.name || endpoint, n.address);
      option.dataset.label = n.name || endpoint;
      if (n.name && endpoint) option.dataset.detail = endpoint;
      if (nodes.includes(n)) option.translate = false;
      return option;
    }));
    if (active && !options.some(n => n.address === active)) select.add(new Option(active, active));
    select.value = active || selected;
    select.__csSync?.();
    remove.hidden = !nodes.some(n => n.address === selected);
    hint.textContent = active ? '当前：' + active + ' · 结束联机后可切换'
      : selected ? '建房和检测：' + selected.slice(6)
      : '建房时自动切换备用地址，加入时跟随房主。';
  }
  function save(value) {
    selected = value;
    render();
    try { localStorage.setItem(key, JSON.stringify({ nodes, selected })); }
    catch { showToast('无法保存到本机，本次选择仅在当前窗口有效。'); }
  }
  const dialog = el('Dialog'), error = el('Error');

  function clearError() {
    address.removeAttribute('aria-invalid');
    error.hidden = true;
    error.textContent = '';
  }
  function dismiss() {
    // Release native modality now. CSS keeps only the painted exit, not an input lock.
    if (dialog.open) dialog.close();
  }
  select.addEventListener('change', () => save(select.value));
  add.addEventListener('click', () => {
    if (locked || dialog.open) return;
    form.reset();
    clearError();
    dialog.showModal();
    name.focus({ preventScroll: true });
  });
  el('Close').addEventListener('click', dismiss);
  el('Cancel').addEventListener('click', dismiss);
  // Handle Escape before the shared timed exit for other dialogs.
  dialog.addEventListener('cancel', event => {
    event.preventDefault();
    dismiss();
  }, true);
  address.addEventListener('input', clearError);
  form.addEventListener('submit', e => {
    e.preventDefault();
    if (locked || !dialog.open || dialog.inert) return;
    const url = normalizeRelay(address.value);
    if (!url) {
      address.setAttribute('aria-invalid', 'true');
      error.hidden = false;
      error.textContent = '请输入有效的域名或 IPv4 地址，端口范围为 1–65535。';
      address.focus();
      return;
    }
    const exists = [...presets, ...nodes].some(n => n.address === url);
    if (!exists) nodes.push({ address: url, name: name.value.trim() });
    save(url);
    dismiss();
    (el('Trigger') || select).focus({ preventScroll: true });
    if (exists) showToast('节点已存在，已切换到该节点。');
  });
  remove.addEventListener('click', () => {
    const target = selected;
    showConfirm('删除中转节点', '确定删除 ' + target + ' 吗？删除后恢复自动选择。', '删除', () => {
      if (locked || selected !== target) return;
      nodes = nodes.filter(n => n.address !== target);
      save('');
      (el('Trigger') || select).focus();
    }, '取消');
  });
  render();
  return {
    value: () => active || selected,
    update(snapshot, busy) {
      const next = snapshot?.running ? snapshot.relay || '' : '';
      if (next !== active) { active = next; render(); }
      const nextLocked = Boolean(busy || snapshot?.running);
      if (snapshot?.running && dialog.open) dismiss();
      if (locked === nextLocked) return;
      locked = nextLocked;
      for (const control of [select, add, remove, ...form.elements]) control.disabled = locked;
      select.__csSync?.();
    }
  };
}

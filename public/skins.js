const $ = id => document.getElementById(id);
const esc = x => String(x ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
let initialized = false, reload, accountsChanged;
const translatedNames = new Map();
let sequence = 0, active = '', viewer = null, transport;
let detailSequence = 0, closeTimer = 0, returnFocus = null;
function displayName(name) {
  if (document.documentElement.lang === 'en-US') return name || 'Skin';
  const translated = translatedNames.get(name);
  // Keep the original for suspicious machine output rather than inventing a name.
  return translated && /[\u3400-\u9fff]/.test(translated) &&
    translated.length <= Math.max(16, String(name || '').length * 2) &&
    !/[\n\r<>]|\b(?:undefined|null|https?)\b/i.test(translated) ? translated : (name || '皮肤');
}
const call = (path, body) => transport('/api/skins/' + path, body);
const favoritesKey = 'pel.skin-favorites.v1';
function readFavorites() {
  try {
    const rows = JSON.parse(localStorage.getItem(favoritesKey) || '[]');
    return Array.isArray(rows) ? rows.filter(s => s && /^[A-Za-z0-9_-]+$/.test(String(s.id))).slice(0, 500) : [];
  } catch { return []; }
}
let favorites = readFavorites();
function saveFavorites() {
  try { localStorage.setItem(favoritesKey, JSON.stringify(favorites)); }
  catch { $('catalogSkinStatus').textContent = '收藏保存失败，本机存储空间不足。'; return false; }
  const badge = $('modFavoritesOpen');
  if ($('viewResource') && !$('viewResource').hidden && document.querySelector('.resource-category.active')?.dataset.resourceType === 'skin')
    badge.textContent = '☆ 收藏皮肤（' + favorites.length + '）';
  return true;
}
const isFavorite = id => favorites.some(s => String(s.id) === String(id));
function toggleFavorite(s) {
  const old = favorites.slice();
  if (isFavorite(s.id)) favorites = favorites.filter(f => String(f.id) !== String(s.id));
  else favorites = [{id:String(s.id), name:s.name, by:s.by, author:s.author, publisher:s.publisher,
    arms:s.arms, picture:s.picture, page:s.page, license:s.license}, ...favorites].slice(0,500);
  if (!saveFavorites()) { favorites = old; return; }
  updateFavoriteAction(s);
}
function updateFavoriteAction(s) {
  const button = $('skinAction');
  button.textContent = isFavorite(s.id) ? '取消收藏' : '收藏皮肤';
  button.setAttribute('aria-pressed', String(isFavorite(s.id)));
}
function renderFavorites() {
  const list = $('skinFavoritesList');
  list.replaceChildren();
  $('skinFavoritesEmpty').hidden = favorites.length > 0;
  for (const s of favorites) {
    const row = document.createElement('article');
    row.className = 'mod-favorite-row';
    const img = document.createElement('img');
    img.className = 'skin-favorite-thumb';
    img.alt = '';
    img.src = 'https://mosaicary.com/api/skins/' + encodeURIComponent(s.id) + '/render.png';
    const title = document.createElement('b');
    title.textContent = displayName(s.name);
    const open = document.createElement('button');
    open.className = 'btn secondary'; open.textContent = '查看详情';
    open.onclick = () => closeFavorites(() => { void detail(s); });
    const remove = document.createElement('button');
    remove.className = 'btn secondary'; remove.textContent = '取消收藏';
    remove.onclick = () => { toggleFavorite(s); renderFavorites(); };
    row.append(img, title, open, remove); list.append(row);
  }
}
function openFavorites() {
  renderFavorites();
  window.PelDialogs.cancel($('skinFavoritesBack'));
  $('skinFavoritesBack').hidden = false;
  $('skinFavoritesClose').focus();
}
function closeFavorites(after) {
  const back = $('skinFavoritesBack');
  if (back.hidden || back.classList.contains('is-closing')) return;
  window.PelDialogs.close(back, () => {
    back.hidden = true;
    $('modFavoritesOpen')?.focus({preventScroll:true});
    after?.();
  });
}
function closeAccountPicker() {
  const options = $('skinAccountOptions');
  if (options.hidden) return;
  options.inert = true;
  options.hidden = true;
  $('skinAccountTrigger').setAttribute('aria-expanded', 'false');
}
function syncSkinPickers() {
  const select = $('skinInstallAccount');
  $('skinAccountValue').textContent = select.selectedOptions[0]?.textContent || '请选择账号';
  $('skinAccountTrigger').disabled = select.options.length <= 1 || select.disabled;
  $('skinInstallPanel').querySelectorAll('[data-skin-variant]').forEach(button => {
    const selected = button.dataset.skinVariant === $('skinInstallVariant').value;
    button.classList.toggle('selected', selected);
    button.setAttribute('aria-pressed', String(selected));
  });
}
function bindSkinPickers() {
  const trigger = $('skinAccountTrigger'), options = $('skinAccountOptions'), select = $('skinInstallAccount');
  trigger.onclick = () => {
    if (!options.hidden) { closeAccountPicker(); return; }
    options.replaceChildren();
    for (const option of select.options) {
      if (!option.value) continue;
      const row = document.createElement('button');
      row.type = 'button'; row.setAttribute('role', 'option');
      row.textContent = option.textContent;
      row.setAttribute('aria-selected', String(option.selected));
      row.onclick = () => {
        select.value = option.value;
        select.dispatchEvent(new Event('change', {bubbles:true}));
        syncSkinPickers(); closeAccountPicker(); trigger.focus();
      };
      options.append(row);
    }
    options.inert = false;
    options.hidden = false; trigger.setAttribute('aria-expanded', 'true');
    (options.querySelector('[aria-selected="true"]') || options.firstElementChild)?.focus();
  };
  options.addEventListener('keydown', e => {
    const rows = [...options.children], i = rows.indexOf(document.activeElement);
    if (['ArrowUp','ArrowDown','Home','End'].includes(e.key) && rows.length) {
      e.preventDefault();
      const next = e.key === 'Home' ? 0 : e.key === 'End' ? rows.length-1
        : Math.max(0, Math.min(rows.length-1, i + (e.key === 'ArrowDown' ? 1 : -1)));
      rows[next].focus();
    } else if (e.key === 'Tab') closeAccountPicker();
  });
  document.addEventListener('click', e => { if (!e.target.closest('.skin-account-picker')) closeAccountPicker(); });
  $('skinInstallPanel').querySelectorAll('[data-skin-variant]').forEach(button => {
    button.onclick = () => { $('skinInstallVariant').value = button.dataset.skinVariant; syncSkinPickers(); };
  });
}
function stop() {
  sequence++;
  if (active) { void call('cancel?request=' + active).catch(() => {}); active = ''; }
  close();
}
function close() {
  detailSequence++;
  closeAccountPicker();
  if (viewer) { viewer.dispose(); viewer = null; }
  const dialog = $('skinDialog');
  if (!dialog || dialog.hidden || dialog.classList.contains('is-closing')) return;
  dialog.classList.add('is-closing');
  dialog.inert = true;
  const finish = () => {
    dialog.hidden = true;
    dialog.classList.remove('open', 'is-closing');
    dialog.inert = false;
  };
  if (matchMedia('(prefers-reduced-motion: reduce)').matches || document.documentElement.classList.contains('reduce-motion')) finish();
  else closeTimer = setTimeout(finish, 140);
  if (returnFocus?.isConnected) returnFocus.focus({preventScroll:true});
  returnFocus = null;
}
function init(api, refresh, onAccountsChanged) {
  reload = refresh;
  accountsChanged = onAccountsChanged;
  transport = api;
  if (initialized) return;
  initialized = true;
  bindSkinPickers();
  $('skinAttribution').onclick = e => { e.preventDefault(); window.openSkinLink?.('https://mosaicary.com/skins'); };
  $('catalogSkinClose').onclick = close;
  $('skinDialog').addEventListener('click', e => { if (e.target === $('skinDialog')) close(); });
  document.addEventListener('keydown', e => {
    const dialog = $('skinDialog');
    if (dialog.hidden || dialog.classList.contains('is-closing')) return;
    if (e.key === 'Escape') {
      e.preventDefault(); e.stopPropagation();
      if (!$('skinAccountOptions').hidden) { closeAccountPicker(); $('skinAccountTrigger').focus(); }
      else close();
    }
    if (e.key === 'Tab') {
      const items = [...dialog.querySelectorAll('button:not([disabled]):not([hidden]), [tabindex="0"]')].filter(el => el.getClientRects().length);
      if (!items.length) return;
      if (e.shiftKey && document.activeElement === items[0]) { e.preventDefault(); items.at(-1).focus(); }
      else if (!e.shiftKey && document.activeElement === items.at(-1)) { e.preventDefault(); items[0].focus(); }
    }
  }, true);
  for (const id of ['skinArms','skinSort','skinCategory']) $(id).addEventListener('change', () => reload?.(), false);
  $('skinFavoritesClose').onclick = () => closeFavorites();
  $('skinFavoritesBack').onclick = e => { if (e.target === $('skinFavoritesBack')) closeFavorites(); };
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && !$('skinFavoritesBack').hidden) {
      e.stopPropagation(); closeFavorites();
    }
  }, true);
}
// Switching language must also update a skin grid kept alive behind Settings.
function refreshNames() {
  const labels = [...$('resourceGrid').querySelectorAll('.skin-card[data-index] b')];
  const paint = () => {
    for (const label of labels) {
      const original = label.dataset.originalName;
      label.textContent = displayName(original);
      label.title = original;
    }
  };
  paint();
  if (!labels.length || document.documentElement.lang === 'en-US' || !window.translateSkinNames) return;
  const seq = sequence;
  void window.translateSkinNames(labels.map(label => label.dataset.originalName)).then(names => {
    if (seq !== sequence || document.documentElement.lang === 'en-US') return;
    for (const [original, translated] of Object.entries(names)) {
      translatedNames.delete(original);
      translatedNames.set(original, translated);
      if (translatedNames.size > 384) translatedNames.delete(translatedNames.keys().next().value);
    }
    paint();
  }).catch(() => {});
}

async function load(page, state) {
  stop();
  const seq = sequence;
  state.resourceLoading = false;
  const grid = $('resourceGrid');
  const current = active = Math.random().toString(36).slice(2) + Date.now();
  $('resourceHeading').textContent = '皮肤';
  $('resourceCount').textContent = '正在读取…';
  $('resourceLoaded').textContent = '';
  $('resourceEmpty').hidden = true;
  $('resourceSearchHint').hidden = true;
  $('resourcePrev').disabled = $('resourceNext').disabled = true;
  grid.classList.add('skin-grid');
  grid.innerHTML = '<div class="resource-empty">正在读取皮肤…</div>';
  try {
    const params = new URLSearchParams({ page, request: current, q: $('resourceSearch').value.trim(),
      arms: $('skinArms').value, sort: $('skinSort').value, category: $('skinCategory').value });
    const data = await call('browse?' + params);
    if (seq !== sequence) return;
    const items = [...new Map((data.skins || []).map(s => [s.id, s])).values()];
    state.resourcePage = page;
    state.resourceTotalPages = data.pages || 1;
    $('resourceCount').textContent = (data.total || 0) + ' 个皮肤';
    $('resourcePage').textContent = '第 ' + page + ' / ' + state.resourceTotalPages + ' 页';
    $('resourcePrev').disabled = page <= 1;
    $('resourceNext').disabled = !data.next;
    grid.innerHTML = items.length ? items.map((s,i) => '<button class="resource-card skin-card" data-index="' + i + '">' +
      '<img loading="lazy" alt="" src="https://mosaicary.com/api/skins/' + esc(s.id) + '/render.png?v=' + encodeURIComponent((s.picture || '').split('v=')[1] || '') + '">' +
      '<b>' + esc(s.name) + '</b><small>' + esc(s.by || (s.found || s.authorUnknown ? '' : s.author?.name || s.publisher?.name || '')) + '</small></button>').join('') :
      '<div class="resource-empty">没有找到皮肤</div>';
    grid.querySelectorAll('[data-index]').forEach(b => b.onclick = () => detail(items[Number(b.dataset.index)]));
    grid.querySelectorAll('.skin-card b').forEach((label, i) => { label.dataset.originalName = items[i].name || ''; });
    refreshNames();
  } catch (e) {
    if (seq !== sequence) return;
    grid.innerHTML = '<div class="resource-empty">' + esc(e.message || '网络请求失败') + ' <button class="btn secondary" id="skinRetry">重试</button></div>';
    $('skinRetry').onclick = () => load(page, state);
    $('resourceCount').textContent = '读取失败';
  }
}
async function detail(s) {
  close();
  clearTimeout(closeTimer);
  const seq = ++detailSequence;
  const dialog = $('skinDialog');
  // Replacing the canvas guarantees that a disposed WebGL renderer cannot leave
  // the previous skin's last frame visible while the next preview is loading.
  const previousCanvas = $('skinCanvas');
  const canvas = previousCanvas.cloneNode(false);
  previousCanvas.replaceWith(canvas);
  returnFocus = document.activeElement;
  $('catalogSkinTitle').textContent = displayName(s.name);
  $('catalogSkinOriginal').textContent = s.name !== displayName(s.name) ? s.name : '';
  $('skinCredit').textContent = s.by || s.author?.name || s.publisher?.name || '未提供';
  $('skinLicense').textContent = s.license || '未提供授权';
  $('skinSource').hidden = !s.page;
  $('skinSource').onclick = () => window.openSkinLink?.(s.page);
  updateFavoriteAction(s);
  $('catalogSkinStatus').textContent = '正在加载预览…';
  const panel = $('skinInstallPanel'), target = $('skinInstallAccount');
  const confirm = $('skinInstallConfirm'), hint = $('skinInstallHint');
  const variant = $('skinInstallVariant');
  closeAccountPicker();
  target.replaceChildren(new Option('请选择账号', ''));
  variant.value = s.arms === 'slim' ? 'slim' : 'classic';
  syncSkinPickers();
  confirm.disabled = true;
  hint.textContent = '';
  let accountList = [], loadingAccounts = false;
  const updateTarget = () => {
    const account = accountList.find(a => a.id === target.value);
    confirm.disabled = !account;
    hint.textContent = account?.kind === 'offline'
      ? '离线皮肤保存在启动器并更新头像；游戏内显示需兼容的皮肤模组。'
      : account?.kind === 'microsoft' ? '将上传至所选正版账号。' : '仅列出正版和离线账号。';
  };
  target.onchange = updateTarget;
  const loadAccounts = async () => {
    if (loadingAccounts) return;
    loadingAccounts = true;
    hint.textContent = '正在读取账号…';
    try {
      const result = await transport('/api/accounts');
      if (seq !== detailSequence) return;
      accountList = (result.accounts || []).filter(a => a.kind === 'microsoft' || a.kind === 'offline');
      target.replaceChildren(new Option('请选择账号', ''));
      for (const a of accountList)
        target.add(new Option((a.name || a.displayName) + ' · ' + (a.kind === 'microsoft' ? '正版' : '离线'), a.id));
      updateTarget();
      syncSkinPickers();
      if (!accountList.length) hint.textContent = '暂无可用的正版或离线账号。';
    } catch (e) { if (seq === detailSequence) hint.textContent = e.message; }
    finally { loadingAccounts = false; }
  };
  void loadAccounts();
  confirm.onclick = async () => {
    const id = target.value;
    if (!accountList.some(a => a.id === id)) return;
    confirm.disabled = true;
    target.disabled = true;
    syncSkinPickers();
    hint.textContent = '正在安装…';
    try {
      const image = await call('preview?id=' + encodeURIComponent(s.id));
      await transport('/api/skins/install', {
        id, data:image.data, variant:variant.value, fileName:'skin.png'
      });
      accountsChanged?.(id);
      if (seq === detailSequence) hint.textContent = '已安装到所选账号。';
    } catch (e) { if (seq === detailSequence) hint.textContent = '安装失败：' + e.message; }
    finally {
      if (seq === detailSequence) { target.disabled = false; confirm.disabled = !target.value; syncSkinPickers(); }
    }
  };
  target.disabled = false;
  dialog.dataset.skinKey = s.sha256 || s.id;
  dialog.classList.remove('is-closing');
  dialog.inert = false;
  dialog.hidden = false;
  dialog.classList.add('open');
  $('catalogSkinClose').focus({preventScroll:true});
  $('skinAction').disabled = false;
  $('skinAction').onclick = () => toggleFavorite(s);
  try {
    const data = await call('preview?id=' + encodeURIComponent(s.id));
    if (seq !== detailSequence || dialog.hidden) return;
    const { createViewer } = await import('./skin-viewer.bundle.js');
    if (seq !== detailSequence || dialog.hidden) return;
    viewer = createViewer(canvas, 'data:image/png;base64,' + data.data, s.arms === 'slim');
    $('catalogSkinStatus').textContent = '';
  } catch(e) { if (seq === detailSequence) $('catalogSkinStatus').textContent = '预览失败：' + e.message; }
}
window.PelSkins = {init, load, stop, refreshNames, openFavorites, favoriteCount: () => favorites.length};


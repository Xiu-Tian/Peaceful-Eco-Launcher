const $ = id => document.getElementById(id);
let api, refresh, openDetail, initialized = false, seq = 0, request = '', favoriteOnly = false;
let images = [], imageIndex = 0, galleryRequest = 0, galleryAnimation = null;
const key = 'pel.map.favorites.v1';
function favorites() {
  try { const a = JSON.parse(localStorage.getItem(key) || '[]'); return Array.isArray(a) ? a : []; }
  catch { return []; }
}
function saveFavorites(a) { try { localStorage.setItem(key, JSON.stringify(a.slice(0, 500))); } catch {} badge(); }
function badge() { $('mapFavoritesOpen').textContent = '☆ 收藏地图（' + favorites().length + '）'; }
function el(tag, cls, text) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = text;
  return node;
}
function safeImage(url) { return typeof url === 'string' && /^https:\/\//i.test(url) ? url : ''; }
function init(transport, reload, open) {
  api = transport; refresh = reload; openDetail = open;
  if (initialized) return;
  initialized = true; badge();
  for (const id of ['mapCategory', 'mapSort']) $(id).addEventListener('change', () => { favoriteOnly = false; refresh(); });
  $('mapImagePrev').onclick = () => { if (images.length < 2) return; imageIndex = (imageIndex + images.length - 1) % images.length; gallery(-1); };
  $('mapImageNext').onclick = () => { if (images.length < 2) return; imageIndex = (imageIndex + 1) % images.length; gallery(1); };
}
function detail(item) { return openDetail(item); }
function toggleFavorite(item) {
  const a = favorites(), exists = a.some(x => x.id === item.id);
  saveFavorites(exists ? a.filter(x => x.id !== item.id) : [item, ...a]);
  if (favoriteOnly) refresh();
}
function stop() {
  seq++;
  favoriteOnly = false;
  if (request && api) { void api('/api/maps/cancel', {request}).catch(() => {}); request = ''; }
}
async function load(page, state) {
  const generation = ++seq;
  if (request) void api('/api/maps/cancel', {request}).catch(() => {});
  request = Math.random().toString(36).slice(2) + Date.now();
  const grid = $('resourceGrid');
  $('resourceHeading').textContent = favoriteOnly ? '收藏地图' : '地图';
  $('resourceCount').textContent = '正在读取…'; $('resourceLoaded').textContent = '';
  $('resourceEmpty').hidden = true; $('resourceSearchHint').hidden = true;
  $('resourcePrev').disabled = $('resourceNext').disabled = true;
  grid.classList.add('map-grid'); grid.replaceChildren(el('div', 'resource-empty', '正在读取地图…'));
  try {
    const q = $('resourceSearch').value.trim();
    const data = favoriteOnly ? {items:favorites().filter(x => !q || x.name.toLowerCase().includes(q.toLowerCase())), total:favorites().length, next:false}
      : await api('/api/maps/search', {request, page:String(page), q, mc:Array.from($('resourceVersion').selectedOptions, option => option.value).join(','),
          originalQuery:document.documentElement.lang === 'en-US' ? '1' : '0',
          category:$('mapCategory').value, sort:$('mapSort').value}, 45000);
    if (generation !== seq) return;
    request = '';
    const items = [...new Map((data.items || []).map(x => [x.id, x])).values()];
    state.resourcePage = page; state.resourceTotalPages = favoriteOnly ? 1 : Math.max(1, Math.ceil(data.total / 24));
    $('resourceCount').textContent = data.total + ' 个地图';
    $('resourcePage').textContent = '第 ' + page + ' / ' + state.resourceTotalPages + ' 页';
    $('resourcePrev').disabled = page <= 1; $('resourceNext').disabled = !data.next;
    grid.replaceChildren();
    if (!items.length) grid.append(el('div', 'resource-empty', '没有找到地图'));
    for (const item of items) {
      const card = el('button', 'resource-card map-card'); card.type = 'button';
      const cover = el('div', 'map-cover'), url = safeImage(item.cover);
      if (url) { const img = el('img'); img.alt = ''; img.loading = 'lazy'; img.referrerPolicy = 'no-referrer'; img.src = url; cover.append(img); }
      const body = el('div', 'map-card-body');
      body.append(el('b', '', item.name), el('small', '', (item.author || '作者未知') + ' · CurseForge'),
        el('small', '', (item.versions || []).filter(Boolean).slice(0, 3).join(' / ') || '版本未知'),
        el('small', '', (item.categories || []).slice(0, 2).join(' · ') + ' · ↓ ' + Number(item.downloads || 0).toLocaleString()));
      card.append(cover, body); card.onclick = () => detail(item); grid.append(card);
    }
  } catch (e) {
    if (generation === seq) { grid.replaceChildren(el('div', 'resource-empty', e.message || '地图加载失败')); $('resourceCount').textContent = '读取失败'; }
  }
}
function gallery(direction = 0) {
  const url = safeImage(images[imageIndex]);
  const image = $('mapImage'), request = ++galleryRequest;
  galleryAnimation?.cancel(); galleryAnimation = null;
  const display = () => {
    if (request !== galleryRequest) return;
    image.hidden = !url;
    if (url) image.src = url; else image.removeAttribute('src');
    if (url && direction && !document.documentElement.classList.contains('reduce-motion') &&
        !matchMedia('(prefers-reduced-motion: reduce)').matches) {
      galleryAnimation = image.animate([
        { opacity: .35, transform: `translateX(${direction * 6}px) scale(.99)` },
        { opacity: 1, transform: 'translateX(0) scale(1)' }
      ], { duration: 196, easing: 'cubic-bezier(.25,.46,.45,1)' });
    }
  };
  if (url && direction) {
    const preload = new Image();
    preload.onload = display;
    preload.onerror = () => { if (request === galleryRequest) { image.hidden = true; } };
    preload.src = url;
  } else display();
  $('mapImageCount').textContent = images.length ? (imageIndex + 1) + ' / ' + images.length : '暂无截图';
  $('mapImagePrev').disabled = $('mapImageNext').disabled = images.length < 2;
}
// 保留地图专属的截图与分页数据，文件和下载目标由资源详情弹窗统一渲染。
async function readPage(item, offset, mc = '') {
  if (offset || mc) return api('/api/maps/files', {id:item.id, offset:String(offset), ...(mc ? {mc} : {})}, 40000);
  const d = await api('/api/maps/detail', {id:item.id}, 50000);
  const doc = new DOMParser().parseFromString(d.description || item.summary || '', 'text/html');
  doc.querySelectorAll('script,style').forEach(x => x.remove());
  return { ...d.files, description:(doc.body.textContent || '').trim().slice(0, 6000),
    images:[...new Set([item.cover, ...(d.screenshots || [])].filter(safeImage))], license:d.license };
}
function preview(page) {
  images = page.images;
  imageIndex = 0;
  gallery();
  $('mapPreview').open = false;
  $('mapPreview').querySelector('.map-gallery').hidden = !images.length;
  $('mapDescription').textContent = [page.description, page.license].filter(Boolean).join('\n');
}
async function watchTask(transport, target = '', gameDir = '') {
  for (let i = 0; i < 1800; i++) {
    await new Promise(r => setTimeout(r, 1000));
    try {
      const task = await transport('/api/task');
      if (task.state !== 'running') {
        if (task.state === 'done' && target) window.refreshMapSaves?.(target, gameDir);
        return task;
      }
    } catch { return; }
  }
}
window.PelMaps = {init, load, stop, watchTask, favorites, detail, toggleFavorite, readPage, preview,
  removeFavorite: id => saveFavorites(favorites().filter(x => x.id !== id)),
  reset: () => { favoriteOnly = false; }};

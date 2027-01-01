const endpoint = '/api/multiplayer/environment';

export function setupRoomEnvironment({ api, esc, showConfirm, showToast, enhanceSelect, showTask }) {
  const get = id => document.getElementById('env' + id);
  const share = get('Share'), panel = get('Panel'), target = get('Target'), member = get('Peer');
  const fill = get('Fill'), refresh = get('Refresh'), status = get('Status');
  const direct = get('Direct'), hint = get('DirectHint');
  const toggle = get('Toggle'), fold = get('Body'), waiting = get('Waiting');
  let sessionId = '', host = false, sequence = 0, current, busy = false;
  let pending = Promise.resolve();
  try { share.checked = localStorage.getItem('pel.online.shareEnvironment') !== 'off'; } catch { }

  // Folding is local UI state. It must not revoke sharing or be reset by a poll.
  function expand(open) {
    toggle.disabled = !share.checked;
    fold.inert = !share.checked || !open;
    toggle.setAttribute('aria-expanded', String(!fold.inert));
    if (fold.inert) {
      target.__csClose?.();
      member.__csClose?.();
    }
  }
  toggle.addEventListener('click', () => expand(fold.inert));
  expand(share.checked);

  function choices(select, items, fallback) {
    const signature = JSON.stringify(items);
    if (select.dataset.options === signature) return;
    const previous = select.value;
    select.replaceChildren(...items.map(([key, title]) => new Option(title, key)));
    select.value = items.some(([key]) => key === previous) ? previous : fallback;
    select.dataset.options = signature;
    enhanceSelect(select);
    select.__csSync?.();
  }

  function card(label, env) {
    if (!env) return '';
    const loader = ({ fabric: 'Fabric', forge: 'Forge', neoforge: 'NeoForge', quilt: 'Quilt', vanilla: '原版' })[env.loader];
    return '<div><b>' + esc(label) + '</b><span>Minecraft ' + esc(env.mc || '未知') + ' · '
      + esc(typeof loader === 'string' ? loader : env.loader || '未知') + ' ' + esc(env.loaderVersion)
      + '</span><small>启用 ' + env.mods.length + ' 个模组文件</small></div>';
  }

  function group(name, list, changed = false) {
    if (!list?.length) return '';
    const version = m => esc(m.version || '版本未知') + ' · ' + esc(m.hash.slice(0, 8));
    const rows = list.map(m => {
      const mod = changed ? m.remote : m;
      return '<li><span>' + esc(mod.id || '未知 JAR') + '</span><small>'
        + (changed ? version(m.local) + ' → ' : '') + version(mod) + '</small></li>';
    });
    return '<details><summary>' + name + ' · ' + list.length + '</summary><ul tabindex="0">' + rows.join('') + '</ul></details>';
  }

  function render(data) {
    // The first response after a selection can contain only the scan status.
    // Do not replace either card, the direct-share row or the diff with that placeholder.
    if (data.scanning && panel.hasAttribute('aria-busy')) return;
    setUpdating(false);
    current = data;
    get('DirectField').hidden = !host;
    direct.checked = host && data.direct === true;
    direct.disabled = !host || !data.local;
    hint.hidden = host || !data.remote;
    hint.textContent = data.direct
      ? '房主直传已开启。双平台均未收录的文件将列入补齐清单，确认后从房主下载。中断后再次补齐可续传。'
      : '房主直传未开启。双平台均未收录时，可请房主在联机环境检测中开启模组共享。';
    const options = [['', '自动识别 · 优先运行中'], ...data.targets.map(t => [t.key, t.label])];
    if (target.value && !options.some(([key]) => key === target.value)) options.push([target.value, '原实例已不可用，请重新选择']);
    choices(target, options, '');
    const who = host ? member.selectedOptions[0]?.textContent || '好友' : '房主';
    const overview = card('本机 · ' + data.name + (data.running ? '（运行中）' : ''), data.local) + card(who, data.remote);
    if (get('Overview').dataset.content !== overview) {
      get('Overview').innerHTML = overview;
      get('Overview').dataset.content = overview;
    }
    const d = data.diff;
    const details = get('Details');
    const key = JSON.stringify([data.peer, data.target, data.revision, data.otherRevision, d?.disabled.length]);
    if (details.dataset.key !== key) {
      details.dataset.key = key;
      details.innerHTML = d ? group('本机缺少', d.missing) + group('版本或文件不同（本机 → 对方）', d.changed, true)
        + group('本机已禁用', d.disabled) + group('仅本机有', d.extra)
        + group('对方 ID 未知或重复，需手动核对', d.ambiguous) + group('文件相同', d.same) : '';
    }
    if (!d) {
      status.textContent = data.message || (host && !member.value ? '等待好友加入房间…' : '等待对方共享环境，请确认双方都使用支持检测的 PEL。');
    } else {
      const differences = [d.missing.length + ' 个缺失', d.changed.length + ' 个不同', d.extra.length + ' 个本机独有'];
      if (d.disabled.length) differences.push(d.disabled.length + ' 个已禁用');
      if (d.ambiguous.length) differences.push(d.ambiguous.length + ' 个待核对');
      const equal = d.same.length === data.local.mods.length && d.same.length === data.remote.mods.length;
      status.textContent = [...d.warnings, equal ? '启用的模组文件一致' : differences.join(' · '),
        d.missing.length && d.blocked ? d.blocked : ''].filter(Boolean).join('。');
    }
    fill.hidden = !d?.missing.length;
    fill.disabled = busy || !!d?.blocked;
  }

  function setUpdating(updating) {
    if (updating) panel.setAttribute('aria-busy', 'true');
    else panel.removeAttribute('aria-busy');
    get('Details').inert = updating;
    get('Overview').inert = updating;
  }

  function switchSelection({ refreshScan = false, keepDirect = false } = {}) {
    // Keep the prior layout, but invalidate its actions immediately. Only the
    // latest response may publish a comparison for the new selection.
    current = null;
    if (!keepDirect) direct.checked = false;
    direct.disabled = fill.disabled = true;
    setUpdating(true);
    void load(refreshScan);
  }

  function clear() {
    ++sequence;
    setUpdating(false);
    current = null;
    direct.checked = false;
    direct.disabled = true;
    get('DirectField').hidden = hint.hidden = true;
    fill.hidden = true;
    status.textContent = '正在检测联机环境…';
    get('Overview').replaceChildren();
    delete get('Overview').dataset.content;
    get('Details').replaceChildren();
    delete get('Details').dataset.key;
  }

  async function load(force = false, initial = true, setDirect) {
    refresh.hidden = !sessionId;
    refresh.disabled = !share.checked;
    waiting.hidden = !!sessionId;
    panel.hidden = !sessionId || !share.checked;
    if (!sessionId) return;
    const request = ++sequence;
    try {
      // Apply configuration in click order, even when an older status poll is still in flight.
      const body = { sessionId, share: share.checked, target: target.value, peer: member.value, refresh: force };
      if (typeof setDirect === 'boolean') Object.assign(body, { setDirect, key: current?.target, revision: current?.revision });
      const result = pending.then(() => api(endpoint, body));
      pending = result.catch(() => {});
      const data = await result;
      if (request === sequence && share.checked) {
        render(data);
        if (initial && data.scanning) {
          setTimeout(() => { if (request === sequence) void load(false, false); }, 950);
        }
      }
    } catch (error) {
      if (typeof setDirect === 'boolean') showToast('直传状态更新失败，请刷新核对：' + error.message);
      if (request !== sequence) return;
      clear();
      status.textContent = error.message;
      if (!share.checked) showToast('未能关闭共享，请刷新联机状态：' + error.message);
    }
  }

  function comparison() {
    return current?.diff && { sessionId, peer: current.peer, revision: current.revision,
      otherRevision: current.otherRevision, key: current.target };
  }
  function setBusy(value) {
    busy = value;
    fill.disabled = value || !current?.diff || !!current.diff.blocked;
    fill.textContent = value ? '正在核对文件…' : '一键补齐缺失模组';
  }
  fill.addEventListener('click', async () => {
    const body = comparison();
    if (!body || busy || fill.disabled) return;
    setBusy(true);
    try {
      const plan = await api(endpoint + '/prepare', body);
      if (JSON.stringify(body) !== JSON.stringify(comparison())) return showToast('环境已变化，请重新核对');
      if (document.getElementById('modalback').classList.contains('open')) return showToast('关闭当前对话框后再试');
      const skipped = plan.skipped.length ? '\n未匹配或存在冲突，跳过：' + plan.skipped.join('、') : '';
      const total = plan.files.reduce((sum, f) => sum + f.size, 0);
      const notes = plan.notes?.length ? '\n' + plan.notes.join('\n') : '';
      const directCount = plan.files.filter(f => f.direct).length;
      const notice = directCount ? '\n其中 ' + directCount + ' 个模组来自房主直传，未在双平台查到。文件校验仅确认与房主一致，请仅接收可信房主的模组。' : '';
      const summary = '目标：' + plan.target + '\n优先查找 Modrinth，其次 CurseForge。只添加相同文件，不覆盖已有模组。' + notice + '\n\n'
        + plan.files.map(f => f.direct ? f.name + ' · 房主直传 · SHA-512 ' + f.digest.slice(0, 16) + '…'
          : f.name + ' · ' + f.source + ' / ' + f.project).join('\n') + skipped + notes;
      if (!plan.files.length) showConfirm('没有可自动补齐的文件', summary, '知道了', null, '关闭');
      else showConfirm('补齐 ' + plan.files.length + ' 个模组 · ' + (total / 1048576).toFixed(1) + ' MB', summary, directCount ? '接受直传并补齐' : '确认补齐', async () => {
        if (busy || JSON.stringify(body) !== JSON.stringify(comparison())) return showToast('环境已变化，请重新核对');
        setBusy(true);
        try {
          await api(endpoint + '/install', { ...body, token: plan.token, confirmed: true, acceptDirect: directCount > 0 });
          showTask();
        } catch (error) { showToast(error.message); }
        finally { setBusy(false); }
      }, '取消');
      const text = document.getElementById('modalText');
      const content = document.createElement('div');
      content.className = 'env-confirm';
      content.textContent = summary;
      text.replaceChildren(content);
    } catch (error) { showToast('核对模组失败：' + error.message); }
    finally { setBusy(false); }
  });

  direct.addEventListener('change', () => {
    if (!host || !share.checked || !current?.local) return;
    direct.disabled = true;
    void load(false, false, direct.checked);
  });
  share.addEventListener('change', () => {
    try { localStorage.setItem('pel.online.shareEnvironment', share.checked ? 'on' : 'off'); } catch { }
    expand(share.checked);
    clear();
    void load();
  });
  target.addEventListener('change', () => switchSelection());
  member.addEventListener('change', () => switchSelection({ keepDirect: true }));
  refresh.addEventListener('click', () => { expand(true); switchSelection({ refreshScan: true }); });

  return snapshot => {
    const next = snapshot?.running && snapshot.sessionId || '';
    if (sessionId !== next) {
      sessionId = next;
      expand(share.checked);
      clear();
      choices(target, [['', '自动识别 · 优先运行中']], '');
    }
    host = snapshot?.role === 'host';
    const peers = (snapshot?.members || snapshot?.players || []).filter(p => host && !p.isSelf && p.transferId)
      .map(p => [p.transferId, (p.hostname || '好友') + ' · ' + p.tableNumber]);
    get('PeerField').hidden = !host || !peers.length;
    const previous = member.value;
    choices(member, peers, peers[0]?.[0] || '');
    if (previous !== member.value) clear();
    void load();
  };
}

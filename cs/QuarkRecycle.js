// Run only after PEL verified the downloaded package. Work inside the original
// share page: no exported cookies, file listing, name search or permanent delete.
((share, key, taskId, downloadFid, started, size, md5, expires, moduleName) => {
  const target = new URL(share);
  const original = location.href;
  const active = () => window === window.top && location.href === original && location.origin === target.origin &&
    location.pathname === target.pathname && /^#\/list\/share(?:[/?]|$)/.test(location.hash) &&
    Date.now() < expires;
  const id = value => typeof value === 'string' && /^[0-9a-f]{32}$/i.test(value);
  const module = moduleName != null;
  if (module && (typeof moduleName !== 'string' || !/^[^<>:"/\\|?*\x00-\x1f]+\.zip$/i.test(moduleName))) return false;
  const expected = module ? moduleName : 'PeacefulEcoLauncher.exe';
  const matchesName = name => typeof name === 'string' &&
    name.replace(/ ?\(\d+\)(?=\.(zip|exe)$)/i, '').toLowerCase() === expected.toLowerCase();
  if (!active() || !id(taskId) || !id(downloadFid) || !id(md5) || !Number.isSafeInteger(size) || size < 1 ||
      !Number.isSafeInteger(started) || !Number.isSafeInteger(expires) || key in window) return false;
  const controller = new AbortController();
  const cancel = () => controller.abort();
  const events = ['pagehide', 'hashchange', 'popstate', key];
  events.forEach(name => window.addEventListener(name, cancel, { once: true }));
  const timeout = setTimeout(cancel, Math.max(1, expires - Date.now()));
  const pending = () => active() && window[key] === 'waiting' && !controller.signal.aborted;
  const request = async (path, query, body) => {
    if (!pending()) throw Error();
    const url = new URL('https://drive-pc.quark.cn/1/clouddrive/' + path);
    url.search = new URLSearchParams({ pr: 'ucpro', fr: 'pc', uc_param_str: '', ...query });
    const res = await fetch(url, {
      credentials: 'include', redirect: 'error', cache: 'no-store', signal: controller.signal,
      ...(body ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {})
    });
    if (!res.ok) throw Error();
    const json = await res.json();
    if (json.status !== 200 || json.code !== 0) throw Error();
    return json.data;
  };
  window[key] = 'waiting';
  let sent = false;
  const run = async () => {
    const task = await request('task', { task_id: taskId, retry_index: 0 });
    const save = task?.save_as;
    if (task?.task_id !== taskId || task.task_type !== 17 || task.status !== 1 ||
        !Number.isSafeInteger(task.created_at) || !Number.isSafeInteger(task.finished_at) ||
        task.created_at < started - 2000 || task.created_at > started + 20000 ||
        task.finished_at < task.created_at || task.finished_at > started + 30000 ||
        save?.save_as_sum_num !== 1 || !Array.isArray(save.save_as_top_fids) ||
        save.save_as_top_fids.length !== 1 || !id(save.to_pdir_fid) ||
        typeof save.to_pdir_name !== 'string' || !/^来自[：:]?分享$/.test(save.to_pdir_name)) return 'skip-task';
    const fid = save.save_as_top_fids[0];
    if (fid !== downloadFid || fid === save.to_pdir_fid) return 'skip-fid';
    const file = await request('file/info', { fid, _fetch_full_path: 0 });
    // Reused files, folders, renamed or moved copies are not ours to remove.
    if (file?.fid !== fid || file.pdir_fid !== save.to_pdir_fid || file.dir !== false ||
        file.file !== true || file.size !== size || !id(file.md5) || file.md5.toLowerCase() !== md5 ||
        !matchesName(file.file_name) ||
        !Number.isSafeInteger(file.created_at) || file.created_at < task.created_at ||
        file.created_at > task.finished_at + 1000 ||
        (file.updated_at != null && (!Number.isSafeInteger(file.updated_at) ||
          file.updated_at < file.created_at || file.updated_at > task.finished_at + 1000)) || !pending()) return 'skip-file';
    sent = true;
    const result = await request('file/delete', {}, { action_type: 2, filelist: [fid], exclude_fids: [] });
    // An accepted request is not proof of completed deletion. Never retry it.
    if (!id(result?.task_id)) return 'submitted';
    if (result.task_id === taskId) return 'unknown';
    const receipt = await request('task', { task_id: result.task_id, retry_index: 0 });
    if (receipt?.task_id !== result.task_id) return 'unknown';
    return receipt.status === 1 ? 'done' : receipt.status === 0 ? 'submitted' : 'unknown';
  };
  run().catch(() => sent ? 'unknown' : 'skip').then(status => {
    clearTimeout(timeout);
    events.forEach(name => window.removeEventListener(name, cancel));
    if (window[key] === 'waiting') window[key] = status;
  });
  return true;
})

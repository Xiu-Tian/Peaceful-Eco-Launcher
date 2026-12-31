// One synchronous, bounded action per host call. Never leave timers or
// observers in a third-party document after the user cancels the update.
((share, loginOpened, folderOpened, selected, expectedBytes, prepare, moduleTarget) => {
  const target = new URL(share);
  if (window !== window.top || document.hidden || location.origin !== target.origin ||
      location.pathname !== target.pathname || !/^#\/list\/share(?:[/?]|$)/.test(location.hash)) return 'wait';
  // Only the host's pinned manifest can name a module. Never infer it from
  // the first ZIP or fall back to the launcher when the descriptor is invalid.
  const isModule = moduleTarget != null;
  const hasSize = Number.isSafeInteger(expectedBytes) && expectedBytes > 0;
  const fileName = isModule ? moduleTarget.fileName : 'PeacefulEcoLauncher.exe';
  const folderName = moduleTarget?.folderName ?? '';
  const validName = value => typeof value === 'string' && value === value.trim() &&
    !/[<>:"/\\|?*\u0000-\u001f]/.test(value) && value !== '.' && value !== '..';
  if (isModule && (!hasSize || !validName(fileName) || !/^.+\.zip$/i.test(fileName) ||
      !validName(folderName))) return 'manual';
  const visible = node => node.getClientRects().length && getComputedStyle(node).visibility === 'visible';
  const find = selector => [...document.querySelectorAll(selector)].filter(visible);
  const text = node => node.textContent.replace(/\s+/g, '').toLowerCase();
  if (find('[role=dialog], .ant-modal, .ant-spin-spinning, [aria-modal=true]').length) return 'prompt';
  const login = find('button').filter(node => text(node) === '登录账号');
  if (login.length) {
    if (loginOpened || login.length !== 1) return 'prompt';
    login[0].click();
    return 'login';
  }
  const rows = find('tr.ant-table-row');
  if (!rows.length) return 'wait';
  // Quark preselects the whole folder, and sometimes all children. Never
  // download a folder, guess between packages or change other selections.
  const items = rows.map(row => ({ row, name: row.querySelector('.filename-text') }))
    .filter(item => item.name && visible(item.name));
  const matches = label => items.filter(({ name }) =>
    (name.title || name.textContent).trim().toLowerCase() === label.toLowerCase());
  const files = matches(fileName);
  if (!files.length) {
    if (isModule && !folderName) return 'wait';
    const folders = isModule ? matches(folderName)
      : items.filter(({ name }) => text(name) === 'peacefulecolauncher');
    if (folders.length > 1) return 'manual';
    if (folderOpened || folders.length !== 1) return 'wait';
    folders[0].name.click();
    return 'folder';
  }
  if (files.length !== 1) return 'manual';
  // A rounded label is only a reason to pause, never proof of authenticity.
  // Allow decimal/binary units and rounding/truncation by one displayed step.
  if (hasSize) {
    const sizes = [...files[0].row.querySelectorAll('td')].filter(visible)
      .map(cell => /^(\d+(?:\.(\d+))?)\s*([KM])(?:i?B)?$/i.exec(cell.textContent.trim()))
      .filter(Boolean);
    // A folder can also end in ".zip"; do not download an entire directory.
    if (isModule && (sizes.length !== 1 || Number(sizes[0][1]) <= 0)) return 'manual';
    if (sizes.length === 1) {
      const [, value, decimals = '', unit] = sizes[0];
      const power = unit.toUpperCase() === 'M' ? 2 : 1;
      const tolerance = 10 ** -decimals.length;
      if (Number(value) > 0 && [1000, 1024].every(base =>
          Math.abs(expectedBytes / base ** power - Number(value)) > tolerance + 1e-8))
        return 'size-mismatch';
    }
  }
  const checkbox = 'input[type=checkbox]';
  const box = files[0].row.querySelector(checkbox);
  if (!box || box.disabled || box.indeterminate) return 'manual';
  if (rows.some(row => row !== files[0].row &&
      (row.querySelector(checkbox + ':checked') || row.classList.contains('ant-table-row-selected')))) return 'manual';
  if (!box.checked) {
    if (selected) return 'wait';
    box.click();
    return 'select';
  }
  const buttons = find('.share-btns .share-download').filter(node => text(node) === '下载');
  if (buttons.length !== 1 || buttons[0].matches('[disabled], [aria-disabled=true], .disabled')) return 'wait';
  if (prepare) return 'prepare';
  buttons[0].click();
  return 'download';
})

import { readFileSync } from 'node:fs';
import path from 'node:path';

// The product version comes from assets/version.txt; the matching README section
// feeds the embedded announcement and the update manifest from the same source.
export function loadReleaseMetadata(root, { betaUpdateBridge = false } = {}) {
  const read = name => readFileSync(path.join(root, name), 'utf8');
  const productVersion = betaUpdateBridge ? '1.1.3 Beta' : read('assets/version.txt').trim();
  const match = /^(\d+)\.(\d+)\.(\d+)(?:[ -]?([0-9A-Za-z.-]+))?$/.exec(productVersion);
  if (!match || match.slice(1, 4).some(part => Number(part) > 65535)) {
    throw new Error('assets/version.txt 必须是语义版本，例如 1.2.3 或 1.2.3 Beta');
  }

  const baseVersion = match.slice(1, 4).join('.');
  const suffix = match[4] || '';
  const fix = /fix(\d*)$/i.exec(suffix);
  const revision = fix ? Number(fix[1] || 1) : 0;
  if (!Number.isInteger(revision) || revision > 65535) throw new Error('Windows 文件版本修订号超出范围');

  const npmVersion = baseVersion + (suffix ? '-' + suffix.toLowerCase() : '');
  if (!betaUpdateBridge) {
    const pkg = JSON.parse(read('package.json'));
    const lock = JSON.parse(read('package-lock.json'));
    if (pkg.version !== npmVersion || lock.version !== npmVersion || lock.packages?.['']?.version !== npmVersion) {
      throw new Error(`package.json 和 package-lock.json 的根版本必须与 assets/version.txt 一致（${npmVersion}）`);
    }
  }

  const notesHeading = `## ${productVersion} 更新`;
  let releaseNotes;
  if (betaUpdateBridge) {
    releaseNotes = '- 修复 1.1.3 Beta 下载更新包后卡在 99%，无法自动校验、安装并重启的问题。';
  } else {
    const lines = read('README.md').split(/\r?\n/);
    const start = lines.indexOf(notesHeading);
    const end = lines.findIndex((line, i) => i > start && line.startsWith('## '));
    releaseNotes = start < 0 ? '' : lines.slice(start + 1, end < 0 ? undefined : end).join('\n').trim();
  }
  const announcementItems = releaseNotes.split('\n')
    .map(line => /^\s*[-*]\s+(.+)$/.exec(line)?.[1].replace(/\*\*(.+?)\*\*/g, '$1'))
    .filter(Boolean);
  if (!announcementItems.length) throw new Error('README.md 缺少当前版本的公告条目：' + notesHeading);

  return {
    productVersion,
    numericVersion: `${baseVersion}.${revision}`,
    revision,
    releaseNotes,
    announcementItems,
    // Keep the historical tag used by the published 1.0.5 release.
    releaseTag: productVersion === '1.0.5 Beta' ? 'v1.0.5-Bate' : 'v' + productVersion.replace(/\s+/g, '-'),
    prerelease: /alpha|beta/i.test(suffix),
  };
}

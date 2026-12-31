import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, rmdirSync, unlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { loadReleaseMetadata } from './release-metadata.mjs';

const root = path.resolve(import.meta.dirname, '..');
const read = name => readFileSync(path.join(root, name), 'utf8');
const current = loadReleaseMetadata(root);
assert.ok(read('README.md').includes(`**当前版本：${current.productVersion}**`), 'README version is stale');
assert.ok(read('CHANGELOG.md').split(/\r?\n/).find(line => line.startsWith('## '))
  ?.startsWith(`## ${current.productVersion}`), 'CHANGELOG does not start with the current version');

const scratch = mkdtempSync(path.join(os.tmpdir(), 'pel-release-metadata-'));
const files = new Set();
function write(name, value) {
  const file = path.join(scratch, name);
  writeFileSync(file, value, 'utf8');
  files.add(file);
}
function fixture(product, npmVersion, lockVersion = npmVersion) {
  write('assets/version.txt', product + '\n');
  write('package.json', JSON.stringify({ version: npmVersion }));
  write('package-lock.json', JSON.stringify({ version: lockVersion, packages: { '': { version: lockVersion } } }));
  write('README.md', `# PEL\r\n\r\n## ${product} 更新\r\n\r\n- **修复：** 示例。\r\n## 旧版本\r\n- 不嵌入。\r\n`);
  return loadReleaseMetadata(scratch);
}
try {
  mkdirSync(path.join(scratch, 'assets'));
  const beta = fixture('1.1.8 Beta', '1.1.8-beta');
  assert.equal(beta.numericVersion, '1.1.8.0');
  assert.equal(beta.releaseTag, 'v1.1.8-Beta');
  assert.equal(beta.prerelease, true);
  assert.equal(beta.releaseNotes, '- **修复：** 示例。');
  assert.deepEqual(beta.announcementItems, ['修复： 示例。']);
  assert.equal(fixture('1.1.7 BetaFix3', '1.1.7-betafix3').numericVersion, '1.1.7.3');
  assert.equal(fixture('1.0.5 Beta', '1.0.5-beta').releaseTag, 'v1.0.5-Bate');
  assert.equal(fixture('1.1.8', '1.1.8').prerelease, false);
  write('README.md', '# PEL\n');
  assert.throws(() => loadReleaseMetadata(scratch), /缺少当前版本的公告/);
  assert.throws(() => fixture('1.1.8 Beta', '1.1.8-beta', '1.1.7-betafix3'), /根版本必须/);
  const bridge = loadReleaseMetadata(scratch, { betaUpdateBridge: true });
  assert.equal(bridge.productVersion, '1.1.3 Beta');
  assert.match(bridge.releaseNotes, /99%/);
} finally {
  for (const file of files) unlinkSync(file);
  rmdirSync(path.join(scratch, 'assets'));
  rmdirSync(scratch);
}
console.log('PASS: release source, README and CHANGELOG versions match; Beta, BetaFix and update bridge metadata remain compatible');

if (process.argv.includes('--built')) {
  const manifest = JSON.parse(read('assets/update-manifest.json'));
  const release = manifest.releases[0];
  const asset = release.assets.find(item => item.name === 'PeacefulEcoLauncher.exe');
  const exe = readFileSync(path.join(root, 'build', asset.name));
  assert.equal(release.name, 'PeacefulEcoLauncher ' + current.productVersion);
  assert.equal(release.tag_name, current.releaseTag);
  assert.equal(release.prerelease, current.prerelease);
  assert.equal(release.body, current.releaseNotes);
  assert.ok(asset.browser_download_url.endsWith(`/releases/download/${current.releaseTag}/${asset.name}`));
  assert.equal(asset.size, exe.length);
  assert.equal(asset.digest, 'sha256:' + createHash('sha256').update(exe).digest('hex'));
  assert.equal(read('build/.compile/release-notes.txt'), current.announcementItems.join('\n') + '\n');
  const html = read('build/web/index.html');
  for (const mode of ['light', 'dark']) {
    const button = html.match(new RegExp('<button\\b[^>]*data-theme-option="liquid-' + mode + '"[^>]*>'))?.[0];
    assert.ok(button && !/theme-locked|\bdisabled\b/.test(button), '发布包的 Liquid Glass ' + mode + ' 主题应可免费选择');
  }
  assert.doesNotMatch(html, /themeAccessForm|theme-lock-icon|访问码解锁/, '发布包不应包含主题访问码界面');
  assert.doesNotMatch(read('build/web/app.js'), /\/win\/theme\/unlock|__pelLiquidThemeUnlocked/, '主题选择不应依赖解锁状态');
  assert.ok(html.includes(`id="launcherReleaseTitle">${current.productVersion} · 更新公告</h4>`));
  console.log('PASS: packaged announcement, update manifest and executable size/SHA-256 match');
}

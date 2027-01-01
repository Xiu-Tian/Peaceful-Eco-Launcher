// 打包成 PCL2 那种小 exe：C# + .NET Framework 4.8 + WebView2
// 固定主产物：build/PeacefulEcoLauncher.exe。若目录里已有版本名副本，也同步它，避免误启动旧文件。
import { createHash, randomUUID } from 'node:crypto';
import { gzipSync } from 'node:zlib';
import { readFileSync, writeFileSync } from 'node:fs';
import { mkdir, rm, readdir, stat, copyFile, cp, rename } from 'node:fs/promises';
import { taskIcon, compactStylesheet } from './compact-assets.mjs';
import { checkWorkspace, checkPublic, checkPath } from './build-paths.mjs';
import { existsSync, constants } from 'node:fs';
import os from 'node:os';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import path from 'node:path';
import { signingModulus, verifyManifest, releaseIdentity, verifyCandidate } from './check-release-defender.mjs';
import { loadReleaseMetadata } from './release-metadata.mjs';
import { verifyBuildTools, systemTools } from './build-toolchain.mjs';

const exec = promisify(execFile);
const run = (file, args, options) => exec(file, args, { cwd: ROOT, windowsHide: true, ...options });
const ROOT = path.resolve(import.meta.dirname, '..');
const quarkLab = process.argv.includes('--quark-lab');
const BUILD = path.resolve(ROOT, quarkLab ? 'build/quark-lab' : process.env.PEL_BUILD_WORK_DIR || 'build');
const betaUpdateBridge = process.argv.includes('--beta-update-bridge');
if (quarkLab && betaUpdateBridge) throw Error('同版实验不能与旧版过渡构建混用');
const OUT_DIR = quarkLab ? BUILD : betaUpdateBridge ? path.join(BUILD, 'beta-update-bridge')
  : process.env.PEL_BUILD_OUT_DIR ? path.resolve(ROOT, process.env.PEL_BUILD_OUT_DIR) : BUILD;
// Stage the release EXE in the user's neutral temp directory, then rename it
// into the output folder. A plain copy into a sandbox-/installer-labeled build
// directory can inherit a Low/Medium mandatory integrity label and cap an
// elevated token, breaking WebView2. Rename stays on-volume and preserves the
// neutral staging file's security label (or lack of one).
const RELEASE_STAGE_DIR = path.resolve(process.env.PEL_BUILD_STAGE_DIR || os.tmpdir());
const CSC = path.join(ROOT, 'vendor', 'roslyn', 'tasks', 'net472', 'csc.exe');
const WV = path.join(ROOT, 'vendor', 'webview2');
const FW = 'C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319';

const CORE = path.join(WV, 'lib', 'net462', 'Microsoft.Web.WebView2.Core.dll');
const WINFORMS = path.join(WV, 'lib', 'net462', 'Microsoft.Web.WebView2.WinForms.dll');
const LOADER_X86 = path.join(WV, 'runtimes', 'win-x86', 'native', 'WebView2Loader.dll');
const TCC = path.join(ROOT, 'vendor', 'tcc', 'tcc', 'tcc.exe');
const LOADER = path.join(WV, 'runtimes', 'win-x64', 'native', 'WebView2Loader.dll');
const {
  productVersion: PRODUCT_VERSION, numericVersion, revision, releaseTag, prerelease, releaseNotes, announcementItems,
} = loadReleaseMetadata(ROOT, { betaUpdateBridge });
const escapeHtml = (text) => text.replace(/[&<>]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' })[c]);

function volumeRoot(filePath) {
  return path.parse(path.resolve(filePath)).root.toLowerCase();
}

async function assertNoMandatoryIntegrityLabel(filePath) {
  if (process.platform !== 'win32') return;
  const icacls = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'icacls.exe');
  const result = await run(icacls, [filePath], { timeout: 15000, maxBuffer: 1024 * 1024 });
  if (/Mandatory Label\\/i.test(result.stdout + result.stderr)) {
    throw new Error(`发布文件仍带 Windows Mandatory Integrity Label，拒绝输出：${filePath}`);
  }
}

async function publishNeutralExecutable(source, destination) {
  await mkdir(RELEASE_STAGE_DIR, { recursive: true });
  if (process.platform === 'win32' && volumeRoot(RELEASE_STAGE_DIR) !== volumeRoot(destination)) {
    throw new Error(`安全发布要求暂存目录与输出目录在同一磁盘，当前暂存目录：${RELEASE_STAGE_DIR}；输出目录：${path.dirname(destination)}。可设置 PEL_BUILD_STAGE_DIR 到输出磁盘上的无完整性标签目录。`);
  }

  const unique = randomUUID();
  const staged = path.join(RELEASE_STAGE_DIR, `pel-release-${unique}.exe`);
  const previous = path.join(RELEASE_STAGE_DIR, `pel-previous-${unique}.exe`);
  const expected = createHash('sha256').update(readFileSync(source)).digest('hex');
  const verifyCopy = file => {
    if (createHash('sha256').update(readFileSync(file)).digest('hex') !== expected)
      throw Error('发布文件与编译产物不一致。');
  };
  let stagedOwned = false, installed = false, previousMoved = false;
  try {
    // Copy to a neutral temp directory first. Directly overwriting a stale EXE
    // can retain its old Medium label; a same-volume rename installs the fresh,
    // unlabelled file without inheriting the build folder's SACL.
    await copyFile(source, staged, constants.COPYFILE_EXCL);
    stagedOwned = true;
    verifyCopy(staged);
    await assertNoMandatoryIntegrityLabel(staged);
    if (existsSync(destination)) {
      await rename(destination, previous);
      previousMoved = true;
    }
    await rename(staged, destination);
    stagedOwned = false;
    installed = true;
    verifyCopy(destination);
    await assertNoMandatoryIntegrityLabel(destination);
    if (previousMoved) {
      await rm(previous, { force: true });
      previousMoved = false;
    }
  } catch (error) {
    try {
      if (installed && existsSync(destination)) await rm(destination, { force: true });
      if (previousMoved && existsSync(previous)) await rename(previous, destination);
    } catch (restoreError) {
      throw new Error(`${error.message}; 恢复旧产物失败，请检查 ${previous}：${restoreError.message}`);
    }
    throw error;
  } finally {
    if (stagedOwned && existsSync(staged)) await rm(staged, { force: true });
  }
}

const needed = [
  ['Roslyn 编译器', CSC],
  ['WebView2 Core', CORE],
  ['WebView2 WinForms', WINFORMS],
  ['WebView2Loader', LOADER],
  ['WebView2Loader x86', LOADER_X86],
  ['原生 C 编译器（scripts/get-tcc.mjs）', TCC],
  ['普通权限重启脚本', path.join(ROOT, 'scripts', 'Run-Launcher-Normal.cmd')],
];
for (const [label, p] of needed) {
  if (!existsSync(p)) {
    console.error(`缺少 ${label}: ${p}`);
    console.error('先运行 npm run setup:vendor 获取锁定版本的编译工具。');
    process.exit(1);
  }
}

const updateManifestPath = path.resolve(ROOT, process.env.PEL_BUILD_MANIFEST_PATH || 'assets/update-manifest.json');
checkWorkspace(ROOT, BUILD, OUT_DIR, updateManifestPath);
for (const file of ['native/bootstrap.c', 'native/updater.c', 'native/updater.manifest',
  'scripts/embed-bootstrap.ps1', 'scripts/embed-manifest.ps1', 'scripts/set-version-info.ps1',
  'scripts/Repair-Launcher.cmd', 'scripts/Run-Launcher-Normal.cmd']) checkPath(path.join(ROOT, file));
verifyBuildTools();

console.log('构建工具校验通过：Roslyn、WebView2、TinyCC');
if (!process.env.PEL_BUILD_USE_EXISTING_UI_BUNDLE) await import('./build-glass-controls.mjs');
console.log('\n-> 1/4 打包前端 (web.zip)');
// The output directory also holds user data (.minecraft, PEL and legacy Launcher).
// Only clean generated web assets; never remove the entire output directory.
await mkdir(BUILD, { recursive: true });
const WEB = path.join(BUILD, 'web');
const ZIP = path.join(BUILD, 'web.zip');
await rm(WEB, { recursive: true, force: true });
const publicDir = path.join(ROOT, 'public');
const entryHtml = readFileSync(path.join(publicDir, 'index.html'), 'utf8');
// The old React glass controls are still available for development. Only ship
// them if the page actually includes them; keep all third-party notices.
const legacyControls = new Set(['glass-controls.bundle.js', 'glass-controls.bundle.css', 'glass-controls.css']);
// Full skins are already embedded in the managed host. The UI uses the
// separate face thumbnails; the current guide no longer uses the old join shot.
const unusedWebAssets = new Set(['steve.png', 'alex.png', 'online-guide-join.png']
  .filter(name => !entryHtml.includes('assets/' + name))
  .map(name => path.join('assets', name)));
await cp(publicDir, WEB, {
  recursive: true,
  filter: source => {
    checkPublic(source);
    const relative = path.relative(publicDir, source);
    // Don't embed a stale copy from the previous, bundled-audio build.
    if (unusedWebAssets.has(relative) || relative === path.join('assets', 'landlord-classic-v1.json')) return false;
    return !legacyControls.has(relative) || entryHtml.includes('glass-controls.');
  },
});

for (const name of await readdir(WEB)) {
  if (!name.endsWith('.css')) continue;
  const file = path.join(WEB, name);
  const css = await compactStylesheet(readFileSync(file, 'utf8'), name);
  writeFileSync(file, css, 'utf8');
}

// 给 CSS/JS 加版本号，避免 WebView2 缓存旧的样式（字体改了就看不出来）
const stamp = Date.now().toString(36);
const htmlPath = path.join(WEB, 'index.html');
let html = entryHtml;
if (quarkLab) html = html.replace('id="launcherUpdateCheck"', 'id="launcherUpdateCheck" data-quark-lab="1"')
  .replace('</svg>检查更新', '</svg>同版实验');
html = html.replace(/(<h4 id="launcherReleaseTitle">).*?(<\/h4>)/, (_, open, close) =>
  open + escapeHtml(PRODUCT_VERSION) + ' · 更新公告' + close)
  .replace(/(<ul id="launcherNotes">)[\s\S]*?(<\/ul>)/, (_, open, close) =>
    open + announcementItems.map((item) => '<li>' + escapeHtml(item) + '</li>').join('') + close);
html = html.replace('href="app.css"', 'href="app.css?v=' + stamp + '"')
  .replace('href="account.css"', 'href="account.css?v=' + stamp + '"')
  .replace('href="resource.css"', 'href="resource.css?v=' + stamp + '"')
  .replace('href="java.css"', 'href="java.css?v=' + stamp + '"')
  .replace('href="browser.css"', 'href="browser.css?v=' + stamp + '"')
  .replace('href="material-theme.css"', 'href="material-theme.css?v=' + stamp + '"')
  .replace('href="glass-controls.bundle.css"', 'href="glass-controls.bundle.css?v=' + stamp + '"')
  .replace('href="glass-controls.css"', 'href="glass-controls.css?v=' + stamp + '"')
  .replace('href="night-theme.css"', 'href="night-theme.css?v=' + stamp + '"')
  .replace('href="classic-theme.css"', 'href="classic-theme.css?v=' + stamp + '"')
  .replace('src="glass-controls.bundle.js"', 'src="glass-controls.bundle.js?v=' + stamp + '"')
  .replace('href="buttons.css"', 'href="buttons.css?v=' + stamp + '"')
  .replace('href="onboarding.css"', 'href="onboarding.css?v=' + stamp + '"')
  .replace('href="ui-polish.css"', 'href="ui-polish.css?v=' + stamp + '"')
  .replace('href="crystal-glass.css"', 'href="crystal-glass.css?v=' + stamp + '"')
  .replace('href="landlord.css"', 'href="landlord.css?v=' + stamp + '"')
  .replace('src="maps.js"', 'src="maps.js?v=' + stamp + '"')
  .replace('src="gapless-player.js"', 'src="gapless-player.js?v=' + stamp + '"')
  .replace('src="skins.js"', 'src="skins.js?v=' + stamp + '"')
  .replace('src="space-guard-early.js"', 'src="space-guard-early.js?v=' + stamp + '"')
  .replace('src="island-optics.bundle.js"', 'src="island-optics.bundle.js?v=' + stamp + '"')
  .replace('src="app.js"', 'src="app.js?v=' + stamp + '"');
// Start fetching the module graph while parsing the static page. Match
// stamped import URLs exactly so Chromium can reuse the compiled modules.
const preload = [
  'app.js', 'i18n.js', 'messages.js', 'loader-manager.js', 'browser.js',
  'online-invite.js', 'online-environment.js', 'online-relays.js', 'landlord.js', 'landlord-audio.js',
].map(name =>
  '<link rel="modulepreload" href="' + name + '?v=' + stamp + '" />').join('\n    ');
html = html.replace('<title>Peaceful Eco Launcher</title>', match => match + '\n    ' + preload);
writeFileSync(htmlPath, html, 'utf8');
const appJsPath = path.join(WEB, 'app.js');
writeFileSync(appJsPath, readFileSync(appJsPath, 'utf8')
  .replace("from './i18n.js'", "from './i18n.js?v=" + stamp + "'")
  .replace("from './browser.js'", "from './browser.js?v=" + stamp + "'")
  .replace("from './loader-manager.js'", "from './loader-manager.js?v=" + stamp + "'")
  .replace("from './landlord.js'", "from './landlord.js?v=" + stamp + "'")
  .replace("from './online-relays.js'", "from './online-relays.js?v=" + stamp + "'")
  .replace("from './online-environment.js'", "from './online-environment.js?v=" + stamp + "'")
  .replace("from './online-invite.js'", "from './online-invite.js?v=" + stamp + "'"), 'utf8');

const landlordPath = path.join(WEB, 'landlord.js');
writeFileSync(landlordPath, readFileSync(landlordPath, 'utf8')
  .replace("from './landlord-audio.js'", "from './landlord-audio.js?v=" + stamp + "'"), 'utf8');

const i18nPath = path.join(WEB, 'i18n.js');
writeFileSync(i18nPath, readFileSync(i18nPath, 'utf8')
  .replace("import('./traditional.bundle.js')", "import('./traditional.bundle.js?v=" + stamp + "')")
  .replace("from './messages.js'", "from './messages.js?v=" + stamp + "'"), 'utf8');

await run(systemTools.tar, ['-a', '-c', '-f', ZIP, '-C', WEB, '.'], { timeout: 60000 });
console.log('   ', ((await stat(ZIP)).size / 1024).toFixed(0), 'KB');

console.log('-> 2/4 编译 C#');
const sources = [path.join(ROOT, 'BugReporter.cs'), ...(await readdir(path.join(ROOT, 'cs')))
  .filter((f) => f.endsWith('.cs'))
  .map((f) => path.join(ROOT, 'cs', f))];
for (const source of sources) checkPath(source);
const generatedAssemblyInfo = path.join(BUILD, '.compile', 'BuildInfo.cs');
await mkdir(path.dirname(generatedAssemblyInfo), { recursive: true });
writeFileSync(generatedAssemblyInfo,
  `using System.Reflection;\n[assembly: AssemblyVersion("${numericVersion}")]\n[assembly: AssemblyFileVersion("${numericVersion}")]\n[assembly: AssemblyInformationalVersion("${PRODUCT_VERSION}")]\n`,
  'utf8');
writeFileSync(generatedAssemblyInfo,
  'namespace Pel { internal static class ReleaseTrust { internal const string Modulus = "' + signingModulus + '"; } }\n',
  { flag: 'a', encoding: 'utf8' });
sources.push(generatedAssemblyInfo);
if (quarkLab) {
  const manifest = verifyManifest(readFileSync(path.join(ROOT, 'assets', 'update-manifest.json')));
  const release = manifest.releases.find(item => item.tag_name === releaseTag && !item.draft);
  const { digest, size } = release?.assets.find(item => item.name === 'PeacefulEcoLauncher.exe') ?? {};
  if (!/^sha256:[0-9a-f]{64}$/.test(digest)) throw Error('缺少当前版本的可信发布摘要，不能构建同版实验');
  if (!Number.isSafeInteger(size) || size <= 0 || size > 256 * 1024 * 1024) throw Error('同版实验缺少有效发布包大小');
  const labInfo = path.join(BUILD, '.compile', 'QuarkLab.cs');
  writeFileSync(labInfo, `namespace Pel { internal static class QuarkLab { internal const string Sha256 = "${digest.slice(7)}"; internal const long Size = ${size}; } }\n`);
  sources.push(labInfo);
}

// 清理旧版自动生成的源文件。新构建只打包单个值，不携带注释或其他行。
await rm(path.join(BUILD, '.compile', 'CurseForgeKey.g.cs'), { force: true });
const refs = [
  'mscorlib.dll',
  'System.dll',
  'System.Core.dll',
  'System.Data.dll',
  'System.Windows.Forms.dll',
  'System.Drawing.dll',
  'System.Management.dll',
  'System.Net.Http.dll',
  'System.Xml.dll',
  'System.Web.Extensions.dll',
  'System.Security.dll',
  'System.IO.Compression.dll',
  'System.IO.Compression.FileSystem.dll',
].map((d) => `/r:${path.join(FW, d)}`);
refs.push(`/r:${CORE}`, `/r:${WINFORMS}`);

const outputName = 'PeacefulEcoLauncher.exe';
if (path.basename(outputName) !== outputName || !outputName.endsWith('.exe')) throw new Error('输出名称必须为 exe 文件名');
// The compiler may also inherit Low from the workspace. Compile in a private
// staging directory, then let the build host replace the Medium release EXE.
const compileDir = path.join(BUILD, '.compile');
await mkdir(compileDir, { recursive: true });
await run('javac', ['--release','8','-encoding','UTF-8','-d',compileDir,path.join(ROOT,'assets','helper','PELOptiFineInstall.java')], {timeout:60000});
const managedIcon = path.join(compileDir, 'task.ico');
checkPath(managedIcon);
writeFileSync(managedIcon, taskIcon(readFileSync(path.join(ROOT, 'assets', 'app.ico'))));
// Keep the verified SDK separate from the web root. Zip entries preserve the
// original lengths so the host can read just the required files on demand.
const webViewSdk = path.join(compileDir, 'webview2.zip');
const sdkEntries = [CORE, WINFORMS, LOADER, LOADER_X86].map(file =>
  path.relative(WV, file).split(path.sep).join('/'));
await run(systemTools.tar, ['-a', '-c', '-f', webViewSdk, '-C', WV, ...sdkEntries], { timeout: 60000 });
const manifestPath = path.join(compileDir, 'app.manifest');
writeFileSync(manifestPath, readFileSync(path.join(ROOT, 'assets', 'app.manifest'), 'utf8')
  .replace(/(<assemblyIdentity\s+version=")[^"]+(")/, (_, before, after) => before + numericVersion + after), 'utf8');
const releaseNotesPath = path.join(compileDir, 'release-notes.txt');
writeFileSync(releaseNotesPath, announcementItems.join('\n') + '\n', 'utf8');
// Pin the already-published ZIP and its digests independently of the launcher release.
const moduleManifestPath = path.join(ROOT, 'assets', 'multiplayer-module-manifest.json');
const moduleRelease = JSON.parse(readFileSync(moduleManifestPath, 'utf8'));
const versionPattern = /^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$/;
if (moduleRelease.schemaVersion !== 1 || !versionPattern.test(moduleRelease.moduleVersion)
    || !versionPattern.test(moduleRelease.easyTierVersion)
    || typeof moduleRelease.cacheRevision !== 'string' || !/^[A-Za-z0-9.-]+$/.test(moduleRelease.cacheRevision)
    || !Number.isSafeInteger(moduleRelease.size) || moduleRelease.size <= 0
    || !/^[a-f0-9]{40}$/i.test(moduleRelease.sha1) || !/^[a-f0-9]{64}$/i.test(moduleRelease.sha256)
    || !/^https:\/\/pan\.quark\.cn\/s\/[A-Za-z0-9]+$/.test(moduleRelease.quarkShareUrl)
    || !Number.isSafeInteger(moduleRelease.quarkArchive?.size) || moduleRelease.quarkArchive.size <= 0
    || !/^[a-f0-9]{64}$/i.test(moduleRelease.quarkArchive.sha256)
    || typeof moduleRelease.quarkArchive.wrapped !== 'boolean'
    || moduleRelease.assetName !== `MinecraftEasyRelay-${moduleRelease.moduleVersion}-win-x64.zip`
    || !/^https:\/\/github\.com\/Xiu-Tian\/Peaceful-Eco-Launcher\/releases\/download\/[A-Za-z0-9._-]+\/[^/]+$/.test(moduleRelease.downloadUrl)
    || !moduleRelease.downloadUrl.endsWith('/' + moduleRelease.assetName))
  throw new Error('联机模块发布清单无效');
const moduleBuildInfo = path.join(compileDir, 'MultiplayerModuleBuildInfo.cs');
writeFileSync(moduleBuildInfo, [
  'namespace Pel { internal static class MultiplayerModuleBuildInfo {',
  ...['moduleVersion', 'cacheRevision', 'easyTierVersion', 'quarkShareUrl'].map(key => `internal const string ${key} = ${JSON.stringify(moduleRelease[key])};`),
  '}}',
].join('\n'), 'utf8');
sources.push(moduleBuildInfo);
console.log('   联机模块夸克分享地址：', moduleRelease.quarkShareUrl);
const compiledExePath = path.join(compileDir, outputName);
const args = [
  '/nologo',
  ...(quarkLab ? ['/define:PEL_QUARK_LAB'] : []),
  '/target:winexe',
  '/platform:anycpu',
  '/langversion:latest',
  '/optimize+',
  '/deterministic',
  '/utf8output',
  `/out:${compiledExePath}`,
  `/win32icon:${managedIcon}`,
  `/win32manifest:${manifestPath}`,
  `/resource:${path.join(ROOT, 'assets', 'app.ico')},app.ico`,
  `/resource:${ZIP},web.zip`,
  `/resource:${path.join(ROOT, 'cs', 'BrowserFlash.js')},BrowserFlash.js`,
  `/resource:${path.join(ROOT, 'cs', 'QuarkUpdateStep.js')},QuarkUpdateStep.js`,
  `/resource:${path.join(ROOT, 'cs', 'QuarkRecycle.js')},QuarkRecycle.js`,
  `/resource:${releaseNotesPath},release-notes.txt`,
  `/resource:${path.join(ROOT, 'assets', 'resource-zh.tsv')},resource-zh.tsv`,
  `/resource:${path.join(ROOT, 'assets', 'java-notes-zh.json')},java-notes-zh.json`,
  `/resource:${path.join(ROOT, 'scripts', 'mc-relay.ps1')},mc-relay.ps1`,
  `/resource:${moduleManifestPath},multiplayer-module-manifest.json`,
  `/resource:${path.join(ROOT, 'assets', 'app.config')},launcher.config`,
  `/resource:${webViewSdk},webview2.zip`,
  // 启动器安装功能层需要：OptiFine 安装助手 + 离线默认皮肤
  `/resource:${path.join(compileDir, 'PELOptiFineInstall.class')},PELOptiFineInstall.class`,
  `/resource:${path.join(ROOT, 'assets', 'steve.png')},steve.png`,
  `/resource:${path.join(ROOT, 'assets', 'alex.png')},alex.png`,
  ...refs,
  ...sources,
];

// 仅限本地构建输入。压缩不是加密；不要把密钥写进命令行、日志或前端。
const keySource = path.join(ROOT, 'assets', 'curseforge-key.txt');
const keyResource = path.join(compileDir, 'curseforge-' + randomUUID() + '.gz');
let keyWritten = false;
const defaultKey = existsSync(keySource) ? readFileSync(keySource, 'utf8')
  .split(/\r?\n/).map(line => line.trim()).find(line => line && !line.startsWith('#')) : undefined;
if (existsSync(keySource) && (!defaultKey || defaultKey.length < 20 || defaultKey.length > 512 || /\p{Cc}/u.test(defaultKey))) {
  throw new Error('本地 CurseForge 密钥文件为空或格式无效，已停止打包。');
}
console.log('   CurseForge：' + (defaultKey ? '使用内置密钥' : '未配置内置密钥'));
let output = '';
try {
  if (defaultKey) {
    writeFileSync(keyResource, gzipSync(defaultKey), { flag: 'wx', mode: 0o600 });
    keyWritten = true;
    args.push(`/resource:${keyResource},curseforge-default.gz,private`);
  }
  const r = await run(CSC, args, { timeout: 300000, maxBuffer: 64 * 1024 * 1024 });
  output = (r.stdout + r.stderr).trim();
} catch (e) {
  output = ((e.stdout ?? '') + (e.stderr ?? String(e))).trim();
  console.error(output);
  throw new Error('编译启动器失败');
} finally {
  if (keyWritten) await rm(keyResource, { force: true });
}
if (output) console.log(output.split('\n').map((l) => '    ' + l).join('\n'));
if (!existsSync(compiledExePath)) {
  console.error('\nX 编译失败');
  process.exit(1);
}

console.log('-> 写入简体中文 Windows 版本信息');
await run(systemTools.powershell, [
  '-NoProfile',
  '-ExecutionPolicy', 'Bypass',
  '-File', path.join(ROOT, 'scripts', 'set-version-info.ps1'),
  '-Path', compiledExePath,
  '-ProductVersion', PRODUCT_VERSION,
  '-Revision', String(revision),
], { timeout: 120000, maxBuffer: 1024 * 1024 });

console.log('-> 编译原生环境引导层');
const managedPath = path.join(compileDir, 'PEL.Managed.exe');
await copyFile(compiledExePath, managedPath);
const payloadId = createHash('sha256').update(readFileSync(managedPath)).digest('hex').slice(0, 24);
writeFileSync(path.join(compileDir, 'bootstrap_config.h'), '#define PAYLOAD_ID L"' + payloadId + '"\n');
// 独立更新器：单独编译成 PELUpdater.exe，再作为资源 10:204 内嵌进引导层，
// 更新时由托管层解出运行，这样替换启动器 EXE 时不再需要“把自己复制一份”。
console.log('-> 编译独立更新器');
const updaterExe = path.join(compileDir, 'PELUpdater.exe');
await run(TCC, ['-m32', '-Wl,-subsystem=windows', '-o', updaterExe,
  path.join(ROOT, 'native', 'updater.c'), '-luser32'], { timeout: 120000, maxBuffer: 8 * 1024 * 1024 });
await run(systemTools.powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(ROOT, 'scripts', 'embed-manifest.ps1'),
  '-Exe', updaterExe, '-Manifest', path.join(ROOT, 'native', 'updater.manifest')], { timeout: 60000 });
await run(TCC, ['-m32', '-Wl,-subsystem=windows', '-I' + compileDir, '-o', compiledExePath,
  path.join(ROOT, 'native', 'bootstrap.c'), '-luser32', '-lgdi32'], { timeout: 120000, maxBuffer: 8 * 1024 * 1024 });
await run(systemTools.powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(ROOT, 'scripts', 'embed-bootstrap.ps1'),
  '-Target', compiledExePath, '-Payload', managedPath, '-Manifest', manifestPath, '-Icon', path.join(ROOT, 'assets', 'app.ico'), '-Repair', path.join(ROOT, 'scripts', 'Repair-Launcher.cmd'), '-NormalLaunch', path.join(ROOT, 'scripts', 'Run-Launcher-Normal.cmd'), '-Updater', updaterExe], { timeout: 60000 });
console.log('-> 3/4 输出到 ' + OUT_DIR);
await mkdir(OUT_DIR, { recursive: true });
const outputPath = path.join(OUT_DIR, outputName);
await publishNeutralExecutable(compiledExePath, outputPath);
await rm(compiledExePath, { force: true });

// DpiBootstrap initializes WinForms using the embedded configuration bytes.

console.log('-> 4/4 验证启动器 EXE 不带完整性标签');
// Do NOT stamp a mandatory integrity label on the launcher. Windows starts a
// process at the lower of the token level and the image label, so a Medium label
// caps an elevated administrator token at Medium - and WebView2 cannot create its
// browser process in that state (0x80070005 / 0x80010108, the reported startup
// failure). Copying the payload into OUT_DIR already drops any label inherited
// from the build workspace, and the bootstrap repairs a Low label at startup, so
// the shipped EXE simply runs at the level of the token that launches it.
// 旧发布流程可能留下版本名副本。它仍是有效启动入口时必须随主产物更新，
// 否则用户从同一 build 目录双击旧副本会继续运行过期 UI。
const versionedAlias = path.join(OUT_DIR, `PeacefulEcoLauncher ${PRODUCT_VERSION}.exe`);
if (existsSync(versionedAlias) && path.resolve(versionedAlias) !== path.resolve(outputPath)) {
  try {
    await publishNeutralExecutable(outputPath, versionedAlias);
    console.log('   已同步版本名启动器：' + path.basename(versionedAlias));
  } catch (error) {
    // 启动器正开着时版本名副本被占用，rename 会 EPERM。主产物已经是最新的，
    // 这种情况只告警，不让整次构建失败。
    console.warn('   ！版本名副本同步失败（启动器可能正在运行）：' + String(error.message).split('\n')[0]);
    console.warn('   ！主产物已是最新；关闭启动器后重新构建即可同步 ' + path.basename(versionedAlias));
  }
}
// Repair is embedded and extracted only for a matching startup integrity fault.
await rm(path.join(OUT_DIR, 'Repair-Launcher.cmd'), { force: true });
await rm(path.join(OUT_DIR, 'Run-Launcher-Normal.cmd'), { force: true });
const size = (await stat(outputPath)).size;
const sha256 = createHash('sha256').update(readFileSync(outputPath)).digest('hex');
writeFileSync(outputPath + '.sha256', sha256 + '  ' + outputName + '\n');
if (quarkLab) console.log('-> 仅供本地同版实验，不生成发布清单。安装确认后实验 EXE 会被正式包替换。');
else console.log('本地构建完成，未签发官方更新清单。');
console.log(`\nOK ${outputPath}  (${(size / 1024).toFixed(0)} KB)\n`);

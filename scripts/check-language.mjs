import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { build } from 'esbuild';
import { withPickerFixture } from './picker-fixture.mjs';

// Run the real launcher UI with an isolated Edge profile and no network or native API.
const root = new URL(process.argv.includes('--built') ? '../build/web/' : '../public/', import.meta.url);
const read = file => readFileSync(new URL(file.split('?')[0], root), 'utf8');
const noJava = readFileSync(new URL('../cs/Accounts.cs', import.meta.url), 'utf8')
  .match(/MinecraftNoJavaEntitlementException\(\) : base\("([^"]+)"\)/)?.[1];
assert.match(noJava, /没查到.*Java 版购买记录.*换用已购买的账号.*购买后再登录/);
assert.doesNotMatch(noJava, /资格|未返回|Game Pass/);
const { outputFiles } = await build({
  entryPoints: [fileURLToPath(new URL('app.js', root))], bundle: true, write: false, format: 'iife',
});
const mock = `<script>
  window.errors = [];
  window.addEventListener('error', e => errors.push(e.message));
  window.fetch = async (url, options) => {
    const data = url === '/api/bootstrap' ? { installed: [], accounts: [], settings: {autoDetectLauncherDirs:false} }
      : url === '/api/logs/list' ? {directory: 'PEL/logs', files: []}
      : url === '/api/privacy/consent' ? JSON.parse(options.body || '{"consent":false}') : {};
    return new Response(JSON.stringify(data));
  };
</script>`;
const html = read('index.html')
  .replace(/<meta http-equiv="Content-Security-Policy".*?>/, '')
  .replace(/<script[^>]+src="[^"]+"[^>]*><\/script>/g, '')
  .replace(/<link rel="stylesheet" href="([^"]+)" \/>/g, (_, file) => '<style>' + read(file) + '</style>')
  .replace('</body>', () => mock + '<script>' + outputFiles[0].text.replaceAll('</script>', '<\\/script>') + '</script></body>');

await withPickerFixture(html, async ({ evaluate, send }) => {
  const click = selector => evaluate(`document.querySelector('${selector}').click()`);
  const waitFor = async expression => {
    for (let i = 0; i < 80; i++) {
      if (await evaluate(expression)) return;
      await delay(50);
    }
    throw Error(expression + ': ' + JSON.stringify(await evaluate('[window.errors,document.querySelector("#startupErrorText")?.textContent]')));
  };
  await waitFor('window.__pelBootReady');
  const language = () => evaluate('document.documentElement.lang');
  const checked = name => evaluate(`document.querySelector('input[name="${name}"]:checked')?.value`);
  const chooseLanguage = async (name, code) => {
    await click(`input[name="${name}"][value="${code}"]`);
    await waitFor(`document.documentElement.lang === "${code}" && !document.documentElement.hasAttribute('data-preference-fade')`);
  };
  const wizard = code => chooseLanguage('firstRunLanguage', code);
  const settings = code => chooseLanguage('launcherLanguage', code);
  assert.equal(await language(), 'zh-CN');
  await wizard('en-US');
  assert.equal(await language(), 'en-US');
  assert.equal(await checked('launcherLanguage'), 'en-US');
  await click('#firstRunNextButton');
  assert.equal(await evaluate("firstRunContent.querySelector('h2').textContent"), 'Create a desktop shortcut');
  await click('#firstRunBackButton');
  assert.equal(await checked('firstRunLanguage'), 'en-US');
  await click('#firstRunNextButton');
  for (const step of ['Add a Java Edition account', 'Check your system', 'Find existing games', 'Privacy']) {
    await click('#firstRunSkipButton');
    assert.equal(await evaluate("firstRunContent.querySelector('h2').textContent"), step);
    if (step === 'Add a Java Edition account') {
      assert.match(await evaluate("firstRunContent.querySelector('.first-run-lead').textContent"), /Bedrock.*Skip.*Switch Xbox account/);
      await evaluate('accountMsStatus.textContent = ' + JSON.stringify(noJava));
      assert.match(await evaluate('accountMsStatus.textContent'), /no record.*Java Edition.*account.*purchased/i);
      await evaluate("accountMsStatus.textContent = ''");
    }
  }
  await click('#firstRunPrivacyDecline');
  await waitFor('firstRunBack.hidden');
  assert.equal(await evaluate('localStorage.getItem("pel.language.v1")'), 'en-US');
  for (const page of ['library', 'store', 'tasks', 'resource', 'online', 'settings']) {
    await click(`[data-top="${page}"]`);
    await delay(250);
    const remaining = await evaluate("document.body.innerText.split('\\n').filter(t=>/[一-龥]/.test(t))");
    assert.deepEqual(remaining, page === 'settings' ? ['简体中文', '繁體中文'] : [], page);
  }
  for (const width of [1440, 1280, 1152, 1024, 960, 800]) {
    await send('Emulation.setDeviceMetricsOverride', {width, height:800, deviceScaleFactor:1, mobile:false});
    await delay(120);
    assert.ok(await evaluate(`document.querySelector('[data-top=settings]').getBoundingClientRect().right <=
      document.querySelector('.steam-topnav').getBoundingClientRect().right + 1`), 'Settings clipped at ' + width);
    assert.ok(await evaluate(`[...document.querySelectorAll('#launcherLanguages label')].every(el =>
      el.clientWidth > 0 && el.scrollWidth <= el.clientWidth + 1)`), 'Language choices clipped at ' + width);
  }
  assert.equal(await evaluate('languageHeading.textContent'), 'Interface language');
  assert.deepEqual(await evaluate('[libSearch.placeholder, libSearch.ariaLabel, libSearch.title]'),
    ['Find games', 'Search versions or folders', 'Search versions or folders']);
  await send('Emulation.setDeviceMetricsOverride', {width:1440, height:800, deviceScaleFactor:1, mobile:false});
  await waitFor('libSearch.placeholder === "Search versions or folders"');
  assert.equal(await evaluate('libSearch.placeholder'), 'Search versions or folders');
  assert.equal(await evaluate('onlineInviteInput.placeholder'), 'Paste a PEL1. short code or MCET1. long code');
  assert.equal(await evaluate('accountThirdProfile.ariaLabel'), 'Select Minecraft profile');
  // Embedded announcements can be replaced by the host after language selection.
  await evaluate(`launcherNotes.insertAdjacentHTML('beforeend', '<li id="sampleFix">Fix：</li><li id="sampleNote">优化了音乐播放的随机播放</li>')`);
  const noteSample = () => evaluate('[sampleFix.textContent, sampleNote.textContent]');
  assert.deepEqual(await noteSample(), ['Fixes:', 'Improved shuffle playback.']);
  // Chip defaults and failure labels are localized; server names and error details stay literal.
  await evaluate("resourceTypeHint.textContent = '模组 · 不限版本 · 不限加载器'; toastText.textContent = '资源搜索失败：设置'");
  const resourceSample = () => evaluate('[resourceTypeHint.textContent, toastText.textContent]');
  assert.deepEqual(await resourceSample(), ['Mods · Any version · Any loader', 'Resource search failed: 设置']);
  await evaluate("resourceTypeHint.textContent = '服务器 · Java 版 · 设置'");
  assert.equal((await resourceSample())[0], 'Servers · Java Edition · 设置');
  await evaluate("resourceTypeHint.textContent = '资源包 · 不限版本'; toastText.textContent = '已收藏光影'");
  assert.deepEqual(await resourceSample(), ['Resource packs · Any version', 'Added to favorites · Shaders']);
  // Check late-rendered labels, including a folder name that is itself a UI key.
  await evaluate(`(() => {
    const section = document.createElement('section');
    section.id = 'languageSamples';
    section.hidden = true;
    section.innerHTML = '<div class="library-folder-head"><strong>设置</strong></div>' +
      '<span>原版 · 1.21.4</span><span>未检测到 Java · 版本需要 Java 21+</span>' +
      '<span>227 / 368 个文件 · 失败 2</span><span>约 2 分 8 秒</span>' +
      '<span>拖入JAR 模组文件 · 支持多选 · 同名模组跳过，含已禁用项</span>' +
      '<textarea placeholder="文件夹名称">设置</textarea>';
    document.body.append(section);
  })()`);
  const samples = () => evaluate('[...languageSamples.children].map(node => node.textContent)');
  assert.deepEqual(await samples(), ['设置','Vanilla · 1.21.4','Java not detected · Requires Java 21+',
    '227 / 368 files · 2 failed','~2m 8s',
    'Drop Mod JAR files · Multiple files supported · Skip mods with the same name, including disabled ones','设置']);
  assert.equal(await evaluate('languageSamples.lastChild.placeholder'), 'Folder name');
  await evaluate(`languageSamples.insertAdjacentHTML('afterend',
    '<div id="xboxLanguage" class="bedrock-picker"><button>添加账号</button><button>刷新账号</button><button>保存当前账号</button></div>')`);
  const xboxActions = () => evaluate('[...xboxLanguage.children].map(el => el.textContent)');
  assert.deepEqual(await xboxActions(), ['Add account', 'Refresh accounts', 'Save current account']);
  await evaluate(`libSearch.value = '设置'; launcherLogPreview.textContent = '设置';
    saveHint.textContent = '正在保存…'; window.previousSource = setSource.value;`);
  assert.equal(await evaluate('saveHint.textContent'), 'Saving…');
  await send('Emulation.setEmulatedMedia', {features:[{name:'prefers-reduced-motion', value:'no-preference'}]});
  const pickerMotion = await evaluate(`(() => {
    const target = launcherLanguages.querySelector('[value="zh-TW"]');
    const height = launcherLanguages.offsetHeight;
    target.click();
    return [height === launcherLanguages.offsetHeight, launcherLanguages.getAnimations({subtree:true})
      .some(animation => animation.transitionProperty === 'transform')];
  })()`);
  assert.deepEqual(pickerMotion, [true, true], 'radio indicator animates without moving the layout');
  // With motion enabled the translation is committed inside the view transition.
  await waitFor('document.documentElement.lang === "zh-TW" && !document.documentElement.hasAttribute("data-preference-fade")');
  assert.deepEqual(await evaluate('[libSearch.value, launcherLogPreview.textContent, setSource.value === previousSource]'),
    ['设置', '设置', true]);
  assert.equal(await evaluate('languageHeading.textContent'), '介面語言');
  assert.deepEqual(await xboxActions(), ['新增帳號', '重新整理帳號', '儲存目前帳號']);
  assert.deepEqual(await noteSample(), ['修正：', '改善音樂隨機播放']);
  assert.deepEqual(await resourceSample(), ['資源包 · 不限版本', '已收藏光影']);
  assert.equal((await samples())[2], '未偵測到 Java · 版本需要 Java 21+');
  assert.equal(await evaluate('languageSamples.lastChild.placeholder'), '資料夾名稱');
  // Free-form translated descriptions are not in the UI dictionary. Check
  // lazy updates, long text, user overrides and lossless language switching.
  await evaluate(`(() => {
    const block = document.createElement('aside');
    block.id = 'traditionalSamples';
    block.hidden = true;
    block.innerHTML = '<div class="mod-name-job-status">缺少本地译名时，为可见模组联网补充中文显示名，不修改文件名。</div>' +
      '<div class="manage-main"><b><span class="mod-name-cn">地图模组</span>' +
      '<span class="mod-name-en">地图模组</span><span class="mod-name-cn" translate="no">地图模组</span></b></div>' +
      '<p data-pel-copy></p><div class="library-folder-head"><strong>多人联机</strong></div>' +
      '<span>已选择 3 个（2 个已启用，1 个已禁用）</span>';
    block.querySelector("p").textContent = "游戏资源已更新。".repeat(80);
    document.body.append(block);
  })()`);
  await waitFor('traditionalSamples.querySelector("p").textContent === "遊戲資源已更新。".repeat(80)');
  const traditionalSample = () => evaluate('[...traditionalSamples.querySelectorAll("span,strong")].map(el=>el.textContent)');
  assert.deepEqual(await traditionalSample(), ['地圖模組','地图模组','地图模组','多人联机','已選取 3 個（2 個已啟用，1 個已停用）']);
  assert.match(await evaluate('traditionalSamples.firstChild.textContent'), /本機缺少譯名/);
  await evaluate('traditionalSamples.querySelector("p").textContent = "下载并安装资源包"');
  await waitFor('traditionalSamples.querySelector("p").textContent === "下載並安裝資源包"');
  await settings('zh-CN');
  assert.equal(await evaluate('traditionalSamples.querySelector("p").textContent'), '下载并安装资源包');
  assert.deepEqual(await noteSample(), ['Fix：', '优化了音乐播放的随机播放']);
  assert.deepEqual(await resourceSample(), ['资源包 · 不限版本', '已收藏光影']);
  await settings('zh-TW');
  assert.equal((await traditionalSample())[0], '地圖模組');
  assert.equal(await evaluate('document.querySelector(\'[data-top="settings"]\').ariaLabel'), '設定');
  await evaluate('window.__pelBootReady = false');
  await send('Page.reload');
  await delay(250);
  await waitFor('window.__pelBootReady && firstRunBack.hidden');
  assert.equal(await checked('launcherLanguage'), 'zh-TW');
  assert.equal(await language(), 'zh-TW');
  await send('Emulation.setEmulatedMedia', {features:[{name:'prefers-reduced-motion',value:'reduce'}]});
  await settings('zh-CN');
  assert.equal(await evaluate('launcherLanguages.getAnimations({subtree:true}).length'), 0);
  assert.equal(await evaluate('languageHeading.textContent'), '界面语言');
  assert.equal(await evaluate('libSearch.placeholder'), '搜索版本或文件夹');
  assert.equal(await evaluate('document.querySelector(\'[data-top="settings"]\').ariaLabel'), '设置');
  assert.equal(await evaluate('localStorage.getItem("pel.language.v1")'), 'zh-CN');
  await evaluate('localStorage.setItem("pel.language.v1", "unsupported"); window.__pelBootReady = false');
  await send('Page.reload');
  await delay(250);
  await waitFor('window.__pelBootReady');
  assert.equal(await checked('launcherLanguage'), 'zh-CN');
  await evaluate('Storage.prototype.setItem = () => { throw new Error("Storage blocked"); }');
  await settings('en-US');
  assert.equal(await evaluate('languageHeading.textContent'), 'Interface language');
  assert.deepEqual(await evaluate('errors'), []);
});
console.log('PASS: language picker, onboarding, persistence and switching back');

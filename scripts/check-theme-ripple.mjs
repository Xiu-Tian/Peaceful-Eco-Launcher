import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const publicDir = path.resolve(import.meta.dirname, process.argv.includes('--built') ? '../build/web' : '../public');
const source = fs.readFileSync(path.join(publicDir, 'app.js'), 'utf8');
const themeStart = source.indexOf('const THEME_KEY =');
const themeEnd = source.indexOf('// 兜底：彻底禁掉浏览器原生拖放', themeStart);
assert.ok(themeStart >= 0 && themeEnd > themeStart);

const html = fs.readFileSync(path.join(publicDir, 'index.html'), 'utf8')
  .replace(/<meta\b[^>]*http-equiv="Content-Security-Policy"[^>]*>/i, '')
  .replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, '')
  .replace('<head>', '<head><base href="' + pathToFileURL(publicDir + path.sep).href + '">')
  .replace('</body>', () => `<script type="module">
const $ = selector => document.querySelector(selector);
const state = {};
const calls = [];
const native = async (route, body) => { calls.push({route, ...body}); return { desktopGlass: body.crystal }; };
const showToast = () => {};
const shouldShowFirstRun = () => true;
document.documentElement.classList.remove('pre-boot');
$('#appRoot').inert = false;
document.getElementById('viewSettings').hidden = false;
const $$ = selector => [...document.querySelectorAll(selector)];
${source.slice(source.indexOf('const contentReveals ='), source.indexOf('/* ============ 与 C#'))}
${source.slice(source.indexOf('function bindResourceViews('), source.indexOf('function bindResourceUi('))}
${source.slice(themeStart, themeEnd)}
const errors = [];
const check = (ok, label) => { if (!ok) errors.push(label); };
function checkToolbar(choice) {
  const btn = $('#btnWall'), box = btn.getBoundingClientRect();
  if (choice === 'crystal') {
    check(btn.hidden && box.width===0, 'Crystal does not have day and night variants');
    return;
  }
  const visible = [...btn.querySelectorAll('svg')].filter(icon => getComputedStyle(icon).display !== 'none');
  const dark = choice.endsWith('-dark');
  btn.getAnimations().forEach(animation => animation.finish());
  const css = getComputedStyle(btn), neutral = getComputedStyle($('#wizClose'));
  const radius = parseFloat(css.borderTopLeftRadius);
  check(box.width === 38 && box.height === 38 && radius >= 8 && radius < 19, choice + ': rounded square');
  check(css.backgroundColor === 'rgba(0, 0, 0, 0)' && css.backgroundImage === 'none'
    && css.color === neutral.color, choice + ': transparent idle button with shared icon color');
  check(visible.length === 1 && visible[0].matches(dark ? '.theme-moon' : '.theme-sun'), choice + ': active icon');
  const glyph = getComputedStyle(visible[0].querySelector(dark ? 'path' : 'circle'));
  check(dark ? glyph.fill === css.color && visible[0].childElementCount === 1
    : glyph.fill === 'none' && glyph.stroke === css.color, choice + ': monochrome crescent or outline sun');
  const icon = visible[0]?.getBoundingClientRect();
  check(icon && Math.abs(icon.left + icon.right - box.left - box.right) < 1
    && Math.abs(icon.top + icon.bottom - box.top - box.bottom) < 1, choice + ': centered icon');
  check(btn.getAttribute('aria-label')?.includes(dark ? '白天' : '黑夜'), choice + ': accessible target');
}
function click(button, detail = 0) {
  // The right edge makes an uncontained ripple especially visible.
  const r = button.getBoundingClientRect();
  button.dispatchEvent(new MouseEvent('click', { bubbles: true, detail, cancelable: true, clientX: r.right - 4, clientY: r.top + 14 }));
}
function pick(choice) {
  const button = document.querySelector('[data-theme-option="' + choice + '"]');
  click(button);
  check(!document.querySelector('.tap-ripple'), choice + ': unexpected ripple');
  check(currentThemeChoice() === choice && button.getAttribute('aria-pressed') === 'true', choice + ': selection');
  check(localStorage.getItem(THEME_KEY) === choice, choice + ': persisted preference');
  const last = calls.at(-1);
  check(last.persist && (last.style === 'crystal' ? last.style : last.style + '-' + last.theme) === choice, choice + ': desktop preference');
  checkToolbar(currentThemeChoice());
  const css = getComputedStyle(button);
  check(css.position === 'relative' && css.overflow === 'hidden', choice + ': ripple containment');
}
function checkPreviews() {
  const previews = [...document.querySelectorAll('.theme-option .theme-preview')];
  check(previews.length === 5 && previews.every(preview => {
    const image = getComputedStyle(preview).backgroundImage;
    return image.startsWith('linear-gradient(145deg,') && !image.includes('url(');
  }), 'all themes use simple diagonal swatches');
}
checkPreviews();
check(!$('.theme-lock-icon,.theme-locked,#themeAccessBack,#themeAccessForm'), 'no paid theme UI');
check([...document.querySelectorAll('[data-theme-option^="liquid-"] small')].map(label => label.textContent).join('|')
  === '浅青底色，薄荷绿点缀|深青底色，松绿点缀', 'both free themes show palette descriptions');
checkToolbar('classic-light');
// Exercise synchronous fallback and isolate the slider's own timeline first.
const nativeTransition = document.startViewTransition;
document.startViewTransition = undefined;
pick('crystal');
await Promise.resolve();
check(!$('#crystalSettings').hidden && calls.at(-1).crystal, 'independent Crystal desktop');
click($('#btnWall'));
check(currentThemeChoice() === 'crystal' && calls.at(-1).style === 'crystal', 'Crystal stays a single theme');
pick('liquid-light');
await Promise.all($('#crystalSettings').getAnimations().map(a => a.finished));
check($('#crystalSettings').hidden && !calls.at(-1).crystal, 'Liquid Glass stays independent');
pick('classic-dark');
pick('classic-light');
pick('liquid-dark');
checkPreviews();
pick('liquid-light');
pick('liquid-dark');
click($('#btnWall'));
check(!document.querySelector('.tap-ripple') && currentThemeChoice() === 'liquid-light', 'toolbar toggled without ripple');
checkToolbar('liquid-light');
click($('#btnWall'));
check(currentThemeChoice() === 'liquid-dark', 'toolbar stayed in the selected theme family');
checkToolbar('liquid-dark');
pick('crystal');
const row = $('#crystalSettings'), slider = $('#crystalTransparency');
check(row.hidden && !$('#glassBackgroundHint').textContent && !slider.getClientRects().length,
  'no loading message or intermediate slider before desktop reply');
await Promise.resolve();
check(slider.offsetWidth > 0 && !$('.crystal-ink').hidden, 'slider and ink appear together');
if (!matchMedia('(prefers-reduced-motion: reduce)').matches) {
  const fade = row.getAnimations()[0];
  check(!!fade, 'Crystal controls fade in');
  if (fade) {
    fade.pause();
    fade.currentTime = fade.effect.getTiming().duration / 2;
    const mid = slider.getBoundingClientRect(), opacity = Number(getComputedStyle(row).opacity);
    fade.finish();
    const end = slider.getBoundingClientRect();
    check(opacity > 0 && opacity < 1 && mid.x === end.x && mid.y === end.y && mid.width === end.width,
      'slider fades in place');
    pick('liquid-dark');
    const exit = row.getAnimations()[0];
    check(!!exit && row.inert, 'exit starts with controls inert');
    if (exit) {
      exit.pause();
      exit.currentTime = exit.effect.getTiming().duration / 2;
      const box = slider.getBoundingClientRect(), alpha = Number(getComputedStyle(row).opacity);
      check(alpha > 0 && alpha < 1 && box.x === end.x && box.y === end.y && box.width === end.width,
        'slider fades out in place');
      pick('crystal');
      await Promise.resolve();
      await Promise.all(row.getAnimations().map(a => a.finished));
      check(!row.hidden && !row.inert && !slider.disabled, 'rapid return restores controls');
      for (const choice of ['liquid-light', 'classic-light', 'classic-dark']) {
        if (row.hidden) {
          pick('crystal');
          await Promise.resolve();
          await Promise.all(row.getAnimations().map(a => a.finished));
        }
        const before = slider.getBoundingClientRect();
        pick(choice);
        const out = row.getAnimations()[0];
        check(row.inert && out?.effect.getTiming().duration === 140, choice + ': 140ms exit');
        if (out) {
          out.currentTime = 50;
          const rect = slider.getBoundingClientRect(), alpha = Number(getComputedStyle(row).opacity);
          check(alpha > 0 && alpha < 1 && rect.x === before.x && rect.y === before.y && rect.width === before.width,
            choice + ': slider fades out in place');
          await out.finished;
        }
        check(row.hidden, choice + ': controls hidden after fade');
      }
    }
  }
}
document.startViewTransition = nativeTransition;
if (nativeTransition && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
  const root = document.documentElement;
  async function verifyFade(kind, duration) {
    const transition = preferenceFade?.transition;
    check(!!transition, kind + ' transition started');
    if (!transition) return;
    await transition.ready;
    for (const layer of ['old','new']) {
      const css = getComputedStyle(root, '::view-transition-' + layer + '(root)');
      check(Math.round(parseFloat(css.animationDuration)*1000) === duration, kind + ' ' + layer + ' duration: ' + css.animationDuration);
    }
    await transition.finished;
    check(!preferenceFade && !root.hasAttribute('data-preference-fade'), kind + ' cleanup');
  }
  click($('[data-theme-option="liquid-dark"]'));
  await verifyFade('theme',196);
  check(currentThemeChoice()==='liquid-dark', 'animated theme applied');
  dissolvePreference('language','en',()=>{root.lang='en'; $('#launcherLanguages').textContent='Language';});
  await verifyFade('language',140);
  click($('[data-theme-option="classic-light"]'));
  click($('[data-theme-option="crystal"]'));
  await preferenceFade.transition.finished;
  check(currentThemeChoice()==='crystal' && !preferenceFade, 'latest choice wins');
  const grid = $('#resourceGrid');
  grid.append(document.createElement('article'));
  const cards = $('[data-resource-view="grid"]'), list = $('[data-resource-view="list"]');
  bindResourceViews(grid);
  for (const button of [list, cards, list, cards]) {
    click(button, 1);
    const layout = grid.getAnimations().filter(a => a.id === 'pel-content');
    check(layout.length === 1 && layout[0].effect.getTiming().duration === 105, 'one 105ms layout reveal');
    check(!preferenceFade && grid.classList.contains('resource-list') === (button === list)
      && button.getAttribute('aria-pressed') === 'true', 'pointer layout change commits synchronously');
    const durations = getComputedStyle(button).transitionDuration.split(',').map(parseFloat);
    check(Math.max(...durations) <= .07, 'layout control exceeds 70ms: ' + durations);
  }
  click(list);
  check(!preferenceFade && !root.hasAttribute('data-preference-fade'), 'list commits without a window snapshot');
  check(grid.classList.contains('resource-list') && list.getAttribute('aria-pressed') === 'true', 'list applied');
  click(list);
  check(!preferenceFade, 'same layout does not animate');
  click(cards);
  check(!preferenceFade && !grid.classList.contains('resource-list') && cards.getAttribute('aria-pressed')==='true', 'grid commits in the click handler');
  click(list);
  click(cards);
  await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
  check(!grid.classList.contains('resource-list') && localStorage.getItem('pel.resource.view.v1') === 'grid', 'rapid layout reversal');
  root.classList.add('reduce-motion');
  click(list);
  check(!preferenceFade && grid.classList.contains('resource-list'), 'instant list with reduced motion');
  check(!grid.getAnimations().some(a => a.id === 'pel-content'), 'no layout reveal with reduced motion');
  pick('classic-light');
  check(!preferenceFade,'reduced motion switches immediately');
}
check(calls.every(call => call.route === '/win/theme'), 'theme selection must not call an unlock endpoint');
document.body.innerHTML = '<pre id="result">' + JSON.stringify(errors) + '</pre>';
</script></body>`);

const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'pel-theme-ripple-'));
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let child, socket;
try {
  const file = path.join(scratch, 'test.html');
  fs.writeFileSync(file, html);
  const edge = process.env.PEL_TEST_EDGE || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
  const profile = path.join(scratch, 'edge');
  child = spawn(edge, ['--headless=new', '--disable-gpu', '--no-first-run',
    '--window-size=1360,840', '--remote-debugging-port=0', '--user-data-dir=' + profile,
    '--allow-file-access-from-files', 'about:blank'], { windowsHide: true, stdio: 'ignore' });
  let launchError;
  child.on('error', error => { launchError = error; });
  const portFile = path.join(profile, 'DevToolsActivePort');
  for (let i = 0; i < 100 && !fs.existsSync(portFile) && !launchError; i++) await delay(100);
  if (launchError) throw launchError;
  const port = Number.parseInt(fs.readFileSync(portFile, 'utf8'), 10);
  const tabs = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
  socket = new WebSocket(tabs.find(tab => tab.type === 'page').webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
  let nextId = 0;
  const send = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timer = setTimeout(() => reject(Error('CDP timeout: ' + method)), 6000);
    socket.onmessage = ({ data }) => {
      const reply = JSON.parse(data);
      if (reply.id !== id) return;
      clearTimeout(timer);
      if (reply.error) reject(Error(reply.error.message));
      else resolve(reply.result);
    };
    socket.send(JSON.stringify({ id, method, params }));
  });
  await send('Page.navigate', { url: pathToFileURL(file).href });
  let result;
  for (let i = 0; i < 100 && result == null; i++) {
    await delay(75);
    const response = await send('Runtime.evaluate', { expression: 'document.querySelector("#result")?.textContent', returnByValue: true });
    result = response.result.value;
  }
  assert.ok(result, 'Browser did not finish the theme checks');
  assert.deepEqual(JSON.parse(result), []);
  console.log('PASS: five theme choices, direct selection, persistence, toolbar icons, alignment and family toggling');
} finally {
  if (socket?.readyState === WebSocket.OPEN) {
    socket.send(JSON.stringify({ id: 99999, method: 'Browser.close' }));
    socket.close();
  }
  child?.kill();
  await delay(250);
  assert.equal(path.dirname(scratch), path.resolve(os.tmpdir()));
  fs.rmSync(scratch, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
}

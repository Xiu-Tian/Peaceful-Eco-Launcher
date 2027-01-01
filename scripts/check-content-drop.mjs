import assert from 'node:assert/strict';
import fs from 'node:fs';
import { withPickerFixture } from './picker-fixture.mjs';

const read = name => fs.readFileSync(new URL('../public/' + name, import.meta.url), 'utf8');
const app = read('app.js');
const html = read('index.html');
function fn(name) {
  const start = app.indexOf('function ' + name + '(');
  assert.ok(start >= 0, name);
  return app.slice(start, app.indexOf('\n}', start) + 2);
}
const dialog = html.slice(html.indexOf('<div class="modalback" id="modalback">'), html.indexOf('<button id="windowCornerClose"'));
const modal = app.slice(app.indexOf('let modalReturnTo'), app.indexOf("$$('[data-dialog-dismiss]"));
const fixture = `<!doctype html><meta charset="utf-8"><main id="appRoot"></main>${dialog}
<script>
const $ = q => document.querySelector(q);
const cancelSecondaryExit = () => {}, closeSecondary = (_, done) => done(), focusPanelControl = () => {};
const BEDROCK_SELECTION_ID = 'bedrock', displayVersionIdentity = v => v;
const calls = [], errors = [], manageSnapshots = new Map();
const showToast = msg => errors.push(msg);
const state = { initializationComplete:true, view:'library', boot:{installed:[
  {id:'same',gameDir:'A',loader:'fabric'}, {id:'same',gameDir:'B',loader:'forge'},
  {id:'plain',gameDir:'C',loader:'vanilla'}, {id:'bedrock',gameDir:'D'}
]}};
async function native(path, body) {
  calls.push([path,body]);
  if (path.endsWith('/inspect')) return {token:'one-shot',items:[
    {name:'a.jar',kind:'mods'}, {name:'b.zip',kind:'shaderpacks'}, {name:'c.zip',kind:'resourcepacks'}
  ]};
  return {results:[{ok:true, name:'a.jar',added:['a.jar']}]};
}
${modal}
${['showConfirm','resourceInstalled','resourceCurrentInstance','normalizedGameDir','manageIdentity',
  'setModalFields','pickerOption','enhanceSelect','bindModpackImportUi'].map(fn).join('\n')}
bindModpackImportUi();
function drop() {
  window.dispatchEvent(new CustomEvent('pel-local-drop',{detail:{names:['a.jar','b.zip','c.zip'], token:'native'}}));
}
</script>`;
await withPickerFixture(fixture, async ({evaluate}) => {
  await evaluate('drop()');
  assert.deepEqual(await evaluate("Array.from($('select').options,o=>o.value)"), ['', '0', '1']);
  assert.equal(await evaluate("$('#modalOk').disabled"), true);
  assert.match(await evaluate("$('#modalText').textContent"), /模组 · a.jar.*光影 · b.zip.*材质包 · c.zip/s);
  await evaluate("$('#modalCancel').click()");
  assert.deepEqual(await evaluate('calls.map(x=>x[0])'), ['/sys/content/inspect','/sys/content/cancel-preview']);
  await evaluate('drop()');
  await evaluate("const s=$('select'); s.value='1'; s.dispatchEvent(new Event('change')); $('#modalOk').click()");
  assert.deepEqual(await evaluate('calls.at(-1)'), ['/sys/content/import-detected',{id:'same', gameDir:'B', token:'one-shot'}]);
  console.log('PASS: mixed preview, vanilla/Bedrock exclusion, cancel, duplicate instance IDs and selected directory');
});

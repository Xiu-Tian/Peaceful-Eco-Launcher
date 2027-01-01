
import fs from 'node:fs';
import assert from 'node:assert/strict';
import { withPickerFixture } from './picker-fixture.mjs';
const read = file => fs.readFileSync(new URL('../public/' + file, import.meta.url), 'utf8');
const html = read('index.html').match(/<section class="online-relays[\s\S]*?<\/dialog>/)[0];
const app = read('app.js');
const js = read('online-relays.js').replace(/^export /gm, '') +
  app.slice(app.indexOf('const secondaryExits ='), app.indexOf('window.PelDialogs =')) +
  'window.PelDialogs = { close: closeSecondary, cancel: cancelSecondaryExit };' +
  app.slice(app.indexOf("for (const dialog of document.querySelectorAll('dialog:not(#loaderConfirm)'))")) +
  app.slice(app.indexOf('function enhanceSelect('), app.indexOf('function enhanceAllSelects('));
await withPickerFixture('<meta charset="utf-8"><style>' + read('app.css') + '</style>' + html, async ({ evaluate, send }) => {
  await send('Emulation.setDeviceMetricsOverride', {width:360,height:720,deviceScaleFactor:1,mobile:false});
  await evaluate(js + `
    const init = () => {
      const picker = createRelayPicker({ showToast: () => {}, showConfirm: (a,b,c,ok) => ok() });
      enhanceSelect(onlineRelay);
      return picker;
    };
    let picker = init();
    function submit(value) {
      onlineRelayAdd.click();
      onlineRelayAddress.value = value;
      onlineRelayName.value = '测试';
      onlineRelayForm.requestSubmit();
    }
  `);
  assert.equal(await evaluate("onlineRelayTrigger.click(); onlineRelayOptions.classList.contains('cs-menu-compact')"), true);
  assert.equal(await evaluate("onlineRelayOptions.getBoundingClientRect().right <= innerWidth"), true);
  assert.equal(await evaluate("document.activeElement.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true})); document.activeElement === onlineRelayTrigger"), true);
  const builtins = await evaluate('[...onlineRelay.options].map(o => o.value)');
  assert.equal(builtins[0], '');
  assert.ok(builtins.length >= 6);
  assert.equal(new Set(builtins).size, builtins.length);
  assert.equal(await evaluate('[...onlineRelay.options].every(o => normalizeRelay(o.value) === o.value)'), true);
  const bridge = read('../scripts/mc-relay.ps1');
  const endpoints = [...bridge.matchAll(/'(tcp:\/\/[a-z0-9.-]+:\d+)'/gi)].map(m => m[1]);
  assert.deepEqual(builtins.slice(1), [...new Set(endpoints)], 'picker and automatic failover must have the same public nodes in order');
  for (let i = 1; i < builtins.length; i++) {
    assert.equal(await evaluate(`onlineRelayTrigger.click(); onlineRelayOptions.children[${i}].click(); picker.value()`), builtins[i]);
    assert.equal(await evaluate('onlineRelayRemove.hidden'), true);
  }
  assert.equal(await evaluate("onlineRelayTrigger.click(); onlineRelayOptions.children[0].click(); picker.value()"), '');
  const closed = async () => {
    assert.equal(await evaluate("!onlineRelayDialog.open && !onlineRelayDialog.matches(':modal') && !onlineRelayDialog.inert"), true);
  };
  assert.equal(await evaluate("onlineRelayAdd.click(); onlineRelayDialog.matches(':modal') && document.activeElement === onlineRelayName"), true);
  assert.equal(await evaluate("onlineRelayDialog.getAnimations().some(a => a.transitionProperty === 'opacity' || a.animationName === 'pel-dialog-enter')"), true);
  assert.equal(await evaluate('onlineRelayDialog.scrollWidth <= onlineRelayDialog.clientWidth && onlineRelayDialog.offsetWidth <= innerWidth'), true);
  assert.equal(await evaluate(`(() => {
    onlineRelayDialog.getAnimations().forEach(a => a.finish());
    void onlineRelayDialog.offsetWidth;
    onlineRelayDialog.dispatchEvent(new Event('cancel',{cancelable:true}));
    const rect = onlineRelayAdd.getBoundingClientRect();
    return !onlineRelayDialog.open && onlineRelayAdd.contains(document.elementFromPoint(rect.x+rect.width/2, rect.y+rect.height/2));
  })()`), true);
  assert.equal(await evaluate("onlineRelayAdd.click(); onlineRelayDialog.open && !onlineRelayDialog.inert"), true);
  assert.equal(await evaluate("onlineRelayCancel.click(); !onlineRelayDialog.open"), true);
  await closed();
  assert.equal(await evaluate("submit('server.example:65536'); onlineRelayDialog.open && !onlineRelayError.hidden && onlineRelayName.value === '测试' && !picker.value()"), true);
  assert.equal(await evaluate("document.documentElement.scrollWidth <= innerWidth"), true);
  await evaluate("onlineRelayCancel.click()");
  await closed();
  assert.equal(await evaluate("submit('Test.example:11010'); picker.value()"), 'tcp://test.example:11010');
  await closed();
  await evaluate("document.documentElement.classList.add('reduce-motion')");
  assert.equal(await evaluate("onlineRelayAdd.click(); getComputedStyle(onlineRelayDialog).animationName"), 'none');
  assert.equal(await evaluate("onlineRelayClose.click(); onlineRelayDialog.open"), false);
  assert.equal(await evaluate("submit('tcp://test.example:11010'); onlineRelay.length"), builtins.length + 1);
  assert.equal(await evaluate("picker.update({running:true,relay:'tcp://127.0.0.1:1234'}); onlineRelayTrigger.disabled && onlineRelay.disabled && onlineRelay.value"), 'tcp://127.0.0.1:1234');
  assert.equal(await evaluate("document.body.innerHTML=" + JSON.stringify(html) + "; picker=init(); onlineRelay.value"), 'tcp://test.example:11010');
  assert.equal(await evaluate("onlineRelayRemove.click(); picker.value()"), '');
  assert.equal(await evaluate("onlineRelay.length"), builtins.length);
  assert.equal(await evaluate(`submit(${JSON.stringify(builtins.at(-1))}); onlineRelayRemove.hidden && onlineRelay.length`), builtins.length);
  assert.equal(await evaluate("picker.value()"), builtins.at(-1));
  await evaluate('onlineRelayTrigger.click(); onlineRelayOptions.children[0].click()');
  await send('Emulation.setDeviceMetricsOverride', {width:1080,height:720,deviceScaleFactor:1,mobile:false});
  assert.equal(await evaluate("onlineRelayTrigger.offsetWidth <= 260 && onlineRelayTrigger.offsetWidth > 180 && document.querySelector('.online-relays').offsetHeight < 85"), true);
  // Exercise both a shortened list and a trigger too close to the bottom for one row.
  await evaluate(`
    const pane = document.createElement('div');
    pane.style.cssText = 'position:fixed;inset:0;overflow:auto';
    document.body.append(pane);
    pane.append(document.querySelector('.online-relays'));
    pane.firstElementChild.style.marginBlock = '100vh';
  `);
  for (const room of [172, 28]) {
    assert.equal(await evaluate(`(() => {
      pane.scrollTop += onlineRelayTrigger.getBoundingClientRect().bottom - innerHeight + ${room};
      onlineRelayTrigger.click();
      const trigger = onlineRelayTrigger.getBoundingClientRect();
      const menu = onlineRelayOptions.getBoundingClientRect();
      const ok = menu.top >= trigger.bottom && menu.bottom <= innerHeight &&
        menu.height >= 100 && onlineRelayOptions.scrollHeight > onlineRelayOptions.clientHeight;
      onlineRelayTrigger.click();
      return ok;
    })()`), true, 'relay menu should open below with ' + room + 'px remaining');
  }
  assert.equal(await evaluate(`(() => {
    pane.innerHTML = '<div style="height:100vh"></div><select id="plainSelect"></select>';
    for (let i = 0; i < 20; i++) plainSelect.add(new Option(String(i)));
    enhanceSelect(plainSelect);
    pane.scrollTop = pane.scrollHeight;
    const trigger = plainSelect.previousElementSibling;
    trigger.dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true}));
    const bounds = plainSelectOptions.getBoundingClientRect();
    const ok = bounds.top >= trigger.getBoundingClientRect().bottom && bounds.height > 100 && bounds.bottom <= innerHeight;
    plainSelect.__csClose();
    return ok && !pane.querySelector('.cs-needs-room');
  })()`), true, 'even the final select in a scroll pane opens down');
  console.log('PASS: downward pickers, modal entry, exit, Esc, reduced motion, relay validation, narrow layout, deduplication, active session lock, persistence and deletion');
});

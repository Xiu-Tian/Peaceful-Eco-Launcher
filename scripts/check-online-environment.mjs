import assert from 'node:assert/strict';
import { html, app } from './library-fixture.mjs';
import { withPickerFixture } from './picker-fixture.mjs';

function setup() {
  state.boot = { settings: {}, installed: [] };
  $('#startupLock').hidden = true;
  $('#viewOnline').hidden = false;
  const mod = { id: 'modmenu', version: '7.2.2', hash: '1'.repeat(128) };
  const local = { mc: '1.20.1', loader: 'fabric', loaderVersion: '0.16', mods: [] };
  window.comparison = {
    name: '测试实例', targets: [{key: 'key', label: '测试实例 · ' + '目录'.repeat(80)}], target:'key',
    peer:'guest', revision:'local', otherRevision:'remote', local, remote: { ...local, mods: [mod] },
    diff: { missing:[mod], warnings:[], same:[], extra:[], changed:[], ambiguous:[], disabled:[] }
  };
  window.writes = [];
  window.fetch = async (url, options) => {
    const body = JSON.parse(options.body || '{}');
    writes.push({url,body});
    if (window.scanning && url.endsWith('/environment')) {
      return Response.json({...comparison, scanning:true, name:null, target:null, local:null, diff:null, direct:false});
    }
    if ('setDirect' in body) comparison.direct = body.setDirect;
    if (url.endsWith('/prepare')) return Response.json({token:'plan', target:'test/mods', skipped:['unmatched'], notes:['来源不可用'], files:[
      {name:'modmenu.jar', size:1000, project:'project', source:'Modrinth'},
      {name:'other.jar', size:2000, project:'123', source:'CurseForge'},
      {name:'local.jar', size:3000, source:'房主直传', direct:true, digest:'e'.repeat(128)}]});
    if (url.endsWith('/install')) return Response.json({started:true});
    return Response.json(comparison);
  };
  window.update = updateRoomEnvironment;
  window.snapshot = {running:true,sessionId:'s',role:'host',members:[{transferId:'guest',hostname:'<test>',tableNumber:2}]};
  update(snapshot);
}
await withPickerFixture(html, async ({ evaluate, send }) => {
  await send('Emulation.setDeviceMetricsOverride',{width:380,height:750,deviceScaleFactor:1,mobile:false});
  await evaluate('(() => {' + app + '\n(' + setup.toString() + ')()})()');
  assert.equal(await evaluate("envOverview.textContent.includes('Fabric 0.16') && envOverview.textContent.includes('<test>') && !envOverview.querySelector('test')"), true);
  assert.equal(await evaluate("envDetails.querySelector('summary').click(); envDetails.innerText.includes('modmenu') && !envFill.disabled"), true);
  assert.equal(await evaluate("envPanel.clientWidth > 0 && envPanel.scrollWidth <= envPanel.clientWidth + 1"), true);
  await evaluate('update(snapshot)');
  assert.equal(await evaluate('envDetails.querySelector("details").open'),true);
  assert.equal(await evaluate('envToggle.click(); envShare.checked && envBody.inert && envBody.offsetHeight === 0'),true);
  await evaluate('update(snapshot)');
  assert.equal(await evaluate('envBody.inert && envToggle.getAttribute("aria-expanded") === "false" && envDirectField.hidden === false'),true);
  assert.equal(await evaluate('envToggle.click(); !envBody.inert && envDetails.querySelector("details").open && envBody.offsetHeight > 0'),true);
  for (const width of [380, 1360]) {
    await send('Emulation.setDeviceMetricsOverride',{width,height:840,deviceScaleFactor:1,mobile:false});
    assert.equal(await evaluate(`(() => {
      const offset = () => envShare.getBoundingClientRect().left - onlineEnvironment.getBoundingClientRect().left;
      const before = offset();
      envShare.click();
      const stable = envBody.inert && envBody.offsetHeight === 0 && envPanel.hidden && !envRefresh.hidden && envRefresh.disabled && offset() === before;
      envShare.click();
      return stable && !envBody.inert && envBody.offsetHeight > 0 && !envPanel.hidden && !envRefresh.disabled && offset() === before;
    })()`), true, 'sharing control should not shift at ' + width);
  }
  await evaluate(`comparison.targets.push(...Array.from({length:20}, (_,i)=>({key:String(i),label:'实例 '+i})));update(snapshot)`);
  assert.equal(await evaluate(`(() => {
    const trigger = envTarget.parentElement.querySelector('.cs-trigger');
    const main = trigger.closest('.main');
    main.scrollTop += trigger.getBoundingClientRect().bottom - innerHeight + 170;
    const rect = trigger.getBoundingClientRect();
    trigger.click();
    const menu = document.getElementById('envTargetOptions');
    const list = menu.getBoundingClientRect();
    const ok = list.top >= rect.bottom && list.bottom <= innerHeight && list.width === rect.width &&
      list.height > 90 && menu.scrollHeight > menu.clientHeight;
    document.activeElement.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));
    return ok && document.activeElement === trigger;
  })()`),true,'environment picker stays below, fits its field and scrolls');
  await send('Emulation.setDeviceMetricsOverride',{width:380,height:750,deviceScaleFactor:1,mobile:false});
  assert.equal(await evaluate('!envDirect.checked && !envDirectField.hidden && !envDirect.disabled'), true);
  await evaluate('envDirect.click()');
  assert.equal(await evaluate("envDirect.checked && writes.some(r=>r.body.setDirect===true && r.body.key==='key' && r.body.revision==='local')"), true);
  await evaluate("snapshot.role='join'; update(snapshot)");
  assert.equal(await evaluate("envDirectField.hidden && !envDirectHint.hidden && envDirectHint.textContent.includes('直传已开启')"), true);
  // Clicking a new instance must not move the field or collapse the results
  // while the bridge responds with an intermediate scanning snapshot.
  await send('Emulation.setDeviceMetricsOverride',{width:1360,height:840,deviceScaleFactor:1,mobile:false});
  await evaluate(`
    window.pickInstance = index => {
      const trigger = envTarget.previousElementSibling;
      trigger.click();
      document.getElementById('envTargetOptions').children[index].click();
    };
    envTarget.previousElementSibling.scrollIntoView({block:'center',behavior:'instant'});
    window.measurePanel = () => [
      envTarget.previousElementSibling.getBoundingClientRect().top,
      envPanel.offsetHeight, envTarget.closest('.main').scrollTop
    ];
    window.beforeSwitch = measurePanel();
    window.scanning = true;
    pickInstance(1);
  `);
  assert.deepEqual(await evaluate('measurePanel()'), await evaluate('beforeSwitch'));
  assert.equal(await evaluate(`envPanel.ariaBusy === 'true' && envFill.disabled && envDetails.inert &&
    getComputedStyle(envProgress).visibility === 'visible' && !envDirectHint.hidden &&
    envOverview.children.length === 2 && document.activeElement === envTarget.previousElementSibling`),true);
  await evaluate("pickInstance(2); pickInstance(3); window.scanning=false; comparison.target='1'; comparison.name='实例 1'; update(snapshot)");
  assert.equal(await evaluate("envTarget.value==='1' && !envPanel.hasAttribute('aria-busy') && !envDetails.inert && envOverview.textContent.includes('实例 1') && !envFill.disabled"),true);
  assert.deepEqual(await evaluate('measurePanel()'),await evaluate('beforeSwitch'));
  await evaluate('window.previousWrites=writes.length; pickInstance(3)');
  assert.equal(await evaluate("writes.length===previousWrites && !envPanel.hasAttribute('aria-busy')"),true);
  await send('Emulation.setDeviceMetricsOverride',{width:380,height:750,deviceScaleFactor:1,mobile:false});
  await evaluate("comparison.diff.blocked='退出游戏'; update(snapshot)");
  assert.equal(await evaluate('envFill.disabled'), true);
  await evaluate("comparison.diff.blocked=null; update(snapshot)");
  await evaluate('envFill.click()');
  assert.equal(await evaluate("modalText.textContent.includes('test/mods') && modalText.textContent.includes('modmenu.jar')"),true);
  assert.equal(await evaluate("['Modrinth / project','CurseForge / 123','unmatched','来源不可用','local.jar · 房主直传','SHA-512 eeee'].every(s=>modalText.textContent.includes(s)) && modalOk.textContent.includes('接受直传')"),true);
  await evaluate('modalCancel.click(); envFill.click()');
  assert.equal(await evaluate("!writes.some(r=>r.url.endsWith('/install'))"),true);
  await evaluate('modalOk.click()');
  assert.equal(await evaluate("writes.some(r=>r.url.endsWith('/install') && r.body.confirmed && r.body.acceptDirect && r.body.token==='plan' && r.body.peer==='guest')"),true);
  await evaluate('envShare.click()');
  assert.equal(await evaluate("envPanel.hidden && writes.some(r=>r.body.share===false)"),true);
  await evaluate("update({running:false})");
  assert.equal(await evaluate("!envOverview.textContent && !envDetails.textContent"),true);
  assert.equal(await evaluate("envShare.click(); !envBody.inert && !envWaiting.hidden && envPanel.hidden && envRefresh.hidden"),true);
  console.log('PASS narrow room UI, escaped peer, retained details, blocked install, preview/cancel/confirm, opt out, leave');
});

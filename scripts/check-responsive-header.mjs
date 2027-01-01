import fs from 'node:fs';
import path from 'node:path';
import { withPickerFixture } from './picker-fixture.mjs';
import { messages } from '../public/messages.js';
import assert from 'node:assert/strict';

const root=path.resolve(import.meta.dirname,'../public');
const source=fs.readFileSync(path.join(root,'index.html'),'utf8');
const app=fs.readFileSync(path.join(root,'app.js'),'utf8');
assert.doesNotMatch(source+app,/launcherVersionChip/);
assert.doesNotMatch(source, /id="launcherQQGroup"/);
const aboutPage=source.match(/id="aboutDialog"[^>]*>([\s\S]*?)<\/dialog>/)[1];
const links=[...aboutPage.matchAll(/data-open-url="([^"]+)"/g)].map(m=>m[1]);
assert.deepEqual(links,[
  'https://www.peacefulecolauncher.com/',
  'https://github.com/Xiu-Tian/Peaceful-Eco-Launcher',
  'https://afdian.com/a/EMOCHAN',
  'https://qm.qq.com/q/XLyOh9QbeA'
]);
for(const author of ['emochan','f1xsky']){
  const avatar='assets/author-'+author+'.svg';
  assert.ok(aboutPage.includes(avatar) && fs.existsSync(path.join(root,avatar)));
}
// Isolate the real CSS and markup. Do not load the production scripts or remote assets.
const html=source.replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi,'').replace(/<link\b[^>]*>/gi,'')
  .replace(/<meta http-equiv="Content-Security-Policy"[^>]*>/i,'<meta http-equiv="Content-Security-Policy" content="default-src \'none\'; style-src \'unsafe-inline\'; img-src data:">')
  .replace('class="pre-boot"','');
const css=[...source.matchAll(/<link rel="stylesheet" href="([^"]+)"/g)].map(([,f])=>fs.readFileSync(path.join(root,f),'utf8')).join('\n');
const labels='.steam-topnav>.steam-tab>span:not(.task-dot),#crumbCurrent,#launcherAbout,#launcherFeedbackTop';
const probe=`((lang,texts) => {
const about=document.getElementById('launcherAbout');
const root=document.documentElement;
root.lang=lang;
document.querySelectorAll('${labels}').forEach((el,i)=>{ el.textContent=texts[i]; });
const expectedAbout=lang==='en-US'?'About':lang==='zh-TW'?'關於':'关于';
const wall=document.getElementById('btnWall');
const results=[];
let lightGeometry;
for(const choice of ['classic-light','classic-dark','liquid-light','liquid-dark','crystal']) {
 const [family,theme='light']=choice.split('-');
 const crystal=family==='crystal';
 Object.assign(root.dataset,{themeFamily:family,themeStyle:crystal?'liquid':family,theme});
 if (crystal) root.dataset.crystalGlass='desktop'; else delete root.dataset.crystalGlass;
 wall.hidden=crystal;
 const bar=document.querySelector('.topbar').getBoundingClientRect(),nav=document.querySelector('.steam-topnav').getBoundingClientRect(),actions=document.querySelector('.top-actions').getBoundingClientRect();
 const tabs=[...document.querySelectorAll('.steam-topnav>.steam-tab')];
 const buttons=tabs.map(x=>x.getBoundingClientRect());
 const aligned=tabs.every((tab,i)=>{
   const icon=tab.querySelector('svg').getBoundingClientRect();
   const label=tab.querySelector('span:not(.task-dot)');
   const text=label.getBoundingClientRect(), box=buttons[i];
   const offset=(icon.left+(text.width ? text.right : icon.right)-box.left-box.right)/2;
   if (!text.width) return icon.width>0 && tab.hasAttribute('aria-label') && Math.abs(offset)<0.1;
   const font=getComputedStyle(label);
   return Math.abs(offset+1)<0.1 && font.fontSize==='14px' && font.fontWeight==='600';
 });
 const rect=about.getBoundingClientRect();
 const plain=()=>{
   const css=getComputedStyle(about);
   return css.backgroundColor==='rgba(0, 0, 0, 0)' && css.backgroundImage==='none' &&
     css.borderWidth==='0px' && css.boxShadow==='none';
 };
 const normal=plain();
 about.dataset.pressed='true';
 const pressed=plain();
 delete about.dataset.pressed;
 const controls=[...document.querySelectorAll('.top-actions button:not([hidden])')].map(el=>el.getBoundingClientRect());
 const reachable=controls.every((b,i)=>b.width>0 && b.height>0 && b.left>=(controls[i-1]?.right??actions.left)-1 && b.right<=actions.right+1);
 const geometry=[...buttons,rect,actions].map(b=>[b.x,b.y,b.width,b.height]);
 if(choice==='liquid-light') lightGeometry=JSON.stringify(geometry);
 const stable=!crystal || (!wall.getClientRects().length && JSON.stringify(geometry)===lightGeometry);
 const style=getComputedStyle(document.querySelector('.topbar'));
 const corners=['TopLeft','TopRight','BottomRight','BottomLeft'].map(side=>style['border'+side+'Radius']);
 if (!parseFloat(corners[0]) || new Set(corners).size!==1) throw Error(choice+' header corners: '+corners);
 results.push({lang,choice,width:innerWidth,dpr:devicePixelRatio,height:bar.height,normal,pressed,aboutWidth:rect.width,overflow:buttons.at(-1).right-nav.right,
   aligned,stable,reachable,ok:reachable && stable && aligned && rect.width>=32 && normal && pressed && !about.children.length && about.innerText===expectedAbout &&
   Math.abs(nav.top+nav.height/2-actions.top-actions.height/2)<3 && nav.right<=actions.left+1 && actions.right<=bar.right+1 && buttons.every(b=>b.left>=nav.left-1 && b.right<=nav.right+1)});
}
return results;
})`;
const cases=[
  // Compact icon rails, and the widths where labels or wider tab padding return.
  [824,640,1],[924,640,1],[1024,720,1],[1084,720,1],[1113,720,1],[1130,720,1],
  [1144,688,1],[1200,720,1],[1275,720,1],[1366,768,1],[1384,888,1],
  [1920,1080,1],[1920,1080,1.5],[2560,1440,1],[2560,1440,1.25],[2560,1440,1.5],
  [2560,1440,2],[3840,2160,1.5],[3840,2160,2],[3840,2160,3],
];
let count=0;
await withPickerFixture(html.replace('</head>',()=>'<style>'+css+'</style></head>'), async ({send,evaluate})=>{
  // The launcher normally unlocks the app after startup. Crystal deliberately
  // hides its text during the scan, so measure the interactive header instead.
  await evaluate("document.getElementById('startupLock').hidden=true;document.getElementById('appRoot').inert=false");
  // Exercise the production handlers without opening a browser on the test machine.
  const navigation=app.match(/const aboutDialog[\s\S]*?(?=const gameCrashDialog)/)[0];
  const transitions=app.match(/const secondaryExits[\s\S]*?(?=window.PelDialogs)/)[0];
  const external=app.match(/async function openExternalLink[\s\S]*?\n\}, true\);/)[0];
  const result=await evaluate(`(() => {
    const $=selector=>document.querySelector(selector);
    const calls=[];
    ${transitions}
    const api=(path,{url})=>calls.push([path,url]);
    ${navigation}
    ${external}
    $('#launcherAbout').click();
    const opened=aboutDialog.matches(':modal');
    const enter=getComputedStyle(aboutDialog).animationName;
    aboutDialog.querySelectorAll('[data-open-url]').forEach(button=>button.click());
    $('#aboutClose').click();
    return [opened,enter,getComputedStyle(aboutDialog).animationName,calls];
  })()`);
  assert.deepEqual(result,[true,'pel-dialog-enter','pel-secondary-panel-exit',links.map(url=>['/api/open-url',url])]);
  await new Promise(resolve=>setTimeout(resolve,220));
  assert.equal(await evaluate("document.getElementById('aboutDialog').open"),false);
  const original=await evaluate(`[...document.querySelectorAll('${labels}')].map(el=>el.textContent)`);
  assert.ok(original.includes('关于'));
  const locales=['zh-CN','zh-TW','en-US'].map((lang,i)=>[lang,original.map(s=>i?messages.get(s)[i-1]:s)]);
  for(const [w,h,scale] of cases){
    const width=Math.floor(w/scale)-24,height=Math.min(640,Math.floor(h/scale)-48);
    await send('Emulation.setDeviceMetricsOverride',{width,height,deviceScaleFactor:scale,mobile:false});
    const rows=await evaluate(`${JSON.stringify(locales)}.flatMap(args=>${probe}(...args))`);
    assert.equal(rows.length,15);
    const failures=rows.filter(r=>!r.ok || r.width!==width || Math.abs(r.dpr-scale)>0.001);
    if(failures.length) throw Error(JSON.stringify({screen:[w,h],scale,failures}));
    count+=rows.length;console.log('PASS '+w+'×'+h+' @ '+scale*100+'%: '+rows[0].width+' CSS px');
  }
});
console.log('PASS '+count+' header layouts');

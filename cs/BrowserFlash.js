// Runs in the untrusted browser only. No native messaging, local paths or
// network proxy. An actual game element (not 4399's 10px probe) is required.
(() => {
  'use strict';
  const site = /^(?:www\.)?4399\.com$/i;
  const gamePage = /^\/flash\/(?:\d+(?:_\d+)?|swf(?:_unilogin)?)\.html?$/i;
  const frameHost = /^s[a-z0-9-]*\.4399\.com$/i;
  const child = window !== top;
  if (!/^https?:$/.test(location.protocol) || location.port) return;
  if (child) {
    if (parent !== top || !frameHost.test(location.hostname) || !location.pathname.startsWith('/4399swf/') ||
        !/^https?:\/\/(?:www\.)?4399\.com$/i.test(location.ancestorOrigins?.[0])) return;
  } else if (!site.test(location.hostname) || !gamePage.test(location.pathname)) return;

  const runtime = 'https://pel-ruffle.invalid/';
  const request = name => fetch(runtime + name, {credentials:'omit', cache:'no-store', referrerPolicy:'no-referrer'});
  const isH5 = () => Number(window.isHTML5) === 1;
  const missingPlugin = frame => {
    const url = new URL(frame.src, location.href);
    return url.origin === location.origin && /^\/loadimg\/(?:blockflashtip(?:_id\d+)?|noInstallFlashIE)\.html?$/i.test(url.pathname);
  };

  // The site may replace the whole player with a missing-plugin notice after
  // its own probe times out. Restore only this slot, never unrelated frames.
  function keepSlot(element) {
    if (child) return;
    const restore = () => {
      if (isH5()) return watch.disconnect();
      if (!element.isConnected) {
        const tip = document.querySelector('#swfdiv iframe#flash22');
        if (tip && missingPlugin(tip)) tip.replaceWith(element);
      }
      const duplicate = document.querySelector('#addiv iframe#flash22');
      if (duplicate && missingPlugin(duplicate)) duplicate.remove();
    };
    const watch = new MutationObserver(restore);
    restore();
    watch.observe(document.documentElement, {subtree:true, childList:true});
    setTimeout(() => watch.disconnect(), 10000);
  }

  if (!child) window.addEventListener('message', event => {
    if (event.data !== 'pel:ruffle-game-frame' || isH5()) return;
    const frame = document.querySelector('#swfdiv iframe#flash22, iframe#gameobj');
    if (!frame || frame.contentWindow !== event.source) return;
    const url = new URL(frame.src);
    if (url.origin === event.origin && frameHost.test(url.hostname) && url.pathname.startsWith('/4399swf/'))
      keepSlot(frame);
  });

  function movie(element) {
    if (element.closest('#testflashplayer, #addiv, #loadingdiv') || /^testplayer/i.test(element.id)) return;
    const outer = element.closest('object') || element;
    const embed = outer.querySelector('embed') || element;
    const param = key => outer.querySelector('param[name="' + key + '" i]')?.value ||
      embed.getAttribute(key) || outer.getAttribute(key);
    const src = param('movie') || outer.getAttribute('data') || embed.getAttribute('src');
    if (!src) return;
    let url;
    try { url = new URL(src, document.baseURI); } catch { return; }
    if (!/^https?:$/.test(url.protocol) || url.port || url.username || url.password ||
        !/(^|\.)4399\.com$/i.test(url.hostname) || !/\.swf$/i.test(url.pathname)) return;
    const width = param('width') || '100%', height = param('height') || '100%';
    if ([width,height].some(value => !value.includes('%') && parseFloat(value) < 100)) return;
    return {outer, width, height, url:url.href, parameters:param('flashvars') || '',
      allowNetworking:param('allowNetworking')?.toLowerCase() === 'none' ? 'none' : 'internal'};
  }

  async function source(game) {
    const url = new URL(game.url);
    const path = url.hostname + url.pathname;
    if (child || location.origin !== 'https://www.4399.com' || url.protocol !== 'https:' || url.search ||
        !/^s[a-z0-9-]+\.4399\.com\/4399swf\/upload_swf\//.test(path)) return {url:game.url};
    // Prefer ordinary browser access. A network-level CORS failure can fall
    // back to the CDN's own Flash policy, never an HTTP refusal or login.
    let response;
    try { response = await fetch(game.url, {credentials:'omit', redirect:'error'}); }
    catch { response = await request('movie/' + path); }
    if (!response.ok) throw Error('Game unavailable');
    return {data:await response.arrayBuffer(), swfFileName:url.pathname.split('/').pop(),
      base:new URL('.', url).href};
  }

  async function play(game) {
    const response = await request('detect');
    if (!response.ok || await response.text() !== 'available' || isH5()) return;
    if (child) parent.postMessage('pel:ruffle-game-frame', location.ancestorOrigins[0]);
    window.RufflePlayer = window.RufflePlayer || {};
    window.RufflePlayer.config = { polyfills:false, publicPath:runtime, allowScriptAccess:false };
    await new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.crossOrigin = 'anonymous';
      script.src = runtime + 'ruffle.js';
      script.onload = resolve;
      script.onerror = reject;
      (document.head || document.documentElement).append(script);
    });
    if (isH5()) return;
    // The site's plugin test can replace the player container several times
    // during the first second. Disconnecting a live Ruffle element destroys
    // its WASM instance, so wait for the final placeholder before mounting.
    if (!child) {
      if (document.readyState === 'loading')
        await new Promise(done => document.addEventListener('DOMContentLoaded', done, {once:true}));
      await new Promise(done => setTimeout(done, 1250));
    }
    if (isH5()) return;
    const player = window.RufflePlayer.newest().createPlayer();
    const length = value => /^\d+%$/.test(value) ? value : /^\d+$/.test(value) ? value + 'px' : '100%';
    player.style.width = length(game.width);
    player.style.height = length(game.height);
    player.style.maxWidth = '100%';
    player.id = game.outer.id;
    const slot = game.outer.isConnected ? game.outer : document.querySelector('#swfdiv iframe#flash22');
    if (!slot || (slot !== game.outer && !missingPlugin(slot))) throw Error('Missing player');
    slot.replaceWith(player);
    keepSlot(player);
    await player.ruffle().load({
      ...await source(game), parameters:game.parameters, allowNetworking:game.allowNetworking,
      allowScriptAccess:false, openUrlMode:'deny', autoplay:'auto',
    });
    await request('ready');
  }

  function scan() {
    if (isH5() || document.querySelector('ruffle-player,ruffle-object,ruffle-embed')) return observer.disconnect();
    const selector = child ? 'object,embed' :
      '#game object,#game embed,object#flashgame,embed#flashgame1,object#gameobj,embed#gameobj_em';
    for (const element of document.querySelectorAll(selector)) {
      const game = movie(element);
      if (!game) continue;
      observer.disconnect();
      void play(game).catch(() => request('unsupported').catch(() => {}));
      return;
    }
  }
  const observer = new MutationObserver(scan);
  observer.observe(document, {subtree:true, childList:true, attributes:true, attributeFilter:['src','data','value']});
  scan();
  window.addEventListener('pagehide', () => observer.disconnect(), {once:true});
})();

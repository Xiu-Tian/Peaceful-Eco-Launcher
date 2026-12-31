// First lobby visit only. The native bridge pins and caches the GitHub pack;
// no audio URLs or filesystem paths come from the room or the WebView.
const endpoint = '/api/multiplayer/landlord-audio';
const cues = ['select','deselect','deal','play','pass','tick','bomb','rocket','plane','win','lose','call'];
const bytes = value => Uint8Array.fromBase64 ? Uint8Array.fromBase64(value) : Uint8Array.from(atob(value), c => c.charCodeAt(0));
const classicSongs = [
  ['bgm_welcome','lobby','大厅'], ['bgm_normal','normal','对局'],
  ['bgm_warning','tense','残局 1'], ['bgm_warning2','tense','残局 2'],
].map(([id,type,label]) => ({id,type,name:'经典斗地主 · ' + label, classic:true}));
const cardNames = ['3','4','5','6','7','8','9','10','J','Q','K','A','2','joker_small','joker_big'];
const patterns = {
  三带一:'type_trio_single', 三带二:'type_trio_pair', 四带二:'type_four_two', 四带两对:'type_four_twopair',
  顺子:'type_straight', 连对:'type_pairstraight', 飞机:'type_plane', 飞机带单:'type_plane',
  飞机带对:'type_plane', 炸弹:'type_bomb', 火箭:'type_rocket',
};
const bidLines = {叫地主:'bid_call', 不叫:'bid_nocall', 抢地主:'bid_grab', 不抢:'bid_nograb'};
const effectAliases = {deselect:'click', tick:'countdown', rocket:'bomb', pass:'click', call:'click'};
const effectLevels = {turn:0.28, countdown:0.35, warning:0.35, click:0.5, win:0.6, lose:0.6, bomb:0.65, plane:0.65};

function category(name) {
  if (/激烈|tense|bgm_warning/i.test(name)) return 'tense';
  if (/胜利|勝利|win/i.test(name)) return 'win';
  if (/失败|失敗|lose/i.test(name)) return 'lose';
  return /游戏中|遊戲中|大厅|大廳|lobby|bgm_welcome/i.test(name) ? 'lobby' : 'normal';
}

function announcedPlay(kind, cards) {
  const prefix = {单张:'single', 对子:'pair', 三张:'trio'}[kind];
  if (!prefix) return patterns[kind];
  const id = cards[0];
  return prefix + '_' + cardNames[id >= 52 ? id - 39 : Math.floor(id / 4)];
}

export function createTableAudio(root, api, getHomeMusic) {
  const el = selector => root.querySelector(selector);
  const join = el('#landlordJoin'), details = el('.ddz-install'), progress = el('progress');
  const effects = el('#ddzEffects'), music = el('#ddzMusic'), speak = el('#ddzSpeak');
  const listen = el('#ddzListen'), voice = el('#ddzVoice');
  const lobby = root.closest('#gameLobby'), mixer = el('#ddzMixer'), files = el('#ddzFiles');
  const toggles = [el('#ddzSound'), el('#ddzLobbySound')];
  const title = el('#ddzTrack'), retry = el('#ddzRetry');
  const track = new Audio();
  const sources = new Set();
  let classic, classicLoading, classicFailed = false;
  let context, buffers, current, pausedHome, scene, ready, checking, lastSelect = -Infinity;
  let library = [], local = [], builtIn = [], loading, playing, finished;
  const failed = new Set(), last = new Map();
  const setting = input => 'pel.landlord.' + input.id;
  function save(input, value) {
    try { localStorage.setItem(setting(input), value); } catch { /* Session settings still work. */ }
  }

  function notice(label, suffix = '') {
    details.hidden = !label;
    details.querySelector('span').replaceChildren(document.createTextNode(label), document.createTextNode(suffix));
  }

  function unlock() {
    if (!context && window.AudioContext) context = new AudioContext();
    if (context?.state === 'suspended') void context.resume().catch(() => {});
  }

  function loadClassic() {
    if (classicLoading) return classicLoading;
    notice('正在下载牌桌资源…');
    progress.hidden = false;
    progress.removeAttribute('value');
    retry.hidden = true;
    classicFailed = false;
    classicLoading = api(endpoint, {action:'classic'}, 60000, ({received,total}) => {
      if (total > 0) progress.value = Math.floor(received * 100 / total);
    }).then(async info => {
      const pack = info?.ready && JSON.parse(info.data);
      if (pack?.version !== 1 || !pack.voices?.male?.bid_call || !pack.voices?.female?.bid_call ||
          !pack.effects?.deal || !classicSongs.every(t => pack.music?.[t.id])) throw Error('Invalid pack');
      unlock();
      if (context) {
        const entries = await Promise.all(Object.entries(pack.effects).map(async ([key, data]) =>
          [key, await context.decodeAudioData(bytes(data).buffer).catch(() => null)]));
        buffers = Object.fromEntries(entries);
        speak.parentElement.hidden = listen.parentElement.hidden = voice.parentElement.hidden = false;
      }
      classic = pack;
      notice('');
      join.textContent = '加入牌桌';
    }).catch(error => {
      // Only old native bridges need the separate v2 effects/music flow.
      if (error.message === '无效的斗地主资源操作。') { notice(''); return; }
      classicFailed = true;
      retry.hidden = false;
      retry.textContent = '重新下载';
      notice('语音包下载失败，可静音游戏或在声音设置中重试。');
    }).finally(() => { progress.hidden = true; });
    return classicLoading;
  }

  async function prepare(state) {
    if (lobby.hidden) return;
    update(state);
    if (classicFailed) classicLoading = null;
    await loadClassic();
    if (lobby.hidden || classicFailed) return;
    void prepareMusic();
    if (classic) return;
    if (checking || current || join.disabled) return checking;
    checking = api(endpoint, { action:'status' }, 8000).then(info => {
      ready = info.ready;
      if (join.disabled) return;
      join.textContent = ready ? '加入牌桌' : '下载并加入';
      notice(ready ? '' : '首次下载牌桌音效', ready ? '' : ' · ' + Math.round(info.bytes / 1024) + ' KB');
    }).catch(() => { ready = false; }).finally(() => { checking = null; });
    return checking;
  }

  async function ensure() {
    // Resume on the actual click, not after waiting for a network request.
    unlock();
    try {
      await loadClassic();
      if (classicFailed) return true;
      if (classic) { void prepareMusic(); return true; }
      if (checking) await checking;
      let info = ready ? await api(endpoint, { action:'load' }, 10000) : null;
      if (!info?.ready) {
        progress.hidden = false;
        progress.removeAttribute('value');
        notice('正在下载牌桌资源…');
        info = await api(endpoint, { action:'install' }, 75000, ({received,total}) => {
          if (total > 0) progress.value = Math.floor(received * 100 / total);
        });
      }
      if (!info?.ready || !info.data) throw Error('Missing pack');
      if (!buffers) {
        const pack = JSON.parse(new TextDecoder().decode(bytes(info.data)));
        if (pack.version !== 2 || !cues.every(name => pack.effects?.[name]))
          throw Error('Invalid pack');
        const decoded = context ? await Promise.all(cues.map(async name =>
          [name, await context.decodeAudioData(bytes(pack.effects[name]).buffer)])) : [];
        buffers = Object.fromEntries(decoded);
      }
      ready = true;
      notice('');
      join.textContent = '加入牌桌';
      return true;
    } catch (error) {
      ready = false;
      join.textContent = '重新下载';
      notice('牌桌资源加载失败', error.message ? ' · ' + error.message : '');
      return false;
    } finally { progress.hidden = true; }
  }

  function cue(name) {
    if (classic) name = effectAliases[name] || name;
    if (!buffers?.[name] || !+effects.value || !current || document.hidden) return;
    if (name === 'select' || name === 'deselect' || name === 'click') {
      const time = performance.now();
      if (time - lastSelect < 45) return;
      lastSelect = time;
    }
    playBuffer(buffers[name], classic ? effectLevels[name] ?? 1 : 1);
  }

  function playBuffer(buffer, level) {
    const source = context.createBufferSource(), gain = context.createGain();
    source.buffer = buffer;
    gain.gain.value = level * +effects.value / 100;
    source.connect(gain).connect(context.destination);
    sources.add(source);
    source.onended = () => sources.delete(source);
    source.start();
    return source;
  }

  // One interruptible line per channel. A later move also cancels any pending
  // MP3 decode and the trailing “last card” warning from the previous move.
  const decoded = new Map();
  const calls = {toggle:speak}, chat = {toggle:listen};
  function cancel(channel) {
    channel.line = null;
    channel.source?.stop();
    channel.source = null;
  }

  function voiceAt(seat) {
    return current?.voices?.[seat] || (seat === current?.me && voice.value ? +voice.value : seat === 1 ? 2 : 1);
  }

  async function say(channel, gender, ...line) {
    cancel(channel);
    if (!classic || !context || !channel.toggle.checked || !+effects.value || document.hidden || lobby.hidden) return;
    channel.line = line;
    const group = gender === 2 ? 'female' : 'male';
    for (const key of line) {
      const data = classic.voices[group][key];
      if (!data) continue;
      const id = group + '/' + key;
      if (!decoded.has(id)) decoded.set(id, context.decodeAudioData(bytes(data).buffer).catch(() => null));
      const buffer = await decoded.get(id);
      if (!buffer || channel.line !== line || document.hidden || lobby.hidden) return;
      const source = channel.source = playBuffer(buffer, gender === 2 ? 1 : 0.8);
      await new Promise(done => source.addEventListener('ended', done, {once:true}));
      if (channel.line !== line) return;
      channel.source = null;
    }
  }

  for (const channel of [calls,chat]) {
    const input = channel.toggle;
    try { input.checked = localStorage.getItem(setting(input)) !== 'false'; } catch { input.checked = true; }
    input.onchange = () => {
      save(input, String(input.checked));
      if (!input.checked) cancel(channel);
      else if (input === speak) void say(calls, +voice.value, 'bid_call');
    };
  }

  async function prepareMusic() {
    await loadClassic();
    if (classicFailed || loading || builtIn.length || !+music.value || lobby.hidden) return;
    retry.hidden = true;
    failed.clear();
    if (classic) builtIn = classicSongs;
    // Keep the game playable when only the optional soundtrack is unavailable.
    loading = Promise.all([
      api('/api/multiplayer/landlord-music', {}, 10000).then(info => {
        local = info.tracks.filter(t => /^[^\\/:]+[.](mp3|wav|m4a|aac|ogg|opus|flac|webm)$/i.test(t.name))
          .map(t => ({ ...t, type:category(t.name),
            url:'https://pel-music.local/' + encodeURIComponent('斗地主') + '/' + encodeURIComponent(t.name) }));
      }).catch(() => { local = []; }),
      !classic && api(endpoint, { action:'music' }, 75000, ({received,total}) => {
        if (!playing && total > 0) title.replaceChildren(document.createTextNode('正在下载配乐…'),
          document.createTextNode(' ' + Math.floor(received * 100 / total) + '%'));
      }).then(info => {
        if (!info.ready || !info.tracks?.length) throw Error('Missing music');
        builtIn = info.tracks.map(t => ({ ...t, type:category(t.name), packed:true }));
      }).catch(() => { retry.hidden = false; }),
    ]);
    await loading;
    loading = null;
    if (!playing) { title.textContent = ''; playMusic(); }
  }

  function silenceMusic() {
    playing = null;
    title.textContent = '';
    track.onended = track.onerror = track.onplaying = null;
    track.pause();
    if (track.src) {
      if (track.src.startsWith('blob:')) URL.revokeObjectURL(track.src);
      track.removeAttribute('src');
      track.load();
    }
  }

  function resumeHome() {
    const home = pausedHome;
    pausedHome = null;
    if (home?.paused) void home.play().catch(() => {});
  }

  // The three "游戏中" tracks form one rotation shared by the lobby and bid/play.
  // Advance only on actual playback, not on each poll or cancelled load.
  function playlist() {
    for (const list of [library, local, builtIn]) {
      const candidates = list.filter(t => !failed.has(t.id));
      const exact = candidates.filter(t => t.type === scene);
      if (exact.length) return exact;
      if (scene === 'normal' || scene === 'lobby') {
        const shared = candidates.filter(t => t.type === 'normal' || t.type === 'lobby');
        if (shared.length) return shared;
      }
    }
    return [];
  }

  function nextTrack() {
    const pool = [...new Map(playlist().map(t => [t.id, t])).values()];
    if (!pool.length) return null;
    const key = 'pel.landlord.last.' + (scene === 'normal' ? 'lobby' : scene);
    let id = last.get(key);
    if (!id) try { id = localStorage.getItem(key); } catch {}
    return { ...pool[(pool.findIndex(t => t.id === id) + 1) % pool.length], key };
  }

  function fail(item) {
    if (playing !== item) return;
    failed.add(item.id);
    silenceMusic();
    if (item.packed) retry.hidden = false;
    playMusic();
  }

  function enabled() {
    return scene && !lobby.hidden && +music.value && !document.hidden;
  }

  // If the runtime requires a fresh user gesture after a long download,
  // retry on the next interaction instead of discarding a valid track.
  function resumeBlocked() {
    if (classic && context?.state === 'suspended') unlock();
    if (playing && track.paused && !track.ended) startTrack(playing);
  }
  root.addEventListener('click', resumeBlocked);

  function startTrack(item) {
    if (!enabled() || playing !== item || !track.src) return;
    const home = getHomeMusic?.();
    if (home && !home.paused) { pausedHome = home; home.pause(); }
    track.volume = +music.value / 100;
    void track.play().catch(error => {
      if (error.name === 'AbortError' || playing !== item) return;
      if (error.name === 'NotAllowedError') { resumeHome(); return; }
      fail(item);
    });
  }

  async function playMusic() {
    if (!enabled()) {
      track.pause();
      if (!scene || !+music.value) resumeHome();
      return;
    }
    if (finished) return;
    if (playing) { if (track.paused) startTrack(playing); return; }
    const item = nextTrack();
    if (!item) {
      // Don't start home music over the last card and result jingle.
      if (!classic || (scene !== 'win' && scene !== 'lose')) resumeHome();
      return;
    }
    playing = item;
    let file = item.file;
    if (item.classic) {
      file = new Blob([bytes(classic.music[item.id])], {type:'audio/mpeg'});
    } else if (item.packed) {
      try {
        const reply = await api(endpoint, { action:'track:' + item.name }, 10000);
        if (playing !== item) return;
        if (!reply.ready || !reply.data) throw Error('Missing track');
        file = new Blob([bytes(reply.data)], {type:'audio/mpeg'});
      } catch { fail(item); return; }
    }
    track.onplaying = () => {
      if (playing !== item) return;
      last.set(item.key, item.id);
      if (!item.file) try { localStorage.setItem(item.key, item.id); } catch {}
      const labels = { lobby:'游戏中', tense:'激烈', win:'胜利', lose:'失败' };
      title.textContent = item.packed ? '小旭音乐 · ' + labels[item.type] + ' ' + item.name.match(/\d+/)[0] : item.name;
    };
    track.onerror = () => fail(item);
    track.onended = () => {
      if (playing !== item) return;
      silenceMusic();
      // Result music is a one-shot; don't restart a lone custom song on every poll.
      finished = scene === 'win' || scene === 'lose' || nextTrack()?.id === item.id;
      if (!finished) playMusic();
    };
    track.loop = !!item.classic && item.type !== 'tense';
    track.src = item.url || URL.createObjectURL(file);
    startTrack(item);
  }

  function setMixer(open) {
    mixer.hidden = !open;
    for (const toggle of toggles) toggle.setAttribute('aria-expanded', String(open));
  }
  for (const toggle of toggles) toggle.onclick = () => setMixer(mixer.hidden);
  retry.onclick = () => {
    if (classicFailed) classicLoading = null;
    builtIn = [];
    void prepareMusic();
  };
  for (const input of [effects,music]) {
    try { input.value = localStorage.getItem(setting(input)) ?? input.value; } catch {}
    const paint = () => { input.nextElementSibling.value = input.value + '%'; };
    paint();
    input.oninput = () => {
      paint();
      save(input, input.value);
      if (input === music) {
        track.volume = +input.value / 100;
        if (+input.value && retry.hidden) void prepareMusic();
        playMusic();
      }
      if (input === effects && !+input.value) stopEffects();
    };
  }
  effects.onchange = () => cue('select');
  el('#ddzPick').onclick = () => files.click();
  function setLibrary(items) {
    library = items;
    failed.clear();
    finished = false;
    el('#ddzReset').hidden = !library.length;
    silenceMusic();
    playMusic();
  }
  files.onchange = () => {
    if (!files.files.length) return;
    setLibrary([...files.files].map(file => ({
      file, name:file.name, id:file.name + ':' + file.size, type:category(file.name),
    })));
    files.value = '';
  };
  el('#ddzReset').onclick = () => setLibrary([]);

  function stopEffects() {
    cancel(calls);
    cancel(chat);
    for (const source of sources) source.stop();
  }

  function stop() {
    current = null;
    scene = null;
    stopEffects();
    silenceMusic();
    resumeHome();
    setMixer(false);
  }

  // State polls repeat every ~550ms. Only audible changes should retrigger sounds.
  function update(s) {
    if (lobby.hidden) { stop(); return; }
    const prev = current;
    current = s?.me >= 0 ? s : null;
    const parent = current ? el('.ddz-board') : root;
    if (mixer.parentElement !== parent) {
      setMixer(false);
      (current ? el('.ddz-top') : el('.ddz-cover')).after(mixer);
    }
    const same = current && prev && prev.id === s.id && prev.me === s.me;
    if (prev && !same) stopEffects();
    const over = current?.phase === 'over';
    const won = over && (s.winner === s.landlord) === (s.me === s.landlord);
    const next = !current || s.phase === 'waiting' ? 'lobby' : over ? (won ? 'win' : 'lose') :
      s.phase === 'play' && s.counts.some(n => n <= 2) ? 'tense' : 'normal';
    if (scene !== next) {
      scene = next;
      finished = false;
      silenceMusic();
      playMusic();
    }
    if (!current) return;
    if (s.error === 'invalid') cue('error');
    if (!over && s.turn === s.me && s.seconds > 0 && s.seconds <= 5 && prev?.seconds !== s.seconds) cue('tick');
    if (same && prev.revision === s.revision) return;
    if (s.phase === 'bid' && (!same || prev.phase !== 'bid' || (s.bids.every(b => !b) && prev.bids.some(Boolean)))) {
      stopEffects();
      cue('deal');
      if (same && prev.phase === 'bid' && prev.bids.filter(Boolean).length === 2)
        void say(calls, voiceAt(prev.turn), 'bid_nocall');
    } else if (same && prev.phase === 'bid') {
      const bid = s.bids[prev.turn];
      if (bid && bid !== prev.bids[prev.turn]) {
        cue(bid === '不叫' || bid === '不抢' ? 'pass' : 'call');
        const n = s.bids.filter(b => b === '抢地主').length;
        void say(calls, voiceAt(prev.turn), bidLines[bid] + (bid === '抢地主' && n > 1 ? n : ''));
      }
    } else if (same && (s.phase === 'play' || over) && prev.phase === 'play') {
      const left = s.counts[s.leader];
      if (s.previous?.length && left < prev.counts[s.leader]) {
        const alert = left === 1 || left === 2;
        const sound = {炸弹:'bomb', 火箭:'rocket', 顺子:'straight', 连对:'straight'}[s.kind];
        if (s.kind?.startsWith('飞机')) cue('plane');
        else cue(!classic && sound === 'straight' ? 'play' : sound || 'play');
        if (alert) cue('warning');
        void say(calls, voiceAt(s.leader), announcedPlay(s.kind, s.previous), alert ? 'last' + left : null);
      } else if (!over && s.turn !== prev.turn && (s.passes || !s.previous)) {
        cue('pass');
        const gender = voiceAt((s.turn + 2) % 3);
        const choices = ['pass_guo', 'pass_buyao', gender === 2 ? 'pass_yaobuqi' : 'pass'];
        void say(calls, gender, choices[Math.floor(Math.random() * choices.length)]);
      }
      if (over) {
        if (s.winner === s.landlord && s.counts.every((n, i) => i === s.landlord || n === 17)) cue('spring');
        if (!playing) cue(scene);
      }
    }
    if (!over && same && s.turn === s.me && (s.turn !== prev.turn || s.phase !== prev.phase)) cue('turn');
  }
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) stopEffects();
    playMusic();
  });
  return { prepare, ensure, update, stop, cue, setMixer,
    get hasClassic() { return !!classic && !!context; },
    phrase: (gender, name) => say(chat, gender, name),
  };
}

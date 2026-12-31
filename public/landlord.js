import { createTableAudio } from './landlord-audio.js';

const ranks = ['3','4','5','6','7','8','9','10','J','Q','K','A','2','小','大'];
const suits = ['♠','♥','♣','♦'];
const errors = {
  full: '本桌已满，请等下一局。', changed: '牌局已更新，请重新操作。',
  invalid: '牌型不对或没有压过上家，请重新选牌。', pass: '没有能压过的牌，可以不出。',
  cooldown: '请稍后再发语音。',
};
const disconnected = '未能连接牌桌，请确认房主也使用了支持斗地主的版本。';

function node(tag, text, cls) {
  const el = document.createElement(tag);
  if (text != null) el.textContent = text;
  if (cls) el.className = cls;
  if (tag === 'button') el.type = 'button';
  return el;
}

function card(id, selectable = false) {
  const joker = id >= 52;
  const rank = ranks[joker ? id - 39 : Math.floor(id / 4)];
  const suit = joker ? '王' : suits[id % 4];
  const el = node(selectable ? 'button' : 'span', null, 'ddz-card');
  el.classList.toggle('red', id % 2 === 1);
  el.append(node('b', rank), node('i', suit));
  if (!joker) el.translate = false;
  if (selectable) {
    el.dataset.card = id;
    el.setAttribute('aria-label', joker ? rank + suit : suit + rank);
    el.setAttribute('aria-pressed', 'false');
  }
  return el;
}

function seatNames(s, members) {
  // The member list is not in seating order and may arrive after the deal.
  return s.players.map((number, seat) => {
    if (seat === s.me || number <= 0 || !Array.isArray(members)) return '';
    const value = members.find(m => m?.tableNumber === number && !m.isSelf)?.hostname;
    if (typeof value !== 'string') return '';
    const name = value.replace(/[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]/g, '').trim();
    return name === '未知主机' ? '' : name;
  });
}

function player(s, i) {
  if (i === s.me) return node('b', '你');
  const number = s.players[i], hostname = s.names[i];
  const name = node('b', null, 'ddz-player');
  if (!number) {
    name.append(s.phase === 'waiting' ? '空位' : '电脑', node('small', ' ' + (i + 1)));
    return name;
  }
  name.dataset.seat = i;
  if (hostname) {
    const text = node('span', hostname, 'ddz-hostname');
    text.translate = false;
    text.title = hostname;
    name.append(text);
    if (number === 1) name.append(node('small', '房主'));
    else if (s.names.some((other, seat) => seat !== i && other === hostname))
      name.append(node('small', '#' + (i + 1)));
  } else name.textContent = number === 1 ? '房主' : '好友';
  return name;
}

function action(command, label, primary = false, value) {
  const btn = node('button', label, 'btn ' + (primary ? 'primary' : 'secondary'));
  btn.dataset.action = command;
  if (value != null) btn.dataset.value = value;
  return btn;
}

// Stable wire order: send just the index, never a file, path or free text.
const phrases = [
  ['hello','大家好，很高兴见到各位！'],
  ['hurry_up','快点吧，我等得花儿都谢了！'],
  ['nice_play','你的牌打得太好了！'],
  ['good_game','和你合作真是太愉快了！'],
  ['dont_leave','不要走，决战到天亮！'],
  ['mm_or_gg','你是妹妹还是哥哥？'],
  ['be_friends','我们交个朋友吧，能告诉我你的联系方式吗？'],
  ['stop_arguing','不要吵了，有什么好吵的，专心玩游戏吧！'],
  ['disconnected','又断线了，网络怎么这么差啊！'],
  ['brb','各位，真不好意思，我要离开一会儿。'],
  ['leaving','下次再玩吧，我要走了。'],
  ['goodbye','再见了，我会想念大家的！'],
];

function createTableChat(root, audio, send) {
  const el = id => root.querySelector('#ddz' + id);
  const open = el('Chat'), panel = el('ChatPanel'), status = el('ChatStatus'), list = el('Phrases');
  const bubble = el('Bubble'), voice = el('Voice'), picker = el('ChatVoice'), listen = el('Listen');
  const key = 'pel.landlord.ddzVoice';
  let seat, last = 0, bubbleTimer, cooldown, sending = false, queue = [];
  try { if (localStorage.getItem(key) === '2') voice.value = '2'; } catch {}
  picker.value = voice.value;
  phrases.forEach(([,text], index) => {
    const button = node('button', text);
    button.dataset.phrase = index;
    button.translate = false;
    list.append(button);
  });

  function toggle(show, focus = false) {
    panel.hidden = !show;
    open.setAttribute('aria-expanded', String(show));
    if (show) {
      audio.setMixer(false);
      list.scrollTop = 0;
      el('ChatClose').focus({preventScroll:true});
    } else if (focus) open.focus({preventScroll:true});
  }
  open.onclick = () => toggle(panel.hidden);
  el('ChatClose').onclick = () => toggle(false, true);
  root.addEventListener('keydown', event => {
    if (event.key !== 'Escape' || panel.hidden) return;
    event.stopPropagation();
    toggle(false, true);
  });
  root.addEventListener('click', event => {
    if (!panel.hidden && !panel.contains(event.target) && !open.contains(event.target)) toggle(false);
  });

  function controls(busy) {
    sending = busy;
    voice.disabled = picker.disabled = busy;
    const supported = !!seat?.voices;
    status.textContent = !supported ? '请房主更新启动器后再发语音。' : cooldown ? errors.cooldown : '';
    for (const button of list.children) button.disabled = busy || !supported || !!cooldown;
  }
  voice.onchange = picker.onchange = event => {
    voice.value = picker.value = event.target.value;
    try { localStorage.setItem(key, voice.value); } catch {}
    if (seat?.voices) void send('voice', {value:+voice.value});
  };
  list.onclick = event => {
    const button = event.target.closest('[data-phrase]');
    if (!button || button.disabled || sending) return;
    void send('chat', {value:+button.dataset.phrase});
  };
  function hideBubble() {
    clearTimeout(bubbleTimer);
    bubble.hidden = true;
  }
  function clearPhrases() {
    queue = [];
    hideBubble();
  }
  listen.addEventListener('change', clearPhrases);
  document.addEventListener('visibilitychange', () => { if (document.hidden) clearPhrases(); });

  // Multiple players can speak in the same poll. Play them in order, dropping
  // stale lines rather than building an ever-growing backlog during a game.
  async function playPhrases(batch) {
    while (batch === queue && batch.length) {
      const {from,sound,index,at} = batch[0];
      if (performance.now() - at < 5000 && seat && !document.hidden) {
        const [name,text] = phrases[index];
        hideBubble();
        bubble.replaceChildren(player(seat, from), '：', node('span', text));
        bubble.hidden = false;
        bubbleTimer = setTimeout(hideBubble, 3700);
        await audio.phrase(sound, name);
      }
      batch.shift();
    }
  }
  function stop() {
    clearPhrases();
    toggle(false);
    clearTimeout(cooldown);
    cooldown = null;
    seat = null;
    last = 0;
  }
  function update(s) {
    const sameSeat = seat && s?.me >= 0 && s.id === seat.id && s.me === seat.me;
    if (!sameSeat && seat) stop();
    open.hidden = !audio.hasClassic || !(s?.me >= 0);
    if (open.hidden) return;
    seat = s;
    const gender = s.voices?.[s.me];
    if (gender === 1 || gender === 2) picker.value = voice.value = String(gender);
    if (!sameSeat) controls(sending);
    // Chat doesn't advance the deal revision. Ignore old lines on joining or
    // reopening the game, and consume muted lines without replaying them later.
    for (const row of Array.isArray(s.chats) ? s.chats : []) {
      if (!Array.isArray(row) || !row.every(Number.isInteger)) continue;
      const [seq, from, sound, index] = row;
      if (row.length !== 4 || seq <= last || from < 0 || from > 2 || !phrases[index]) continue;
      last = seq;
      if (!sameSeat || document.hidden) continue;
      if (from === s.me) {
        toggle(false, !panel.hidden);
        clearTimeout(cooldown);
        cooldown = setTimeout(() => { cooldown = null; controls(sending); }, 3000);
        controls(sending);
      }
      if (!listen.checked && from !== s.me) continue;
      if (queue.length >= 3) queue.splice(1, 1);
      queue.push({from,sound,index,at:performance.now()});
      if (queue.length === 1) void playPhrases(queue);
    }
  }
  return { update, stop, controls, get gender() { return audio.hasClassic ? +voice.value : 0; } };
}

export function createLandlord(root, api, connected, getHomeMusic, getMembers = () => []) {
  const find = name => root.querySelector('.ddz-' + name);
  const lobby = root.closest('#gameLobby');
  const hand = find('hand'), actions = find('actions'), note = find('note');
  const join = root.querySelector('#landlordJoin');
  const desks = root.querySelector('#ddzDesks'), deskList = root.querySelector('#ddzDeskList');
  const newDesk = root.querySelector('#ddzNewDesk'), deskInfo = root.querySelector('#ddzDeskInfo');
  const deskCount = root.querySelector('#ddzDeskCount'), deskEmpty = root.querySelector('#ddzDeskEmpty');
  const audio = createTableAudio(root, api, getHomeMusic);
  const chat = createTableChat(root, audio, send);
  const selected = new Set();
  let state, hint = 0, timer, polling, busy = false, sweep;
  const request = (action, extra) => api('/api/multiplayer/landlord', {
    id: state?.id, revision: state?.revision, action, ...extra,
  }, 8500);

  function showDesks(show) {
    desks.hidden = !show;
    find('intro').hidden = show;
    find('online-intro').hidden = !show;
  }

  function deskLabel(number, count) {
    const title = node('b', '牌桌');
    title.append(' #' + number);
    const occupancy = node('span', '真人');
    occupancy.append(' ' + count + '/3');
    return [title, occupancy];
  }

  function renderDesks(s) {
    const available = s.online && Array.isArray(s.desks);
    showDesks(available);
    if (!available) return; // A pre-multi-table host still accepts quick join.
    const rows = s.desks;
    newDesk.disabled = rows.length >= 85;
    if (deskCount.textContent !== String(rows.length)) deskCount.textContent = rows.length;
    deskEmpty.hidden = !!rows.length;
    if (!rows.length && !deskEmpty.dataset.empty) {
      deskEmpty.textContent = '还没有牌桌，开一桌等好友吧。';
      deskEmpty.dataset.empty = '1';
    }
    // Keep the same buttons across refreshes: diff only seats and status,
    // preserving keyboard focus, pointer targets and the list's scroll position.
    const old = new Map([...deskList.children].map(btn => [+btn.dataset.desk, btn]));
    for (const [number, count, phase] of rows) {
      let btn = old.get(number);
      old.delete(number);
      if (!btn) {
        btn = node('button', null, 'ddz-desk');
        btn.dataset.desk = number;
        const next = [...deskList.children].find(el => +el.dataset.desk > number);
        deskList.insertBefore(btn, next ?? null);
      }
      const key = count + ':' + phase;
      if (btn.dataset.status === key) continue;
      btn.dataset.status = key;
      btn.disabled = count >= 3;
      const status = node('span', ['等待中','进行中','已结束'][phase], 'ddz-desk-state');
      if (btn.disabled) status.append(' · ', node('span', '已满'));
      btn.replaceChildren(...deskLabel(number, count), status);
    }
    for (const btn of old.values()) btn.remove();
  }

  function select(ids) {
    selected.clear();
    ids.forEach(c => selected.add(c));
    for (const el of hand.children) {
      const pressed = String(selected.has(+el.dataset.card));
      if (el.getAttribute('aria-pressed') !== pressed) el.setAttribute('aria-pressed', pressed);
    }
    const play = actions.querySelector('[data-action="play"]');
    if (play) play.disabled = !selected.size;
  }

  // Rebuild from the original selection, so dragging back retracts the range
  // and a fast swipe still includes cards between two pointer events.
  function sweepTo(index) {
    if (index === sweep.end) return;
    sweep.end = index;
    const { start, cards, before } = sweep;
    const remove = before.has(cards[start].id);
    const next = new Set(before);
    for (let i = Math.min(start, index); i <= Math.max(start, index); i++) {
      if (remove) next.delete(cards[i].id);
      else next.add(cards[i].id);
    }
    audio.cue(next.size > selected.size ? 'select' : 'deselect');
    select(next);
  }

  function track(event) {
    if (!sweep || sweep.pointer !== event.pointerId) return;
    if (Math.hypot(event.clientX - sweep.x, event.clientY - sweep.y) < 5) {
      sweepTo(sweep.start);
      return;
    }
    const { cards } = sweep;
    let closest = 0, row = Infinity, column = Infinity;
    for (const [index, c] of cards.entries()) {
      const dy = Math.abs(event.clientY - c.y), dx = Math.abs(event.clientX - c.x);
      if (dy < row || (dy === row && dx < column)) {
        closest = index;
        row = dy;
        column = dx;
      }
    }
    if (closest !== sweep.start) hand.dataset.sweeping = '';
    sweepTo(closest);
  }

  function endSweep(cancel = false) {
    if (!sweep) return;
    const { pointer, before } = sweep;
    sweep = null;
    delete hand.dataset.sweeping;
    if (hand.hasPointerCapture(pointer)) hand.releasePointerCapture(pointer);
    if (cancel) select(before);
  }

  hand.addEventListener('pointerdown', event => {
    const target = event.target.closest('[data-card]');
    if (!target || hand.inert || busy || sweep || !event.isPrimary || event.button !== 0) return;
    // Use the resting rows, not the animated position of the raised cards.
    const bounds = hand.getBoundingClientRect();
    const cards = [...hand.children].map(el => ({
      id: +el.dataset.card, x: bounds.left + el.offsetLeft + el.offsetWidth / 2,
      y: bounds.top + el.offsetTop + el.offsetHeight / 2,
    }));
    const start = cards.findIndex(c => c.id === +target.dataset.card);
    hand.setPointerCapture(event.pointerId);
    sweep = { pointer:event.pointerId, x:event.clientX, y:event.clientY, cards, start, before:new Set(selected) };
    note.textContent = '';
    sweepTo(start);
  });
  hand.addEventListener('pointermove', track);
  hand.addEventListener('pointerup', event => {
    if (sweep?.pointer !== event.pointerId) return;
    track(event);
    endSweep();
  });
  for (const type of ['pointercancel','lostpointercapture']) hand.addEventListener(type, event => {
    if (sweep?.pointer === event.pointerId && event.target === hand) endSweep(true);
  });
  hand.addEventListener('contextmenu', event => event.preventDefault());
  window.addEventListener('blur', () => endSweep(true));
  window.addEventListener('resize', () => endSweep(true));

  function render(s) {
    const changed = state?.revision !== s.revision || state?.id !== s.id || state?.me !== s.me;
    const seated = s.me >= 0;
    if (seated) {
      s = {...s, names:seatNames(s, s.online ? getMembers() : [])};
      // Refresh only labels, not the cards, hint or drag selection, when the
      // five-second room poll catches up between two table moves.
      if (!changed && s.names.some((name, i) => name !== state.names[i])) {
        for (const label of root.querySelectorAll('.ddz-player[data-seat]'))
          label.replaceWith(player(s, Number(label.dataset.seat)));
      }
    }
    state = s;
    find('cover').hidden = seated;
    find('board').hidden = !seated;
    audio.update(s);
    if (!lobby.hidden) chat.update(s);
    if (changed) {
      endSweep();
      hint = 0;
      note.textContent = '';
      select([]);
    }
    if (s.error) note.textContent = errors[s.error] || errors.changed;
    if (s.hint) select(s.hint);
    if (!seated) {
      if (changed) hand.replaceChildren();
      renderDesks(s);
      if (s.error === 'full' && Array.isArray(s.desks)) note.textContent = '本桌已满，请选择其他牌桌。';
      else if (!s.open && !Array.isArray(s.desks)) note.textContent = errors.full;
      return;
    }
    if (!changed) {
      const clock = find('clock');
      if (clock) clock.textContent = s.seconds + 's';
      return;
    }
    const waiting = s.phase === 'waiting', over = s.phase === 'over', bidding = s.phase === 'bid';
    const mine = s.turn === s.me;
    showDesks(false);
    deskInfo.hidden = !(s.online && s.desk > 0);
    if (!deskInfo.hidden) deskInfo.replaceChildren(...deskLabel(s.desk, s.players.filter(Boolean).length));
    find('mode').textContent = s.online ? '同房对战' : '单人练习';
    const call = s.landlord >= 0 ? '抢地主' : '叫地主';
    const seat = i => {
      const box = node('div', null, 'ddz-seat');
      if (!over && s.turn === i) box.classList.add('turn');
      box.append(player(s, i));
      if (!waiting) {
        if (bidding) box.append(node('span', s.bids[i] || '—'));
        else box.append(node('span', i === s.landlord ? '地主' : '农民', i === s.landlord ? 'ddz-gold' : ''));
        box.append(node('strong', '▥ ' + s.counts[i]));
        if (s.passes === 1 && i === (s.leader + 1) % 3) box.append(node('span', '不出'));
      }
      return box;
    };
    const bottom = node('div', null, 'ddz-bottom');
    if (s.bottom.length) bottom.append(...s.bottom.map(c => card(c)));
    else for (let i = 0; i < 3; i++) bottom.append(node('span', '✦', 'ddz-back'));
    find('seats').replaceChildren(seat((s.me + 2) % 3), bottom, seat((s.me + 1) % 3));
    const trick = find('trick');
    trick.replaceChildren();
    if (waiting) {
      trick.append(node('strong', '等待好友入座'), node('span', '开局后，空位由电脑补齐。'));
    } else if (over) {
      const won = (s.winner === s.landlord) === (s.me === s.landlord);
      trick.append(node('strong', won ? '本局胜利' : '本局落败'));
    } else if (bidding) trick.append(node('strong', call), node('span', '无人叫地主则重新发牌。'));
    else if (!s.previous) trick.append(node('strong', '自由出牌'));
    if (s.previous) {
      const line = node('div');
      line.append(player(s, s.leader), ' · ', node('span', s.kind));
      const cards = node('div', null, 'ddz-last');
      cards.append(...s.previous.map(c => card(c)));
      trick.append(line, cards);
    }
    const self = find('self');
    self.replaceChildren(seat(s.me));
    if (!waiting && !over) {
      const prompt = node('div', null, 'ddz-prompt');
      if (mine) {
        if (!bidding) prompt.append(node('span', '按住滑动可多选', 'ddz-mode'));
        prompt.append(node('b', bidding ? call : '轮到你出牌'));
      }
      else prompt.append(player(s, s.turn), node('span', '思考中…'));
      if (s.players[s.turn]) prompt.append(node('span', s.seconds + 's', 'ddz-clock'));
      self.append(prompt);
    }
    hand.replaceChildren(...s.hand.map(c => card(c, true)));
    hand.hidden = waiting;
    hand.inert = !mine || s.phase !== 'play';
    actions.replaceChildren();
    if (waiting || over) actions.append(action('start', over ? '再来一局' : '开始对局', true));
    else if (bidding) {
      actions.append(action('bid', s.landlord >= 0 ? '不抢' : '不叫', false, 0), action('bid', call, true, 1));
      for (const btn of actions.children) btn.disabled = !mine;
    } else {
      actions.append(action('pass', '不出'), action('hint', '出牌提示'), action('clear', '重选'), action('play', '出牌', true));
      for (const btn of actions.children)
        btn.disabled = !mine || (btn.dataset.action === 'pass' && !s.previous) || btn.dataset.action === 'play';
    }
  }

  async function poll() {
    clearTimeout(timer);
    if (lobby.hidden || busy || polling) return polling;
    polling = request('poll').then(s => {
      if (lobby.hidden) return;
      if (note.textContent === disconnected) note.textContent = '';
      render(s);
    }).catch(() => { if (!lobby.hidden) note.textContent = disconnected; });
    await polling;
    polling = null;
    schedule();
  }

  function schedule() {
    clearTimeout(timer);
    if (lobby.hidden || busy || polling) return;
    const seated = state?.me >= 0;
    if (!seated && !connected() && !state?.online) return;
    timer = setTimeout(poll, !seated ? 2500 : state.phase === 'waiting' || state.phase === 'over' ? 1100 : 550);
  }

  async function send(command, extra) {
    if (busy) return;
    busy = join.disabled = true;
    chat.controls(true);
    clearTimeout(timer);
    const version = state?.revision;
    const room = state?.id;
    const seat = state?.me;
    note.textContent = '';
    try {
      if (polling) await polling;
      if (command === 'join') {
        if (!await audio.ensure() || lobby.hidden) return;
        const fresh = await request('poll');
        if (lobby.hidden) return;
        if (fresh.me >= 0) { render(fresh); return; }
        if (extra?.desk && (fresh.id !== room || !fresh.online || !Array.isArray(fresh.desks))) {
          render(fresh);
          note.textContent = '房间已切换，请重新选择牌桌。';
          return;
        }
        if (connected() && !fresh.online) throw Error('Room unavailable');
        const s = await request('join', { id:fresh.id, revision:fresh.revision, desk:extra?.desk ?? 0, value:chat.gender });
        render(s);
        if (s.me >= 0 && !s.online && s.phase === 'waiting') render(await request('start'));
      } else if (room !== state.id || seat !== state.me) {
        note.textContent = errors.changed;
      } else if (['leave','voice','chat'].includes(command) || version === state.revision) {
        render(await request(command, extra));
      }
    } catch {
      note.textContent = disconnected;
    } finally {
      busy = join.disabled = false;
      chat.controls(false);
      schedule();
    }
  }

  root.addEventListener('click', event => {
    const btn = event.target.closest('button');
    if (!btn || busy || btn.disabled || sweep) return;
    if (btn.dataset.desk != null) {
      void send('join', { desk:Number(btn.dataset.desk) });
      return;
    }
    if (btn.dataset.card != null) {
      // Pointer selection already ran on press. Keep keyboard/AT activation.
      if (event.detail || hand.inert) return;
      const c = Number(btn.dataset.card);
      audio.cue(selected.has(c) ? 'deselect' : 'select');
      select(selected.has(c) ? [...selected].filter(v => v !== c) : [...selected, c]);
      note.textContent = '';
      return;
    }
    const command = btn.dataset.action;
    if (command === 'clear') { if (selected.size) audio.cue('deselect'); select([]); note.textContent = ''; }
    else if (command) void send(command, {
      value: command === 'hint' ? hint++ : Number(btn.dataset.value || 0),
      cards: command === 'play' ? [...selected] : [],
    });
  });
  new MutationObserver(() => {
    if (lobby.hidden) { endSweep(true); chat.stop(); audio.stop(); }
    schedule();
  }).observe(lobby, { attributes:true, attributeFilter:['hidden'] });
  function prepare() {
    if (lobby.hidden) return;
    if (connected() && !state) showDesks(true);
    const audioReady = audio.prepare(state).then(() => { if (!lobby.hidden) chat.update(state); });
    return connected() || state?.online || state?.me >= 0 ? Promise.all([audioReady, poll()]) : audioReady;
  }
  return { prepare, join: () => send('join') };
}

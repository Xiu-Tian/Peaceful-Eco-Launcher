import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

const sources = [];
class Context {
  currentTime = 10;
  destination = {};
  createGain() { return { gain: { value: 1 }, connect() {} }; }
  createBufferSource() {
    const source = { connect() {}, disconnect() {}, stop() {}, start(...args) { this.started = args; } };
    sources.push(source);
    return source;
  }
  async decodeAudioData(duration) { return { duration }; }
  async resume() {}
}
class Element extends EventTarget {
  dataset = {};
  volume = 0.7;
  paused = true;
  src = '';
  pause() { this.paused = true; }
  async play() { this.paused = false; }
  load() {}
  removeAttribute() { this.src = ''; }
}
const sandbox = {
  EventTarget, Event, AudioContext: Context, setInterval, clearInterval,
  fetch: async url => ({ ok: true, arrayBuffer: async () => url === 'first' ? 30 : 40 }),
};
const playerSource = readFileSync(new URL('../public/gapless-player.js', import.meta.url), 'utf8');
runInNewContext(playerSource, sandbox);
const player = new sandbox.PelGaplessPlayer(new Element());
player.setGaplessEnabled(true);
player.src = 'first';
player.load();
await player.play();
assert.deepEqual(sources[0].started, [10, 0]);
await player.prepareNext('second', 'second');
assert.deepEqual(sources[1].started, [40], 'next starts exactly at the first buffer boundary');
let transitions = 0;
player.addEventListener('gaplesstransition', () => transitions++);
player.context.currentTime = 40;
sources[0].onended();
assert.equal(transitions, 1);
assert.equal(player.src, 'second');
assert.equal(player.duration, 40);
player.context.currentTime = 45;
assert.equal(player.currentTime, 5);
player.pause();
assert.equal(player.currentTime, 5);
await player.play();
assert.deepEqual(sources[2].started, [45, 5]);
player.pause();
console.log('PASS: gapless scheduling, transition, pause and resume');

// A manual seek stops both scheduled nodes. It must not replay the old buffer
// or wait for the stopped node's onended callback to advance the playlist.
const tick = () => new Promise(resolve => setImmediate(resolve));
let ended = 0;
player.addEventListener('ended', () => ended++);
await player.play();
await player.prepareNext('first', 'first');
player.currentTime = player.duration * .999;
await tick();
assert.equal(player.src, 'second');
assert.equal(player.currentTime, 39.96);
assert.equal(ended, 0);
const oldEnd = player.node.onended;
const prepared = player.next.buffer;
player.currentTime = player.duration;
await tick();
assert.equal(player.src, 'first', 'seeking to the end should advance once');
assert.equal(player.buffer, prepared, 'reuse the decoded next track');
assert.deepEqual(player.node.started, [45, 0]);
oldEnd();
assert.equal(transitions, 2);
assert.equal(ended, 0);
player.currentTime = player.duration;
await tick();
assert.equal(ended, 1, 'no preloaded track: notify the playlist once');
assert.equal(player.paused, true);
player.currentTime = 0;
player.currentTime = player.duration;
assert.equal(player.paused, true);
assert.equal(ended, 1, 'seeking while paused must not start the playlist');
console.log('PASS: near-end and exact-end seeks, prepared buffer handoff, stale callbacks and paused seek');

// Exercise the real range handlers and playlist decisions with the same fake
// audio clock. No network, media files or user settings are involved.
const app = readFileSync(new URL('../public/app.js', import.meta.url), 'utf8');
const section = (start, end) => {
  const from = app.indexOf(start), to = app.indexOf(end, from);
  assert.ok(from >= 0 && to > from, start);
  return app.slice(from, to);
};
const seek = Object.assign(new EventTarget(), { style: { setProperty() {} } });
const elapsed = {};
const ui = {
  audio: player, window: new EventTarget(), $: selector => selector === '#homeMusicElapsed' ? elapsed : seek, homeMusicPendingRestore: null,
  homeMusicSelectionRevision: 0, homeMusicIndex: 0, homeMusicNextPlan: null,
  homeMusicMode: 'sequence', homeMusicShufflePlayed: new Set(), homeMusicTrackKey: track => track, HOME_MUSIC_TRACKS: ['first', 'second', 'third'],
  paintHomeMusicPlayback() {}, rememberHomeMusicState() {},
  selectHomeMusicTrack(index, autoplay) {
    assert.equal(autoplay, true);
    ui.homeMusicIndex = index;
    ui.homeMusicSelectionRevision++;
    player.src = ui.HOME_MUSIC_TRACKS[index];
    void player.play();
  },
};
runInNewContext(section('function formatMusicTime(', 'function readHomeMusicState(')
  + section('function planHomeMusicNextTrack(', 'function prefetchHomeMusicNextTrack(')
  + section('function nextHomeMusicTrack(', 'function initHomeMusic(')
  + section("audio.addEventListener('ended'", "audio.addEventListener('error'")
  + section("const seekControl = $('#homeMusicSeek')", "$('#homeMusicVolume').addEventListener"), ui);
const pointer = name => Object.assign(new Event(name), { button: 0, pointerId: 1 });
const toEnd = async (drag = false) => {
  seek.dispatchEvent(pointer('pointerdown'));
  if (drag) {
    seek.value = '500';
    seek.dispatchEvent(new Event('input'));
    await tick();
    assert.equal(player.currentTime, 0, 'dragging must wait for release');
    assert.equal(elapsed.textContent, '0:20', 'preview the dragged position on the 40s track');
  }
  seek.value = '1000';
  seek.dispatchEvent(new Event('input'));
  ui.window.dispatchEvent(pointer('pointerup'));
  seek.dispatchEvent(new Event('change'));
  await tick();
};
await player.play();
await toEnd();
assert.equal(player.src, 'second');
await toEnd(true);
assert.equal(player.src, 'third', 'the same position on a new track is a new seek');
await toEnd();
assert.equal(player.src, 'first', 'sequence wraps once');
ui.homeMusicMode = 'shuffle';
const planned = ui.planHomeMusicNextTrack().index;
await toEnd();
assert.equal(ui.homeMusicIndex, planned);
const shuffle = {
  ...ui, homeMusicShufflePlayed: new Set(), homeMusicIndex: 0, homeMusicNextPlan: null,
  getHomeMusicAudio: () => null, resetHomeMusicAudio() {}, paintHomeMusicTrack() {},
  Math: Object.assign(Object.create(Math), { random: () => 0 }),
};
runInNewContext(section('function planHomeMusicNextTrack(', 'function initHomeMusic('), shuffle);
const advance = () => {
  const plan = shuffle.planHomeMusicNextTrack();
  assert.equal(shuffle.planHomeMusicNextTrack(), plan);
  shuffle.nextHomeMusicTrack();
  assert.equal(shuffle.homeMusicIndex, plan.index);
  return shuffle.HOME_MUSIC_TRACKS[plan.index];
};
for (const size of [1, 2, 3, 5, 20]) {
  shuffle.HOME_MUSIC_TRACKS = Array.from({ length: size }, (_, i) => String(i));
  shuffle.homeMusicShufflePlayed.clear();
  shuffle.selectHomeMusicTrack(0, true);
  let last = '0';
  for (let round = 0; round < 30; round++) {
    const played = round ? [] : ['0'];
    shuffle.Math.random = () => round % 2 ? 0.999 : 0;
    while (played.length < size) {
      const song = advance();
      assert.notEqual(song, undefined);
      if (size > 1) assert.notEqual(song, last);
      played.push(song);
      last = song;
    }
    assert.equal(new Set(played).size, size);
    if (size === 5 && round === 1) assert.notDeepEqual(played, shuffle.HOME_MUSIC_TRACKS);
  }
}
shuffle.HOME_MUSIC_TRACKS = ['a','b','c','d'];
shuffle.homeMusicShufflePlayed.clear();
shuffle.Math.random = () => 0;
shuffle.selectHomeMusicTrack(0, true);
assert.equal(shuffle.planHomeMusicNextTrack().index, 1);
shuffle.selectHomeMusicTrack(2, true);
assert.equal(advance(), 'b', 'cancelled prefetch remains eligible');
shuffle.HOME_MUSIC_TRACKS = ['b','a','c','d'];
shuffle.homeMusicIndex = 0;
assert.equal(advance(), 'd', 'reordering preserves played identities');
shuffle.HOME_MUSIC_TRACKS = ['d','a'];
shuffle.homeMusicIndex = 0;
assert.equal(advance(), 'a', 'shrinking the playlist always yields a valid song');
console.log('PASS: 150 shuffle rounds, cancelled prefetch, reorder and shrink');
ui.homeMusicMode = 'repeat-one';
const beforeRepeat = ended;
await toEnd();
assert.equal(ended, beforeRepeat + 1);
assert.equal(ui.homeMusicIndex, planned);
assert.equal(player.currentTime, 0);
assert.equal(player.paused, false);
ui.homeMusicMode = 'sequence';
seek.dispatchEvent(pointer('pointerdown'));
seek.value = '1000';
seek.dispatchEvent(new Event('input'));
player.node.onended();
await tick();
ui.window.dispatchEvent(pointer('pointerup'));
seek.dispatchEvent(new Event('change'));
await tick();
assert.equal(ui.homeMusicIndex, (planned + 1) % 3, 'a drag must not skip the new track after natural playback ends');
seek.value = '1000';
seek.dispatchEvent(new Event('input'));
seek.dispatchEvent(new Event('change'));
await tick();
assert.equal(ui.homeMusicIndex, (planned + 2) % 3, 'keyboard seek to end advances once');
player.pause();
ui.homeMusicPendingRestore = {currentTime:52, duration:196};
seek.value = '500';
seek.dispatchEvent(new Event('input'));
seek.dispatchEvent(new Event('change'));
assert.equal(elapsed.textContent, '1:38', 'keyboard preview uses the restored duration');
assert.equal(ui.homeMusicPendingRestore.currentTime, 98);
console.log('PASS: consecutive clicks, drag across track change, keyboard, sequence wrap, shuffle and repeat-one');

// Drive the existing playback timer and audio clock independently. A cached
// track URL must not turn into a second full PCM buffer at playback start.
const requested = [];
let resolveSlow;
const clock = {
  EventTarget, Event, AudioContext: Context, setInterval: callback => callback, clearInterval() {},
  fetch: async url => {
    requested.push(url);
    return { ok: url !== 'broken', arrayBuffer: async () => {
      if (url === 'slow') return new Promise(resolve => { resolveSlow = resolve; });
      return url === 'long' ? 180 : 120;
    } };
  },
};
runInNewContext(playerSource, clock);
const long = new clock.PelGaplessPlayer(new Element());
long.setGaplessEnabled(true);
long.src = 'long';
await long.play();
await long.prepareNext('next', 'next');
long.context.currentTime = 159;
long.timer();
await tick();
assert.deepEqual(requested, ['long'], 'do not even fetch the cached audio before the decode window');
assert.equal(long.next, null);
long.context.currentTime = 160;
long.timer();
long.timer();
await tick();
assert.deepEqual(requested, ['long', 'next'], 'the final 30 seconds trigger exactly one decode');
assert.deepEqual(long.nextNode.started, [190], 'schedule against the original track boundary');
long.pause();
long.currentTime = 20;
assert.equal(long.next, null, 'seeking back while paused releases the decoded buffer');
assert.equal(long.nextNode, null);
await long.play();
assert.deepEqual(requested, ['long', 'next']);
long.currentTime = 170;
await tick();
assert.deepEqual(requested, ['long', 'next', 'next'], 'seek into the window decodes without waiting for a tick');
assert.deepEqual(long.nextNode.started, [170]);
long.currentTime = 5;
await tick();
assert.equal(long.next, null);
long.cancelNext();
long.currentTime = 155;
await tick();
assert.equal(requested.length, 3, 'cancelled plans cannot restart');
console.log('PASS: long tracks defer decoding, skip duplicate ticks, release on rewind and reschedule on seek');

const stale = long.prepareNext('slow', 'slow');
await tick();
await long.prepareNext('replacement', 'replacement');
resolveSlow(10);
await stale;
assert.equal(long.next.key, 'replacement', 'late decode cannot overwrite a replacement');
long.pause();
long.currentTime = long.duration;
await long.play();
assert.equal(long.currentTime, 0);
assert.equal(long.next, null, 'replaying from the start releases the second buffer');
long.src = 'long';
await long.play();
long.currentTime = 170;
await tick();
assert.equal(long.next, null, 'switching source forgets a deferred plan');
long.currentTime = 0;
await tick();
await long.prepareNext('broken', 'broken');
long.context.currentTime += 151;
long.timer();
await tick();
long.timer();
await tick();
assert.equal(requested.filter(url => url === 'broken').length, 1, 'failed preloads must not retry on each tick');
let ordinaryEnds = 0;
long.addEventListener('ended', () => ordinaryEnds++);
long.node.onended();
assert.equal(ordinaryEnds, 1, 'failed preload leaves ordinary playlist advancement intact');
console.log('PASS: stale preparation, source replacement and ordinary fallback after deferred decode failure');

// Use fake local URLs and a manual clock: no actual media, network, or wait.
let idle;
clock.setTimeout = (fn, delay) => {
  assert.equal(delay, 120000);
  assert.equal(idle, undefined);
  return idle = fn;
};
clock.clearTimeout = fn => { assert.equal(fn, idle); idle = undefined; };
const cached = new clock.PelGaplessPlayer(new Element());
cached.setGaplessEnabled(true);
cached.src = 'https://pel-music.local/current';
await cached.play();
cached.context.currentTime += 100;
await cached.prepareNext('https://pel-music.local/next', 'next');
assert.ok(cached.nextNode);
cached.pause();
const reads = requested.length;
await cached.play();
assert.equal(idle, undefined);
assert.equal(requested.length, reads, 'short pauses keep both buffers');
cached.pause();
const expire = idle;
idle = undefined;
expire();
assert.equal(cached.buffer, null);
assert.equal(cached.loading, null);
assert.equal(cached.next, null);
assert.equal(cached.duration, 120);
assert.equal(cached.currentTime, 100);
cached.currentTime = 105;
await cached.play();
await tick();
assert.equal(requested.length, reads + 2);
assert.deepEqual(cached.node.started, [110, 105]);
assert.deepEqual(cached.nextNode.started, [125]);
cached.pause();
cached.src = 'remote';
assert.equal(idle, undefined, 'changing track cancels the old timer');
assert.equal(cached.duration, 0);
await cached.play();
cached.pause();
assert.equal(idle, undefined, 'a remote track must not require a second download');
console.log('PASS: long local pause releases PCM, keeps seek position and restores gapless scheduling');

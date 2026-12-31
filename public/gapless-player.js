// Optional Web Audio transport. Decode ahead and schedule adjacent buffers on
// the same audio clock; the normal HTML audio element remains the fallback.
globalThis.PelGaplessPlayer = class PelGaplessPlayer extends EventTarget {
  constructor(element) {
    super();
    this.element = element;
    this.dataset = element.dataset;
    this.enabled = false;
    this.context = null;
    this.buffer = null;
    this.next = null;
    this.node = null;
    this.nextNode = null;
    this.offset = 0;
    this.stopped = true;
    this.url = '';
    this.generation = 0;
    this.nextPlan = null;
    this.timer = 0;
    this.idleTimer = 0;
    this.savedDuration = 0;
    for (const name of ['play', 'playing', 'pause', 'ended', 'error', 'waiting',
      'loadedmetadata', 'timeupdate', 'volumechange']) {
      element.addEventListener(name, () => { if (!this.enabled) this.emit(name); });
    }
  }
  emit(name) { this.dispatchEvent(new Event(name)); }
  get gaplessEnabled() { return this.enabled; }
  setGaplessEnabled(value) {
    value = Boolean(value && (globalThis.AudioContext || globalThis.webkitAudioContext));
    if (value === this.enabled) return;
    this.pause();
    this.cancelIdleRelease();
    this.enabled = value;
    this.generation++;
    this.cancelNext();
    this.buffer = null;
    this.savedDuration = 0;
    this.offset = 0;
    this.url = '';
    this.loading = null;
  }
  get src() { return this.enabled ? this.url : this.element.src; }
  set src(value) {
    if (!this.enabled) { this.element.src = value; return; }
    this.pause();
    this.cancelIdleRelease();
    this.url = value;
    this.cancelNext();
    this.buffer = null;
    this.savedDuration = 0;
    this.offset = 0;
    this.loading = null;
    this.generation++;
  }
  get paused() { return this.enabled ? this.stopped : this.element.paused; }
  get duration() { return this.enabled ? (this.buffer?.duration || this.savedDuration) : this.element.duration; }
  get error() { return this.enabled ? null : this.element.error; }
  get readyState() { return this.enabled ? (this.buffer ? 4 : 0) : this.element.readyState; }
  get volume() { return this.element.volume; }
  set volume(value) {
    this.element.volume = value;
    if (this.gain) this.gain.gain.value = value;
  }
  get currentTime() {
    if (!this.enabled) return this.element.currentTime;
    return this.stopped ? this.offset : Math.min(this.duration, this.offset + Math.max(0, this.context.currentTime - this.started));
  }
  set currentTime(value) {
    if (!this.enabled) { this.element.currentTime = value; return; }
    const playing = !this.stopped;
    this.pause();
    this.offset = Math.max(0, Math.min(Number(value) || 0, this.duration || Infinity));
    // A rewind keeps the cached URL, not a second full track of PCM.
    if (!this.inDecodeWindow) this.next = null;
    if (!playing) return;
    // play() intentionally restarts a finished track. Seeking to its end during
    // playback instead follows the same playlist events as a natural ending.
    if (this.duration && this.offset === this.duration) {
      if (!this.next) return this.finishPlayback();
      // pause() stopped the scheduled node but kept its decoded buffer.
      this.adoptNextBuffer();
    }
    void this.play().catch(() => this.fallback());
  }
  removeAttribute(name) {
    if (!this.enabled) { this.element.removeAttribute(name); return; }
    if (name === 'src') { this.src = ''; }
  }
  load() {
    if (!this.enabled) { this.element.load(); return; }
    if (this.url) {
      this.loading = this.decode(this.url).then(buffer => {
        this.buffer = buffer;
        this.emit('loadedmetadata');
        return buffer;
      });
      // play() handles decode failures; preload must not cause an unhandled rejection.
      this.loading.catch(() => {});
    }
  }
  async decode(url, plan) {
    const generation = this.generation;
    if (!this.context) {
      const Context = globalThis.AudioContext || globalThis.webkitAudioContext;
      this.context = new Context();
      this.gain = this.context.createGain();
      this.gain.gain.value = this.volume;
      this.gain.connect(this.context.destination);
    }
    const response = await fetch(url);
    if (!response.ok) throw new Error('音频读取失败');
    const bytes = await response.arrayBuffer();
    if (generation !== this.generation || (plan && plan !== this.nextPlan)) throw new Error('音轨已切换');
    const buffer = await this.context.decodeAudioData(bytes);
    if (generation !== this.generation) throw new Error('音轨已切换');
    return buffer;
  }
  async play() {
    if (!this.enabled) return this.element.play();
    if (!this.stopped) return;
    this.cancelIdleRelease();
    const generation = this.generation;
    try {
      if (!this.loading && !this.buffer) this.load();
      if (!this.buffer) await this.loading;
      if (generation !== this.generation || !this.buffer) return;
      await this.context.resume();
      if (generation !== this.generation || !this.stopped) return;
      this.offset = Math.min(this.offset, this.duration);
      if (this.offset >= this.duration) this.offset = 0;
      this.stopped = false;
      this.started = this.context.currentTime;
      this.node = this.makeNode(this.buffer);
      this.watchNode(this.node);
      this.node.start(this.started, this.offset);
      this.scheduleNext();
      this.timer = setInterval(() => {
        if (this.nextPlan && !this.next) this.scheduleNext();
        this.emit('timeupdate');
      }, 100);
      this.emit('play');
      this.emit('playing');
    } catch (error) {
      if (generation !== this.generation) return;
      // Unsupported format / inaccessible local host: use ordinary playback.
      return this.fallback(true);
    }
  }
  fallback(autoplay = false) {
    const url = this.url;
    this.setGaplessEnabled(false);
    this.element.src = url;
    this.element.load();
    this.emit('gaplessfallback');
    return autoplay ? this.element.play() : Promise.resolve();
  }
  makeNode(buffer) {
    const node = this.context.createBufferSource();
    node.buffer = buffer;
    node.connect(this.gain);
    return node;
  }
  watchNode(node) {
    node.onended = () => {
      if (this.stopped || this.node !== node) return;
      if (this.nextNode && this.next) {
        this.node = this.nextNode;
        this.nextNode = null;
        this.started = this.next.at;
        this.watchNode(this.node);
        this.adoptNextBuffer();
        this.emit('playing');
      } else {
        this.finishPlayback();
      }
    };
  }
  adoptNextBuffer() {
    this.buffer = this.next.buffer;
    this.url = this.next.url;
    this.loading = null;
    this.offset = 0;
    this.nextPlan = null;
    this.next = null;
    this.emit('gaplesstransition');
    this.emit('loadedmetadata');
  }
  finishPlayback() {
    this.cancelNext();
    this.offset = this.duration;
    this.stopped = true;
    this.node = null;
    clearInterval(this.timer);
    this.emit('timeupdate');
    this.emit('ended');
  }
  // The playlist downloads to disk immediately. Only decode near the end,
  // using the audio clock so pausing and seeking need no separate timer.
  get inDecodeWindow() { return this.duration - this.currentTime <= 30; }
  async prepareNext(url, key) {
    this.cancelNext();
    this.nextPlan = { url, key };
    return this.scheduleNext();
  }
  async decodeNext(plan) {
    plan.loading = true;
    try {
      const buffer = await this.decode(plan.url, plan);
      if (plan !== this.nextPlan || !this.buffer || !this.inDecodeWindow) return;
      this.next = { buffer, url: plan.url, key: plan.key };
      this.scheduleNext();
    } catch {
      // A failed preload must not interrupt playback or retry on every tick.
      if (plan === this.nextPlan) this.cancelNext();
    } finally { plan.loading = false; }
  }
  scheduleNext() {
    if (this.stopped || !this.nextPlan || this.nextNode) return;
    // play() also wraps a paused end-of-track seek back to the beginning.
    if (!this.inDecodeWindow) { this.next = null; return; }
    if (!this.next) {
      if (!this.nextPlan.loading) return this.decodeNext(this.nextPlan);
      return;
    }
    const at = this.started + this.duration - this.offset;
    // If decoding was too late, use normal ended handling instead.
    if (at <= this.context.currentTime) { this.cancelNext(); return; }
    this.next.at = at;
    this.nextNode = this.makeNode(this.next.buffer);
    this.nextNode.start(at);
  }
  clearNext() {
    if (this.nextNode) {
      this.nextNode.onended = null;
      try { this.nextNode.stop(); } catch {}
      this.nextNode.disconnect();
    }
    this.nextNode = null;
    this.next = null;
  }
  cancelNext() {
    this.nextPlan = null;
    this.clearNext();
  }
  cancelIdleRelease() {
    if (this.idleTimer) clearTimeout(this.idleTimer);
    this.idleTimer = 0;
  }
  releaseOnLongPause() {
    // Only discard PCM we can decode again from disk. Leave streaming URLs
    // alone, and keep instant resume for short pauses and normal seeks.
    if (!this.url.startsWith('https://pel-music.local/')) return;
    this.idleTimer = setTimeout(() => {
      this.idleTimer = 0;
      if (!this.stopped || !this.buffer) return;
      this.savedDuration = this.buffer.duration;
      this.buffer = null;
      this.loading = null; // the resolved promise also holds the AudioBuffer
      this.clearNext(); // retain nextPlan for scheduling on resume
    }, 120000);
  }
  pause() {
    if (!this.enabled) { this.element.pause(); return; }
    if (this.stopped) return;
    this.offset = this.currentTime;
    this.stopped = true;
    clearInterval(this.timer);
    if (this.node) {
      this.node.onended = null;
      try { this.node.stop(); } catch {}
      this.node.disconnect();
      this.node = null;
    }
    // Keep the decoded next buffer across pause / seek.
    const next = this.next;
    this.clearNext();
    this.next = next;
    this.releaseOnLongPause();
    this.emit('pause');
  }
};

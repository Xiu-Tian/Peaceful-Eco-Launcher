import { LiquidGlassEngine } from 'quick-liquid/core';

// A new press in either strip takes over from the previous release animation.
let settling;

// Both glass themes refract the live rail through the same floating lens.
export function installTabLens(bar, simple, options = {}) {
  if (!bar) return;
  const { item = ':is(.instance-tab,.steam-tab)', active = '.active' } = options;
  const selector = item === 'label' ? 'label:has(> input:enabled):not([hidden])' : item + ':enabled:not([hidden])';
  const thumb = options.thumb && bar.querySelector(options.thumb);
  const root = document.documentElement;
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  const rootChanges = { attributes:true, attributeFilter:[
    'data-theme-style','data-theme-family','data-theme','data-crystal-glass','data-pel-window-resizing',
  ] };
  let gesture, swallowClick = false;

  bar.addEventListener('click', event => {
    if (swallowClick && event.isTrusted && event.detail) {
      swallowClick = false;
      event.preventDefault();
      event.stopImmediatePropagation();
    }
  }, true);
  bar.addEventListener('contextmenu', event => {
    if (gesture?.held) event.preventDefault();
  });
  bar.addEventListener('pointerdown', down => {
    if (!down.isPrimary || down.button !== 0 || gesture) return;
    swallowClick = false;
    const plain = root.dataset.themeStyle !== 'liquid';
    if ((plain && !thumb) || root.dataset.pelWindowResizing === 'true') return;
    const source = down.target.closest(selector);
    if (!source) return;
    settling?.();
    const controller = new AbortController();
    const { signal } = controller;
    const id = down.pointerId;
    const current = { held:false };
    gesture = current;
    const initialScroll = bar.scrollLeft;
    const noMotion = () => reduced.matches || root.classList.contains('reduce-motion');
    const crystal = root.dataset.themeFamily === 'crystal';
    let frame, rail, items, origin, target, lens, frost, engine, moved = false;
    let x = down.clientX;

    function updateX(event) {
      x = event.clientX;
      if (Math.abs(x-down.clientX) >= 3) moved = true;
    }

    function preview(item) {
      if (item === target) return;
      target?.button.removeAttribute('data-lens-target');
      target = item;
      target.button.setAttribute('data-lens-target', '');
    }

    function place(left, top) {
      lens.style.translate = `${left}px ${top}px`;
      if (frost) {
        frost.style.translate = `${left - rail.left + bar.scrollLeft - bar.clientLeft}px ${top - rail.top - bar.clientTop}px`;
        frost.style.scale = lens.style.scale;
      }
    }

    function track() {
      cancelAnimationFrame(frame);
      // Inside a narrow rail we scroll gradually; dragging past it goes straight to the end.
      if (moved && bar.scrollWidth > bar.clientWidth) {
        if (x < rail.left) bar.scrollLeft = 0;
        else if (x > rail.right) bar.scrollLeft = bar.scrollWidth;
      }
      const scroll = bar.scrollLeft;
      const min = items[0].center, max = items.at(-1).center;
      const raw = origin.center + x - down.clientX + scroll - initialScroll;
      const center = Math.max(min, Math.min(max, raw));
      preview(items.reduce((a,b) => Math.abs(b.center-center) < Math.abs(a.center-center) ? b : a));
      if (plain) thumb.style.transform = 'translateX(' + (center-min) + 'px)';
      else {
        lens.style.scale = `${target.width/origin.width * 1.13} 1.26`;
        place(center-scroll-origin.width/2, origin.top);
      }
      // Let a held pointer reach tabs outside the narrow-window scrollport.
      const edge = x < rail.left+24 ? -1 : x > rail.right-24 ? 1 : 0;
      if (edge && Math.abs(x-down.clientX)>6 && (edge<0 ? scroll>0 : scroll<bar.scrollWidth-bar.clientWidth-1)) {
        frame = requestAnimationFrame(() => { bar.scrollLeft += edge*7; track(); });
      }
    }

    function lift() {
      if (!bar.getClientRects().length || !source.isConnected || !source.matches(selector)) return finish(false);
      rail = bar.getBoundingClientRect();
      items = [...bar.querySelectorAll(selector)].map(button => {
        const { left, top, width, height } = button.getBoundingClientRect();
        return { button, top, width, height, center:left+width/2+bar.scrollLeft };
      }).filter(item => item.width);
      origin = items.find(item => item.button === source);
      if (!origin || items.some(item => Math.abs(item.top-origin.top)>1)) return finish(false);
      // Capture on the button, not the rail: the top bar's empty area is a window drag handle.
      try { source.setPointerCapture(id); } catch { return finish(false); }
      current.held = swallowClick = true;
      if (plain) {
        bar.setAttribute('data-lens-drag', '');
        track();
        return;
      }
      lens = document.createElement('div');
      lens.className = 'tab-drag-lens';
      lens.setAttribute('aria-hidden', 'true');
      lens.style.width = origin.width+'px';
      lens.style.height = origin.height+'px';
      document.body.append(lens);
      if (crystal) {
        // Put white behind the real labels, not over the refracted text.
        const clip = document.createElement('div');
        clip.className = 'crystal-lens-clip';
        clip.setAttribute('aria-hidden','true');
        clip.style.width = bar.scrollWidth+'px';
        frost = document.createElement('div');
        frost.style.width = lens.style.width;
        frost.style.height = lens.style.height;
        clip.append(frost);
        bar.append(clip);
      }
      if (!simple.matches && !(crystal && noMotion())
        && window.ResizeObserver && CSS.supports('backdrop-filter','url(#glass)')) {
        const plate = document.createElement('div');
        lens.append(plate);
        try {
          engine = new LiquidGlassEngine(plate, {
            appearance:root.dataset.theme, borderRadius:origin.height/2, quality:'high',
            blur:0, saturation:crystal ? 1 : 1.24, bezelWidth:Math.min(9,origin.height*.24),
            thickness:12, refractionStrength:9, magnification:1.1,
            // Crystal uses the same displacement without coloured fringes.
            chromaticAberration:crystal ? 0 : .35, edgeHighlight:.28,
            specularStrength:.1, tintOpacity:0, elevation:0, cursorTracking:false,
          });
        } catch { plate.remove(); }
      }
      // Set the preview target before hiding the resting fill so its fade can start.
      track();
      bar.setAttribute('data-lens-drag', '');
    }

    function finish(commit) {
      if (signal.aborted) return;
      controller.abort();
      observer.disconnect();
      cancelAnimationFrame(frame);
      gesture = null;
      if (source.hasPointerCapture(id)) source.releasePointerCapture(id);
      if (!current.held) return;
      target.button.removeAttribute('data-lens-target');
      const selected = commit && target.button.isConnected && target.button.matches(selector) ? target.button : null;
      if (selected === source && !moved) swallowClick = false;
      else if (selected && !selected.matches(active)) selected.click();
      bar.removeAttribute('data-lens-drag');
      if (plain) {
        thumb.style.removeProperty('transform');
        return;
      }
      const dispose = () => {
        observer.disconnect();
        engine?.destroy();
        frost?.parentElement.remove();
        lens.remove();
        settling = null;
      };
      if (!selected || noMotion()) return dispose();
      const box = selected.getBoundingClientRect();
      lens.classList.add('settling');
      frost?.classList.add('settling');
      lens.style.scale = `${box.width/origin.width} 1`;
      place(box.left+(box.width-origin.width)/2, box.top);
      settling = dispose;
      observer.observe(root, rootChanges);
      // Follow the actual CSS release, unless another press already took over.
      Promise.allSettled(lens.getAnimations().map(animation => animation.finished)).then(() => {
        if (settling === dispose) dispose();
      });
    }

    const cancel = () => finish(false);
    // The task notification dot inside a tab can change while dragging.
    const observer = new MutationObserver(records => {
      if (signal.aborted) return settling?.();
      if (records.some(({target}) => target === root || target === bar || target.parentElement === bar)) cancel();
    });
    observer.observe(root, rootChanges);
    observer.observe(bar, { subtree:true, attributes:true, attributeFilter:['hidden','disabled'] });
    window.addEventListener('pointermove', event => {
      if (event.pointerId !== id) return;
      updateX(event);
      if (current.held) return track();
      // On inactive labels, ignore click jitter but never wait for a timer.
      if (!moved) return;
      if (down.pointerType !== 'touch' || bar.scrollWidth <= bar.clientWidth) return lift();
      // A swipe on an inactive label can still scroll an overflowing strip.
      swallowClick = true;
      bar.scrollLeft = initialScroll + down.clientX - x;
    }, { signal });
    window.addEventListener('pointerup', event => {
      if (event.pointerId !== id) return;
      if (!current.held) return cancel();
      updateX(event);
      track();
      // Commit the clamped preview even if the pointer is beyond either end.
      const nearRail = event.clientY >= rail.top-32 && event.clientY <= rail.bottom+32;
      finish(moved || nearRail);
    }, { signal });
    window.addEventListener('pointercancel', e => { if (e.pointerId === id) cancel(); }, { signal });
    source.addEventListener('lostpointercapture', e => { if (e.target === source && e.pointerId === id) cancel(); }, { signal });
    window.addEventListener('keydown', e => { if (e.key === 'Escape') cancel(); }, { signal });
    window.addEventListener('scroll', e => {
      if (e.target !== bar && e.target.contains?.(bar)) cancel();
    }, { capture:true, signal });
    window.addEventListener('resize', cancel, { signal });
    window.addEventListener('blur', cancel, { signal });
    document.addEventListener('visibilitychange', cancel, { signal });
    simple.addEventListener('change', cancel, { signal });
    if (source.matches(active)) lift();
  });
}

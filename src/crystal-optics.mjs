// A bounded set of large backplates, never the cards in a scrollable list.
const rail = document.querySelector('.sidebar');
const panels = document.querySelectorAll('#homeOverview :is(.home-all-games,.home-music-stack,.overview-hardware,.launcher-update)');
const motion = matchMedia('(prefers-reduced-motion: reduce)');
const active = new Map();

// Light travels along the bevel only. Follow the pointer on the *host* so
// the decorative plate never handles clicks, drags, scrolling or focus.
function installReflection(host, plate) {
  const rim = document.createElement('div');
  rim.style.cssText = `
    position:absolute; inset:0; border-radius:inherit; pointer-events:none;
    padding:2px; -webkit-mask:linear-gradient(white,white) content-box,linear-gradient(white,white);
    -webkit-mask-composite:xor;
  `;
  let frame, x, y;
  function clear() {
    cancelAnimationFrame(frame);
    frame = null;
    rim.remove();
  }
  function shine(event) {
    if (event.pointerType === 'touch' || motion.matches || document.documentElement.classList.contains('reduce-motion')) return;
    x = event.clientX;
    y = event.clientY;
    if (frame != null) return;
    frame = requestAnimationFrame(() => {
      frame = null;
      const rect = plate.getBoundingClientRect();
      const dx = Math.round(x - rect.left), dy = Math.round(y - rect.top);
      if (Math.min(dx, dy, rect.width - dx, rect.height - dy) > 145) return rim.remove();
      if (!rim.isConnected) plate.append(rim);
      rim.style.background = `radial-gradient(145px circle at ${dx}px ${dy}px,#fffC,transparent)`;
    });
  }
  const controller = new AbortController();
  const options = { signal: controller.signal, passive: true };
  host.addEventListener('pointermove', shine, options);
  host.addEventListener('pointerleave', clear, options);
  host.addEventListener('pointercancel', clear, options);
  motion.addEventListener('change', clear, options);
  return () => { controller.abort(); clear(); };
}

function mount(host) {
  const plate = document.createElement('div');
  plate.className = 'crystal-optics';
  plate.setAttribute('aria-hidden', 'true');
  plate.style.cssText = 'position:absolute;inset:0;z-index:-1;pointer-events:none;border-radius:inherit;overflow:hidden';
  host.prepend(plate);
  // DWM owns the desktop blur. The WebView draws only the moving rim.
  const stopReflection = installReflection(host, plate);
  return () => { stopReflection(); plate.remove(); };
}

export function syncCrystalOptics(mode, homeVisible) {
  for (const host of [rail, ...panels]) {
    if (!host) continue;
    const enabled = mode === 'desktop' && (host === rail || homeVisible);
    const unmount = active.get(host);
    if (enabled && !unmount) active.set(host, mount(host));
    else if (!enabled && unmount) {
      unmount();
      active.delete(host);
    }
  }
}

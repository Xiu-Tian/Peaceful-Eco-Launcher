import { LiquidGlassEngine } from 'quick-liquid/core';
import { installTabLens } from './tab-lens.mjs';
import { syncCrystalOptics } from './crystal-optics.mjs';

// Never give the engine a control: it wraps child nodes and owns overflow.
// Only these decorative backplates sample changing content. Lists keep CSS shadows.
const root = document.documentElement;
const simple = matchMedia('(prefers-reduced-transparency: reduce), (prefers-contrast: more), (forced-colors: active)');
const modal = document.getElementById('modalback');
const library = document.getElementById('viewLibrary');
const home = document.getElementById('homeOverview');
installTabLens(document.getElementById('detailTabs'), simple);
installTabLens(document.querySelector('.steam-topnav'), simple);
for (const bar of document.querySelectorAll('[data-segment-lens]')) {
  const radio = bar.dataset.segmentLens === 'radio';
  installTabLens(bar, simple, {
    item: radio ? 'label' : 'button',
    active: radio ? ':has(> input:checked)' : ':is(.active,[aria-selected="true"],[aria-pressed="true"])',
  });
}
for (const bar of document.querySelectorAll('.store-platform-switch')) {
  installTabLens(bar, simple, {
    item: '.store-platform-option', active: '[aria-pressed="true"]', thumb: '.store-platform-thumb',
  });
}
let minimized = false;
const surfaces = [
  ['.topbar', { quality: 'medium', borderRadius: 25, blur: 14, bezelWidth: 14, refractionStrength: 13 }],
  ['#homeFeaturedPrev', { borderRadius: 17, blur: 2, bezelWidth: 6, refractionStrength: 7 }],
  ['#homeFeaturedNext', { borderRadius: 17, blur: 2, bezelWidth: 6, refractionStrength: 7 }],
  ['#modalback > .modal', { quality: 'medium', borderRadius: 26, blur: 15, bezelWidth: 16, refractionStrength: 12, edgeHighlight: 0, specularStrength: 0 }],
].map(([selector, options]) => ({ element: document.querySelector(selector), options }));

function syncOptics() {
  const visible = !minimized && !document.hidden && root.dataset.themeStyle === 'liquid' && !simple.matches;
  // Suspend resizing SVG lenses, but keep Crystal's CSS-only backplates
  // mounted so their stacking contexts and highlights never disappear.
  const enabled = visible && root.dataset.pelWindowResizing !== 'true';
  for (const surface of surfaces) {
    const { element, options, engine, plate } = surface;
    if (!element) continue;
    const inactiveArrow = element.matches('.home-featured-arrow') && (element.disabled || library.hidden || home.hidden);
    // Crystal frosts the dialog itself, including its reserved scrollbar
    // gutter. A second lens only covers the content box and leaves a seam.
    const inactiveModal = element.parentElement === modal &&
      (!modal.classList.contains('open') || root.dataset.crystalGlass === 'desktop');
    if (!enabled || inactiveArrow || inactiveModal) {
      if (engine) {
        engine.destroy();
        plate.remove();
        surface.engine = surface.plate = null;
      }
      continue;
    }
    const appearance = root.dataset.theme;
    if (engine) {
      if (appearance !== surface.appearance) engine.updateConfig({ appearance });
    } else {
      const layer = document.createElement('div');
      layer.className = 'island-optics';
      layer.setAttribute('aria-hidden', 'true');
      element.prepend(layer);
      try {
        surface.engine = new LiquidGlassEngine(layer, {
          appearance, quality: 'high', saturation: 1.24,
          elevation: 0, tintOpacity: 0, thickness: 9, chromaticAberration: 0,
          edgeHighlight: 0.28, specularStrength: 0.1, ...options,
        });
        surface.plate = layer;
      } catch {
        layer.remove(); // The base CSS is also the fallback on older runtimes.
      }
    }
    surface.appearance = appearance;
  }
  syncCrystalOptics(visible ? root.dataset.crystalGlass : null, !library?.hidden && !home?.hidden);
}

if (window.ResizeObserver && CSS.supports('selector(:has(*))') && CSS.supports('backdrop-filter', 'url(#glass)')) {
  const observer = new MutationObserver(syncOptics);
  observer.observe(root, { attributes: true, attributeFilter: ['data-theme-style', 'data-theme', 'data-crystal-glass', 'data-pel-window-resizing'] });
  if (modal) observer.observe(modal, { attributes: true, attributeFilter: ['class'] });
  for (const element of [library, home, ...document.querySelectorAll('.home-featured-arrow')]) {
    if (element) observer.observe(element, { attributes: true, attributeFilter: ['hidden', 'disabled'] });
  }
  simple.addEventListener('change', syncOptics);
  document.addEventListener('visibilitychange', syncOptics);
  // WebView visibility and the native frame state can arrive in either order.
  window.chrome?.webview?.addEventListener('message', ({ data }) => {
    if (!['Normal', 'Maximized', 'Minimized'].includes(data?.windowState)) return;
    minimized = data.windowState === 'Minimized';
    syncOptics();
  });
  syncOptics();
}

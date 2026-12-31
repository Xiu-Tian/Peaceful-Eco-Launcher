import React from 'react';
import { createRoot } from 'react-dom/client';
import { flushSync } from 'react-dom';
import { GlassProvider, GlassButton } from '@ttqtt/liquid-glass-react';
import '@ttqtt/liquid-glass-react/style.css';

// Existing DOM buttons remain the owners of PEL events and native bridge actions.
// Only these stable, non-form controls receive a React presentation island.
for (const [id, label, arrow] of [['ovGoStore', '去下载', true], ['launcherFeedbackTop', '反馈', false]]) {
  const original = document.getElementById(id);
  if (!original) continue;
  const host = document.createElement('span');
  host.className = 'pel-glass-control';
  host.dataset.action = id;
  original.after(host);
  const root = createRoot(host);
  const render = () => React.createElement(GlassProvider, {
    theme: document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light',
    platform: 'desktop',
  }, React.createElement(GlassButton, {
    variant: 'glass', controlSize: arrow ? 'regular' : 'small',
    className: 'pel-library-button', 'aria-label': original.getAttribute('aria-label') || label,
    onClick: () => original.click(),
    icon: arrow ? undefined : React.createElement('svg', {
      viewBox:'0 0 24 24', width:16, height:16, fill:'none', 'aria-hidden':true,
    }, React.createElement('path', {
      d:'M5 4h14v12H10l-5 4V4Z M8 8h8 M8 12h5',
      stroke:'currentColor', strokeWidth:1.7, strokeLinecap:'round', strokeLinejoin:'round',
    })),
    trailingIcon: arrow ? React.createElement('span', { 'aria-hidden': true }, '→') : undefined,
  }, label));
  try {
    const syncPresentation = () => {
      const liquid = document.documentElement.dataset.themeStyle !== 'classic';
      original.hidden = liquid;
      host.hidden = !liquid;
      root.render(render());
    };
    flushSync(syncPresentation);
    new MutationObserver(syncPresentation).observe(document.documentElement, {
      attributes: true, attributeFilter: ['data-theme', 'data-theme-style'],
    });
  } catch (error) {
    root.unmount(); host.remove(); original.hidden = false;
    console.error('[glass-controls]', error);
  }
}

import fs from 'node:fs';
import path from 'node:path';

// Load real markup, themes and handlers in a temporary WebView-like Edge profile.
const root = path.resolve(import.meta.dirname, process.argv.includes('--built') ? '../build/web' : '../public');
const read = file => fs.readFileSync(path.join(root, file.split('?')[0]), 'utf8');
const index = read('index.html');
const css = [...index.matchAll(/<link rel="stylesheet" href="([^"]+)"/g)].map(([, file]) => read(file)).join('\n');
const html = index.replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, '').replace(/<link\b[^>]*>/gi, '')
  .replace('class="pre-boot"', 'class="reduce-motion"').replace('id="appRoot" inert', 'id="appRoot"')
  .replace('</head>', () => '<style>' + css + '</style></head>');
const app = read('app.js')
  .replace(/^(?:import .*?;\r?\n)+/, () => 'const initializeBrowser = () => ({});\n'
    + ['loader-manager.js', 'space-guard.js', 'online-invite.js', 'online-relays.js', 'online-environment.js', 'messages.js', 'i18n.js'].map(file =>
      read(file).replace(/^import .*?;$/gm, '').replace(/^export /gm, '')).join('\n') + '\n')
  .replace(/^void initializeLauncher\(\);$/m, '');

const fixture = 'const writes = []; window.fetch = (url, opts) => { if (opts?.method === "POST" && url !== "/api/library/covers") writes.push({url,body:JSON.parse(opts.body)}); return Promise.resolve(new Response("{}")); };';

export { html, app, fixture };

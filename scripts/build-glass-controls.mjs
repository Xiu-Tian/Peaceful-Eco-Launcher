import { build } from 'esbuild';
import { copyFile, mkdir } from 'node:fs/promises';
import path from 'node:path';
const root = path.resolve(import.meta.dirname, '..');
await build({
  absWorkingDir: root, entryPoints: ['src/glass-controls.mjs'],
  outfile: 'public/glass-controls.bundle.js', bundle: true, minify: true,
  format: 'esm', target: 'chrome109', define: { 'process.env.NODE_ENV': '"production"' },
  legalComments: 'linked',
});

await build({
  absWorkingDir: root, entryPoints: ['src/island-optics.mjs'],
  outfile: 'public/island-optics.bundle.js', bundle: true, minify: true,
  format: 'iife', target: 'chrome109',
});
const notices = path.join(root, 'public/assets/licenses');
await mkdir(notices, { recursive: true });
// Standalone ESM build with the Simplified-to-Traditional dictionaries only.
const opencc = path.join(root, 'node_modules/opencc-js');
await copyFile(path.join(opencc, 'dist/esm/cn2t.js'), path.join(root, 'public/traditional.bundle.js'));
await copyFile(path.join(opencc, 'LICENSE'), path.join(notices, 'opencc-js-LICENSE.txt'));
await copyFile(path.join(opencc, 'THIRD_PARTY_LICENSES.md'), path.join(notices, 'opencc-js-NOTICES.md'));
for (const [pkg, name] of [['quick-liquid','quick-liquid'],['@ttqtt/liquid-glass-react','liquid-glass-react'],['react','react'],['react-dom','react-dom']]) {
  await copyFile(path.join(root, 'node_modules', pkg, 'LICENSE'), path.join(notices, `${name}-LICENSE.txt`));
}
await copyFile(path.join(root,'node_modules/@ttqtt/liquid-glass-react/THIRD_PARTY_NOTICES.md'), path.join(notices,'liquid-glass-react-NOTICES.md'));

await build({ absWorkingDir: root, entryPoints: ["skin-viewer-entry.js"], outfile: "public/skin-viewer.bundle.js", format:"esm", target:"chrome109", bundle:true, minify:true });

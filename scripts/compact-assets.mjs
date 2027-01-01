import { transform } from 'esbuild';

// The outer EXE and the WinForms app.ico keep all sizes. Only the internal
// process's duplicate shell icon needs the smaller task-list frames.
export function taskIcon(ico) {
  if (ico.length < 6 || ico.readUInt32LE(0) !== 0x10000) throw Error('Invalid ICO header');
  const count = ico.readUInt16LE(4);
  const start = 6 + count * 16;
  if (!count || start > ico.length) throw Error('Invalid ICO directory');
  const entries = [], frames = [];
  for (let pos = 6; pos < start; pos += 16) {
    const entry = Buffer.from(ico.subarray(pos, pos + 16));
    const offset = entry.readUInt32LE(12), size = entry.readUInt32LE(8);
    if (!size || offset < start || offset + size > ico.length) throw Error('Invalid ICO frame');
    if (Math.max(entry[0] || 256, entry[1] || 256) > 64) continue;
    entries.push(entry);
    frames.push(ico.subarray(offset, offset + size));
  }
  if (!entries.length || entries.length === count) return ico;
  const header = Buffer.from(ico.subarray(0, 6));
  header.writeUInt16LE(entries.length, 4);
  let offset = 6 + 16 * entries.length;
  entries.forEach((entry, index) => {
    entry.writeUInt32LE(offset, 12);
    offset += frames[index].length;
  });
  return Buffer.concat([header, ...entries, ...frames]);
}

// Only compact packaged copies. Keep CSS order, class names and license notices.
export async function compactStylesheet(source, file) {
  const { code, warnings } = await transform(source, {
    sourcefile: file, loader: 'css', charset: 'utf8', target: 'chrome109',
    minifyWhitespace: true, legalComments: 'inline',
  });
  if (warnings.length) throw Error(file + ': ' + warnings.map(w => w.text).join('; '));
  return code;
}

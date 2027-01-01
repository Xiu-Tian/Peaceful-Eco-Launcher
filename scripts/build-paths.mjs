import { lstatSync, readdirSync } from 'node:fs';
import path from 'node:path';

// Preflight before esbuild writes into public or a compiler reuses a working file.
export function checkPath(target, directory = false) {
  const resolved = path.resolve(target);
  let current = path.parse(resolved).root;
  for (const part of resolved.slice(current.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, part);
    const st = lstatSync(current, { throwIfNoEntry: false });
    if (!st) return;
    const expectFolder = current !== resolved || directory;
    if (expectFolder ? !st.isDirectory() : (!st.isFile() || st.nlink !== 1))
      throw Error('构建路径含链接、特殊文件或类型错误：' + current);
  }
}

export function checkPublic(source) {
  const st = lstatSync(source);
  if (!st.isDirectory() && (!st.isFile() || st.nlink !== 1))
    throw Error('前端资源不允许链接或特殊文件：' + source);
  if (/^(?:\.env(?:\..*)?|\.git|\.npmrc|\.netrc|curseforge-key\.txt|.*\.(?:pfx|p12|key|pem|bak|kdbx|jks))$/i.test(path.basename(source)))
    throw Error('前端资源包含不可发布的文件：' + source);
  return st.isDirectory();
}

export function checkResourceTree(publicDir) {
  checkPath(publicDir, true);
  function visit(source) {
    if (checkPublic(source)) for (const name of readdirSync(source)) visit(path.join(source, name));
  }
  visit(publicDir);
}

export function checkWorkspace(root, build, out, manifest) {
  checkResourceTree(path.join(root, 'public'));
  checkPath(build, true);
  checkPath(out, true);
  checkPath(path.join(build, 'web'), true);
  checkPath(path.join(build, 'web.zip'));
  checkPath(path.join(root, 'assets', 'curseforge-key.txt'));
  checkPath(manifest);
  for (const name of ['BuildInfo.cs', 'QuarkLab.cs', 'webview2.zip', 'app.manifest', 'release-notes.txt',
    'MultiplayerModuleBuildInfo.cs', 'PeacefulEcoLauncher.exe', 'PEL.Managed.exe', 'PELUpdater.exe',
    'bootstrap_config.h', 'curseforge-default.gz']) checkPath(path.join(build, '.compile', name));
}

// Locks are taken from the published archives, never learned from a build machine.
// tree = SHA-256 of sorted UTF-8 "relative/path\0sha256\n" entries (files only).
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync,
  realpathSync, renameSync, rmSync } from 'node:fs';
import path from 'node:path';

const system32 = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32');
export const systemTools = Object.freeze({
  tar: path.join(system32, 'tar.exe'),
  curl: path.join(system32, 'curl.exe'),
  powershell: path.join(system32, 'WindowsPowerShell/v1.0/powershell.exe'),
});

const vendor = path.resolve(import.meta.dirname, '../vendor');
const tools = {
  webview2: {
    version: '1.0.4314.35', nuget: 'microsoft.web.webview2',
    sha512: 'cOaiVqP3BmQHMnxGpZzANM22tUXgycrisyJHjIGNzIaMsm8iXj7Kx+ceYg+RbYwJtzT009qfcFTocvVLY+ekMw==',
    tree: 'e7221a655703e340517bcc2d7650969cc0e071873f9a057697ccf3bb30816fe2',
  },
  roslyn: {
    version: '5.9.0', nuget: 'microsoft.net.compilers.toolset',
    sha512: 'nueMs8iTpdfM4+tbhcqHbPI2DHQ7NMqVx3n1xAecnITF5iB3HtR5H40kfq0DLbI0/QgckG/dw30LeIdojmYa4Q==',
    tree: '2bf168ab629de298ab3abb0c16ede3bc343534418b9dfacf186e11cb863cca72',
  },
  tcc: {
    version: '0.9.27',
    sha256: '02e2bfe8c272a549b15e4bfa4507bd7e05304692af1761db6c1e8e88af675651',
    tree: '998d15a61ab2679687786c691bdfaccc55d9a1351bdef7d3058649245cae38f6',
  },
};

export function verifyArchive(name, bytes) {
  const tool = tools[name];
  const digest = tool.sha512
    ? createHash('sha512').update(bytes).digest('base64')
    : createHash('sha256').update(bytes).digest('hex');
  if (digest !== (tool.sha512 || tool.sha256)) throw Error(name + ' 下载包校验失败，未解压。');
}

export function treeDigest(dir) {
  const hashes = new Map();
  function visit(relative) {
    const folder = path.join(dir, relative);
    if (!lstatSync(folder).isDirectory()) throw Error('工具链目录不允许使用链接：' + folder);
    for (const entry of readdirSync(folder, { withFileTypes: true })) {
      const file = relative ? relative + '/' + entry.name : entry.name;
      if (entry.isDirectory()) visit(file);
      else if (entry.isFile()) {
        hashes.set(file, createHash('sha256').update(readFileSync(path.join(dir, file))).digest('hex'));
      } else throw Error('工具链中存在链接或特殊文件：' + file);
    }
  }
  visit('');
  const digest = createHash('sha256');
  for (const file of [...hashes.keys()].sort()) digest.update(file + '\0' + hashes.get(file) + '\n');
  return digest.digest('hex');
}

function verifyTree(name, dir) {
  if (treeDigest(dir) !== tools[name].tree) {
    throw Error(name + ' 与锁定的发行包不一致。请先核查并移走异常目录，再运行 npm run setup:vendor。');
  }
}

export function verifyBuildTools() {
  for (const name of Object.keys(tools)) verifyTree(name, path.join(vendor, name));
}

export function installTool(name) {
  if (!Object.hasOwn(tools, name)) throw Error('未知工具链');
  const { nuget, version } = tools[name];
  mkdirSync(vendor, { recursive: true });
  const base = realpathSync(vendor);
  const destination = path.join(base, name);
  if (existsSync(destination)) {
    verifyTree(name, destination);
    console.log(name, version, '已有工具校验通过');
    return;
  }

  const url = nuget
    ? 'https://api.nuget.org/v3-flatcontainer/' + nuget + '/' + version + '/' + nuget + '.' + version + '.nupkg'
    : 'https://download.savannah.gnu.org/releases/tinycc/tcc-' + version + '-win32-bin.zip';
  const stage = mkdtempSync(path.join(base, '.pel-setup-'));
  const unpacked = path.join(stage, 'unpacked');
  const archive = path.join(stage, 'archive.zip');
  const options = { windowsHide: true, timeout: 310000 };
  try {
    console.log('下载并校验', name, version);
    execFileSync(systemTools.curl, ['--disable', '--fail', '--location', '--silent', '--show-error',
      '--proto', '=https', '--proto-redir', '=https', '--max-time', '300', url, '-o', archive], options);
    verifyArchive(name, readFileSync(archive));
    mkdirSync(unpacked);
    execFileSync(systemTools.tar, ['-xf', archive, '-C', unpacked], options);
    verifyTree(name, unpacked);
    if (realpathSync(unpacked) !== unpacked || path.dirname(destination) !== base || existsSync(destination))
      throw Error('安装目录已变化，停止安装');
    renameSync(unpacked, destination);
  } finally {
    if (path.dirname(stage) === base && realpathSync(stage) === stage && path.basename(stage).startsWith('.pel-setup-'))
      rmSync(stage, { recursive: true });
  }
}

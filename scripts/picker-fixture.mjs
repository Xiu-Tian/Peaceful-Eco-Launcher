import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { pathToFileURL } from 'node:url';

// On Windows Edge can hand off --dump-dom to another process, leaving stdout empty.
export async function withPickerFixture(html, run, {commandTimeout = 10000} = {}) {
  const tempRoot = fs.realpathSync(os.tmpdir());
  const dir = fs.mkdtempSync(path.join(tempRoot, 'pel-picker-'));
  const file = path.join(dir, 'index.html');
  const edge = process.env.PEL_TEST_EDGE || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
  const profile = path.join(dir, 'profile');
  const child = spawn(edge, ['--headless=new', '--disable-gpu', '--no-first-run', '--remote-debugging-port=0',
    '--no-default-browser-check', '--disable-background-networking', '--disable-component-update', '--disable-sync',
    '--user-data-dir=' + profile, 'about:blank'], { windowsHide:true, stdio:'ignore' });
  let socket, launchError;
  child.on('error', error => { launchError = error; });
  try {
    fs.writeFileSync(file, html);
    const portFile = path.join(profile, 'DevToolsActivePort');
    for (let i = 0; i < 100 && !fs.existsSync(portFile) && !launchError; i++) await delay(100);
    if (launchError) throw launchError;
    const port = Number(fs.readFileSync(portFile, 'utf8').split('\n')[0]);
    const tabs = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
    socket = new WebSocket(tabs.find(tab => tab.type === 'page').webSocketDebuggerUrl);
    await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
    let nextId = 0;
    const pending = new Map();
    socket.onmessage = ({data}) => {
      const { id, error, result } = JSON.parse(data);
      const request = pending.get(id);
      if (!request) return;
      pending.delete(id);
      clearTimeout(request.timeout);
      if (error) request.reject(Error(error.message));
      else request.resolve(result);
    };
    const send = (method, params) => new Promise((resolve, reject) => {
      const id = ++nextId;
      const timeout = setTimeout(() => reject(Error('Timeout: ' + method)), commandTimeout);
      pending.set(id, { resolve, reject, timeout });
      socket.send(JSON.stringify({id, method, params}));
    });
    const evaluate = async expression => {
      const reply = await send('Runtime.evaluate', {expression, returnByValue:true});
      if (reply.exceptionDetails) throw Error(reply.exceptionDetails.exception?.description || reply.exceptionDetails.text);
      return reply.result.value;
    };
    await send('Page.navigate', {url:pathToFileURL(file).href});
    for (let i = 0; i < 100; i++) {
      if (await evaluate("location.protocol === 'file:' && document.readyState === 'complete'")) return await run({send, evaluate});
      await delay(50);
    }
    throw Error('测试页面加载超时');
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({id:99999,method:'Browser.close'}));
    socket?.close();
    if (child.exitCode === null && !launchError) {
      // Let Edge release the profile before Windows attempts to remove it.
      await Promise.race([new Promise(resolve => child.once('exit', resolve)), delay(5000, undefined, {ref:false})]);
      if (child.exitCode === null) child.kill();
    }
    if (path.dirname(dir)!==tempRoot || path.relative(dir,fs.realpathSync(dir))) throw Error('Unexpected fixture path');
    await fs.promises.rm(dir, { recursive:true, force:true, maxRetries:8, retryDelay:250 });
  }
}

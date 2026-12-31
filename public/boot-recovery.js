// Independent of app.js: a failed module must not leave a blank window.
(() => {
  let timer;
  const recover = () => {
    if (window.__pelBootReady) return;
    const lock = document.getElementById('startupLock');
    if (!lock || lock.classList.contains('is-error')) return;
    document.documentElement.classList.remove('pre-boot', 'entrance');
    lock.hidden = false;
    lock.classList.add('is-error');
    document.getElementById('startupTitle').textContent = '启动器还没打开';
    document.getElementById('startupMessage').textContent = '可以再等一会儿。如果一直停在这里，请点「重新加载界面」。';
    document.getElementById('startupHint').textContent = '仍然打不开？按 Win + R，输入 %LOCALAPPDATA%\\PEL\\Logs\\launcher 并回车，查看日志。';
    const card = lock.querySelector('.startup-card');
    if (card && !document.getElementById('startupReloadPage')) {
      const button = document.createElement('button');
      button.id = 'startupReloadPage';
      button.type = 'button';
      button.className = 'btn primary startup-retry';
      button.textContent = '重新加载界面';
      button.addEventListener('click', () => location.reload());
      card.append(button);
    }
  };
  timer = setTimeout(recover, 20000);
  window.addEventListener('pel-boot-ready', () => {
    clearTimeout(timer);
    document.getElementById('startupReloadPage')?.remove();
  }, { once: true });
})();

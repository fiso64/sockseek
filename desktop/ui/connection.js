// The app's own page: progress while connecting, the error when that fails, and
// the choice of which Sockseek to show.
const { invoke } = window.__TAURI__.core;
const { listen } = window.__TAURI__.event;
const element = id => document.getElementById(id);
const asked = new URLSearchParams(location.search);
let choosing = asked.has('choose');

// Sockseek's own colours, before the first paint: the window does not change face when Sockseek appears in it.
for (const name of ['background', 'text']) {
  if (/^\d+,\d+,\d+$/.test(asked.get(name) ?? '')) document.documentElement.style.setProperty(`--${name}`, `rgb(${asked.get(name)})`);
}

async function render() {
  const { phase, error, server } = await invoke('status');
  // Sockseek was ready before this page was: nothing to wait for here.
  if (phase === 'connected' && !choosing) return invoke('show_sockseek');
  const failed = phase === 'failed';
  element('message').textContent = choosing ? 'Where is Sockseek?'
    : failed ? (server ? 'Could not reach the server. Still trying.' : 'Sockseek is not running.')
    : (server ? `Connecting to ${server}` : 'Starting…');
  element('detail').hidden = choosing || !(failed && error);
  element('detail').textContent = error ?? '';
  element('choice').hidden = !choosing;
  // A server is tried again by itself.
  element('retry').hidden = choosing || !failed || !!server;
  // Starting on this computer needs no decision. The way out is offered when there is something to get out of.
  element('change').hidden = choosing || !(failed || server);
  element('back').hidden = phase !== 'connected';
  if (choosing && !element('choice').dataset.filled) {
    element('choice').dataset.filled = 'true';
    element(server ? 'remote' : 'local').checked = true;
    element('server').value = server ?? '';
  }
  element('server').disabled = !element('remote').checked;
}

document.addEventListener('DOMContentLoaded', () => {
  for (const id of ['local', 'remote']) element(id).addEventListener('change', render);
  element('change').addEventListener('click', () => { choosing = true; render(); });
  element('back').addEventListener('click', () => invoke('show_sockseek'));
  element('retry').addEventListener('click', () => invoke('connect', { server: null }));
  element('choice').addEventListener('submit', async event => {
    event.preventDefault();
    element('error').hidden = true;
    element('connect').disabled = true;
    try {
      await invoke('connect', { server: element('remote').checked ? element('server').value : null });
      choosing = false;
    } catch (error) {
      element('error').textContent = String(error);
      element('error').hidden = false;
    }
    element('connect').disabled = false;
    render();
  });
  listen('status', render);
  render();
});

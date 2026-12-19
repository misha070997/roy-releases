'use strict';
// Веб-окно Roy. Данные — у службы на этом компьютере (/api/...), действия на ПК (выбор папки, SSH,
// права администратора) выполняет значок в трее через очередь задач (/api/local/tasks).

const CONSENT_VERSION = '1';
let tab = location.hash.slice(1) || 'sync';
let status = null, cfg = null, dirty = false;
// Окно сервера (Linux, Synology): значка в трее нет, вход по паролю, папки выбираются внутри srv.root
let srv = { server: false, login: false, root: '' };

// ---------- помощники ----------
function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v == null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k in el && k !== 'list') el[k] = v;
    else el.setAttribute(k, v);
  }
  for (const c of kids.flat()) if (c != null && c !== false) el.append(c instanceof Node ? c : String(c));
  return el;
}
const $ = id => document.getElementById(id);
const note = t => h('div', { class: 'note' }, t);
const btn = (text, onclick, cls = '') => h('button', { class: 'btn ' + cls, onclick }, text);
const card = (...kids) => h('div', { class: 'card' }, ...kids);
const time = t => t ? new Date(t).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '';
const size = b => b < 1024 ? b + ' Б' : b < 1048576 ? (b / 1024).toFixed(1) + ' КБ' : b < 1073741824 ? (b / 1048576).toFixed(1) + ' МБ' : (b / 1073741824).toFixed(2) + ' ГБ';

async function api(path, opt = {}) {
  const r = await fetch(path, { ...opt, headers: { 'X-Roy-Local': '1', ...(opt.headers || {}) } });
  if (r.status === 401) { showLogin(); throw new Error('нужно войти'); }
  if (!r.ok) {
    let msg = r.status + ' ' + r.statusText;
    try { const j = await r.json(); msg = j.detail || j.title || msg; } catch { }
    throw new Error(msg);
  }
  const t = r.headers.get('content-type') || '';
  return t.includes('json') ? r.json() : r.text();
}
const post = (path, body) => api(path, { method: 'POST', body: body == null ? undefined : typeof body === 'string' ? body : JSON.stringify(body),
  headers: body != null && typeof body !== 'string' ? { 'Content-Type': 'application/json' } : {} });

// Задача для значка в трее; ждём результат
async function trayTask(kind, arg = '', waitSec = 600) {
  const id = await post(`/api/local/tasks?kind=${encodeURIComponent(kind)}&arg=${encodeURIComponent(arg)}`);
  const until = Date.now() + waitSec * 1000;
  while (Date.now() < until) {
    await new Promise(r => setTimeout(r, 700));
    const s = await api('/api/local/tasks/' + id);
    if (s.done) { if (!s.ok) throw new Error(s.result || 'не получилось'); return s.result; }
  }
  throw new Error('нет ответа от значка Roy в трее');
}

function toast(text, ms = 4500) {
  const t = $('toast'); t.textContent = text; t.hidden = false;
  clearTimeout(toast.timer); toast.timer = setTimeout(() => t.hidden = true, ms);
}

// ---------- вход (только окно сервера) ----------
let loginShown = false;
function showLogin() {
  if (loginShown) return;
  loginShown = true;
  const user = h('input', { type: 'text', name: 'username', autocomplete: 'username', autocapitalize: 'none' });
  const pass = h('input', { type: 'password', name: 'password', autocomplete: 'current-password' });
  const err = h('div', { class: 'note', role: 'alert', style: 'color:var(--err)' });
  const go = h('button', { class: 'btn gold', type: 'submit' }, 'Войти');
  const form = h('form', { class: 'dialog', onsubmit: async e => {
    e.preventDefault(); go.disabled = true; err.textContent = '';
    try {
      const r = await fetch('/api/web/login', { method: 'POST', headers: { 'X-Roy-Local': '1', 'Content-Type': 'application/json' },
        body: JSON.stringify({ user: user.value, password: pass.value }) });
      const j = r.ok ? await r.json() : { ok: false, message: 'Вход доступен только из локальной сети и Tailscale.' };
      if (j.ok) { location.reload(); return; }
      err.textContent = j.message; pass.value = ''; pass.focus();
    } catch { err.textContent = 'Нет связи с сервером.'; }
    go.disabled = false;
  } }, h('h3', {}, 'Вход в Roy'), h('label', { class: 'f' }, 'Логин', user), h('label', { class: 'f' }, 'Пароль', pass), err, h('div', { class: 'btns' }, go),
    location.protocol === 'http:' ? note('Открывайте по адресу Tailscale: там соединение зашифровано. В чужой сети по обычному IP пароль могут перехватить.') : null);
  document.body.append(h('div', { class: 'modal login' }, form));
  user.focus();
}

// Окно поверх страницы. buttons: [{text, cls, value}] → Promise<value>
function dialog(title, body, buttons = [{ text: 'OK', cls: 'gold', value: true }]) {
  return new Promise(res => {
    const d = $('dialog'); d.replaceChildren();
    const close = v => { $('modal').hidden = true; res(v); };
    d.append(h('h3', {}, title), ...[].concat(body).map(b => typeof b === 'string' ? note(b) : b),
      h('div', { class: 'btns' }, buttons.map(b => btn(b.text, () => close(typeof b.value === 'function' ? b.value() : b.value), b.cls))));
    $('modal').hidden = false;
    d.querySelector('input')?.focus();
  });
}
const confirmBox = (title, text, ok) => dialog(title, text, [{ text: ok, cls: 'gold', value: true }, { text: 'Отмена', value: false }]);
const message = (title, text) => dialog(title, text);

// ---------- загрузка ----------
async function refresh() {
  try {
    status = await api('/api/status');
    if (!dirty) { cfg = await api('/api/local/config'); }
  } catch (e) { if (loginShown) return; status = null; }
  renderShell();
  await render();
}

function renderShell() {
  for (const b of $('nav').children) b.classList.toggle('on', b.dataset.tab === tab);
  const foot = $('foot'); foot.replaceChildren();
  const ban = $('banner'); ban.replaceChildren();
  if (!status) return;
  foot.append(h('b', {}, status.nodeName), h('br'), `v${status.version} · ${status.nodeRole === 'archive' ? 'архив' : 'рабочий'}`);
  if (srv.login) foot.append(h('div', { class: 'btns' }, btn('Выйти', async () => { await post('/api/local/logout').catch(() => { }); location.reload(); }, 'small')));
  const ts = status.tailscale;
  if (!ts.installed)
    ban.append(h('div', { class: 'banner' }, h('div', { class: 'grow' }, h('b', {}, 'Tailscale не установлен'),
      note('Частная сеть между вашими устройствами через интернет. Без неё синхронизация идёт только по локальной сети.')),
      srv.server ? h('a', { class: 'btn', href: 'https://tailscale.com/download', target: '_blank', rel: 'noopener' }, 'Как установить')
        : btn('Установить', () => trayTask('open-url', 'https://tailscale.com/download/windows', 30).catch(e => toast(e.message)))));
  else if (!ts.running)
    ban.append(h('div', { class: 'banner' }, h('div', { class: 'grow' }, h('b', {}, 'Tailscale не подключён'), note('Откройте Tailscale и войдите в аккаунт.'))));
}

async function render() {
  const page = $('page');
  const holder = h('div');
  if (!status) {
    holder.append(h('h1', {}, 'Нет связи со службой Roy'), card(note('Служба Roy на этом компьютере не отвечает. Подождите несколько секунд — после сохранения настроек она перезапускается.'),
      h('div', { class: 'btns' }, btn('Обновить', refresh, 'gold'), srv.server ? null : btn('Обслуживание и диагностика', () => trayTask('tools', '', 30).catch(e => toast(e.message))))));
    page.replaceChildren(holder); return;
  }
  try {
    await ({ sync: renderSync, folders: renderFolders, devices: renderDevices, history: renderHistory, settings: renderSettings }[tab] || renderSync)(holder);
  } catch (e) { holder.append(card(note('Не удалось получить данные: ' + e.message))); }
  page.replaceChildren(holder);
}

function markDirty() { dirty = true; const s = document.querySelector('.savebar'); if (s) s.hidden = false; }

function saveBar() {
  const bar = h('div', { class: 'savebar', hidden: !dirty },
    h('div', { class: 'btns' }, btn('Сохранить', save, 'gold'), btn('Отменить изменения', async () => { dirty = false; await refresh(); })),
    note('Служба Roy перезапустится на несколько секунд.'));
  return bar;
}

async function save() {
  try {
    const r = await post('/api/local/config', cfg);
    if (!r.ok) { await message('Не сохранено', r.message); return; }
    dirty = false; cfg.networkKey = '';
    toast('Сохранено. Служба перезапускается…');
    setTimeout(refresh, 4000);
  } catch (e) { await message('Не сохранено', e.message); }
}

// ---------- Синхронизация (главная) ----------
async function renderSync(el) {
  const [sync, peers] = await Promise.all([api('/api/status/sync'), api('/api/status/peers')]);
  const online = peers.filter(p => p.online).length;
  const problems = sync.filter(f => !f.exists || f.warning || f.conflicts > 0);
  let cls = 'ok', icon = '✓', title = 'Синхронизация актуальна', sub = 'Все папки синхронизированы';
  if (sync.length === 0) { cls = 'warn'; icon = '+'; title = 'Папок пока нет'; sub = 'Выберите папку или подключитесь к другому устройству по коду'; }
  else if (problems.length) { cls = 'err'; icon = '!'; title = 'Есть проблемы'; sub = `Проверьте папки: ${problems.map(f => f.id).join(', ')}`; }
  else if (online === 0) { cls = 'warn'; icon = '…'; title = 'Нет связи с другими устройствами'; sub = 'Изменения сохранятся и разойдутся, когда устройства появятся в сети'; }
  else if (sync.some(f => f.busy?.length)) { cls = 'warn'; icon = '⟳'; title = 'Идёт синхронизация'; sub = 'Некоторые файлы заняты программами'; }

  el.append(h('div', { class: 'card glow' }, h('div', { class: 'hero' }, h('div', { class: 'big ' + cls }, icon),
    h('div', {}, h('div', { class: 't' }, title), note(sub + ` · устройств на связи: ${online}`)))));

  if (sync.length === 0) {
    el.append(card(h('b', {}, 'С чего начать'),
      note('Это первое устройство? Выберите папку, которую нужно держать одинаковой на всех компьютерах.'),
      h('div', { class: 'btns' }, btn('Выбрать папку', addFirstFolder, 'gold')),
      note('Roy уже стоит на другом компьютере? Там нажмите «Пригласить устройство» и введите код здесь.'),
      h('div', { class: 'btns' }, btn('Ввести код', enterCode))));
    return;
  }

  const list = card(h('div', { class: 'inline' }, h('b', { style: 'flex:1' }, 'Синхронизируемые папки'),
    btn('+', () => { tab = 'folders'; location.hash = tab; refresh(); }, 'small')));
  for (const f of sync) {
    const okPeers = f.peers.filter(p => p.ok).length;
    let badge = h('span', { class: 'badge ok' }, '✓ Актуально');
    if (!f.exists) badge = h('span', { class: 'badge err' }, 'Папка не найдена');
    else if (f.warning) badge = h('span', { class: 'badge err' }, '⚠ Ошибка');
    else if (f.conflicts > 0) badge = h('span', { class: 'badge warn' }, `Конфликтов: ${f.conflicts}`);
    else if (f.busy?.length) badge = h('span', { class: 'badge warn' }, '⟳ Синхронизация…');
    else if (f.peers.length && okPeers === 0) badge = h('span', { class: 'badge warn' }, 'Ждёт устройства');
    list.append(h('div', { class: 'row' }, h('div', { class: 'ico' }, '▣'),
      h('div', { class: 'grow' }, h('div', { class: 'title' }, f.id),
        h('div', { class: 'sub' }, `${f.files} файлов · ${f.path}` + (f.lastScan ? ` · проверена ${time(f.lastScan)}` : '')),
        f.warning ? h('div', { class: 'sub', style: 'color:var(--err)' }, f.warning) : null,
        f.busy?.length ? h('div', { class: 'progress' }, h('div')) : null),
      badge, srv.server ? null : btn('Открыть', () => trayTask('open-path', f.path, 30).catch(e => toast(e.message)), 'small')));
  }
  el.append(list);
}

// ---------- Папки ----------
// Папки сервера: видно только то, что подключено к контейнеру (srv.root)
async function pickServerFolder() {
  let cur = null;
  const list = h('div', { class: 'dirs' });
  const where = h('div', { class: 'note', style: 'word-break:break-all' });
  const open = async path => {
    try { cur = await api('/api/local/dirs' + (path ? '?path=' + encodeURIComponent(path) : '')); }
    catch (e) { toast('Не удалось открыть папку: ' + e.message); return; }
    where.textContent = cur.path;
    list.replaceChildren(
      ...(cur.parent ? [h('button', { class: 'dir', onclick: () => open(cur.parent) }, '↑ Назад')] : []),
      ...cur.dirs.map(d => h('button', { class: 'dir', onclick: () => open(cur.path + '/' + d) }, '▣ ' + d)));
    if (!cur.dirs.length) list.append(note('Вложенных папок нет.'));
  };
  await open('');
  if (!cur) return null;
  const name = h('input', { type: 'text', placeholder: 'имя новой папки' });
  const create = async () => {
    if (!name.value.trim()) return;
    try {
      const r = await post(`/api/local/dirs?parent=${encodeURIComponent(cur.path)}&name=${encodeURIComponent(name.value.trim())}`);
      if (!r.ok) { toast(r.message); return; }
      name.value = ''; await open(r.message);
    } catch (e) { toast(e.message); }
  };
  return dialog('Папка на сервере', [where, list, h('div', { class: 'inline' }, name, btn('Создать', create))],
    [{ text: 'Выбрать эту папку', cls: 'gold', value: () => cur.path }, { text: 'Отмена', value: null }]);
}

async function pickFolder() {
  if (srv.server) return pickServerFolder();
  try { return await trayTask('pick-folder', '', 900) || null; }
  catch (e) { await message('Выбор папки', e.message); return null; }
}
const folderId = p => (p.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || '').toLowerCase().replace(/[^a-z0-9_-]/g, '') || 'papka';

async function addFirstFolder() {
  const picked = await pickFolder();
  if (!picked) return;
  cfg.folders.push({ id: folderId(picked), path: picked });
  await save();
  await message('Готово', `Папка ${picked} синхронизируется. Чтобы добавить другой компьютер, поставьте на него Roy и нажмите «Пригласить устройство» во вкладке «Устройства».`);
}

// Лимит старых версий: ползунок по готовым значениям и поле для точного числа
const LIMITS = [1, 2, 5, 10, 20, 30, 50, 100, 200, 500, 1000, 0];
function historyLimit(f, st) {
  const nearest = gb => !gb ? LIMITS.length - 1 : LIMITS.reduce((b, v, i) => v && Math.abs(v - gb) < Math.abs(LIMITS[b] - gb) ? i : b, 0);
  const text = gb => gb ? `${gb} ГБ` : 'без лимита';
  const now = f.historyLimitGb || 0;
  const label = h('b', {}, text(now));
  const num = h('input', { type: 'number', min: 0, max: 100000, step: 1, value: now || '', placeholder: 'без лимита', 'aria-label': 'Лимит истории, ГБ', style: 'width:130px' });
  const range = h('input', { type: 'range', min: 0, max: LIMITS.length - 1, step: 1, 'aria-label': 'Лимит истории', style: 'flex:1;min-width:120px' });
  range.value = nearest(now);
  const set = gb => { f.historyLimitGb = gb; label.textContent = text(gb); range.setAttribute('aria-valuetext', text(gb)); markDirty(); };
  range.addEventListener('input', () => { const gb = LIMITS[range.value]; num.value = gb || ''; set(gb); });
  num.addEventListener('input', () => {
    const gb = num.value === '' ? 0 : Number(num.value);
    if (!Number.isInteger(gb) || gb < 0 || gb > 100000) return;
    range.value = nearest(gb); set(gb);
  });
  // Неверное число не сохраняется — возвращаем последнее верное
  num.addEventListener('change', () => { num.value = f.historyLimitGb || ''; });
  return [h('label', { class: 'f' }, 'Лимит истории на этом устройстве: ', label), h('div', { class: 'inline' }, range, num, 'ГБ'),
    note((st ? `Сейчас старые версии занимают ${size(st.historyBytes || 0)}. ` : '') + 'Сверх лимита удаляются самые старые версии. Сами файлы не затрагиваются.')];
}

async function renderFolders(el) {
  const [sync, offered] = await Promise.all([api('/api/status/sync'), api('/api/local/offered')]);
  el.append(h('h1', {}, 'Папки'),
    note('Список папок и исключения общие для всех устройств. Путь на каждом устройстве свой' + (srv.server ? `; на сервере — внутри ${srv.root}.`
      : '; можно с переменными: %USERPROFILE%\\Documents, %DESKTOP%, %ONEDRIVE%.')));

  for (const o of offered) {
    el.append(h('div', { class: 'card glow' }, h('b', {}, `Папка «${o.id}» добавлена на другом устройстве`),
      note(`Путь там: ${o.path}. Выберите, где держать её на этом компьютере.`),
      h('div', { class: 'btns' }, btn('Подключить…', async () => {
        const p = await pickFolder(); if (!p) return;
        cfg.folders.push({ id: o.id, path: p }); markDirty(); await save();
      }, 'gold'))));
  }

  for (const f of cfg.folders) {
    const st = sync.find(s => s.id.toLowerCase() === f.id.toLowerCase());
    const path = h('input', { type: 'text', value: f.path, oninput: e => { f.path = e.target.value; markDirty(); } });
    const c = card(
      h('label', { class: 'f' }, 'Код папки (латиница, цифры, - и _)'),
      h('input', { type: 'text', value: f.id, oninput: e => { f.id = e.target.value; markDirty(); } }),
      h('label', { class: 'f' }, 'Путь на этом компьютере'),
      h('div', { class: 'inline' }, path, btn('Обзор…', async () => { const p = await pickFolder(); if (p) { path.value = f.path = p; markDirty(); } })),
      st ? note((st.exists ? `Файлов: ${st.files}` : 'Папка не найдена на диске') + (st.lastScan ? ` · проверена ${time(st.lastScan)}` : '') +
        ` · устройств на связи: ${st.peers.filter(p => p.ok).length} из ${st.peers.length}` + (st.conflicts ? ` · конфликтов: ${st.conflicts}` : '') +
        ' · история: ' + ({ archive: 'хранит все версии (архив)', holder: 'хранит версии за всех', buffer: 'отдаёт версии архиву' }[st.history] || '—'))
        : note('Новая папка — начнёт синхронизироваться после сохранения.'),
      ...historyLimit(f, st),
      st?.warning ? note('⚠ ' + st.warning) : null,
      h('div', { class: 'btns' }, btn('Убрать из синхронизации', async () => {
        if (!await confirmBox('Убрать папку?', `Папка «${f.id}» перестанет синхронизироваться на всех устройствах. Файлы на диске останутся как есть.`, 'Убрать')) return;
        cfg.folders.splice(cfg.folders.indexOf(f), 1); markDirty(); render();
      }, 'danger small')));
    el.append(c);
  }
  el.append(h('div', { class: 'btns' }, btn('Добавить папку', async () => {
    const p = await pickFolder(); if (!p) return;
    cfg.folders.push({ id: folderId(p), path: p }); markDirty(); render();
  }, 'gold')));

  el.append(h('h2', {}, 'Исключения'), note('Какие файлы не синхронизировать, по одной маске в строке. Например: *.tmp, ~$*, node_modules/'),
    h('textarea', { value: cfg.exclude.join('\n'), placeholder: '*.tmp', oninput: e => { cfg.exclude = lines(e.target.value); markDirty(); } }),
    saveBar());
}
const lines = t => t.split(/\r?\n/).map(s => s.trim()).filter(Boolean);

// ---------- Устройства ----------
function sshHost(p) {
  const ts = p.routes.find(r => r.via === 'tailscale')?.address;
  return ts ? ts.slice(0, ts.lastIndexOf(':')) : p.node.toLowerCase();
}

async function renderDevices(el) {
  const peers = await api('/api/status/peers');
  el.append(h('h1', {}, 'Устройства'));
  const list = card(h('div', { class: 'row' }, h('span', { class: 'dot ok' }), h('div', { class: 'grow' },
    h('div', { class: 'title' }, status.nodeName + (srv.server ? ' (этот сервер)' : ' (этот компьютер)')), h('div', { class: 'sub' }, 'на связи · v' + status.version))));
  peers.sort((a, b) => (b.online - a.online) || a.node.localeCompare(b.node));
  for (const p of peers) {
    let d;
    if (!p.online) d = p.lastSeen ? `не на связи, был ${time(p.lastSeen)}` : 'не на связи';
    else if (p.relayVia) d = `через ${p.relayVia}` + (p.latencyMs != null ? ` · ${p.latencyMs} мс` : '');
    else d = (p.via ? `напрямую (${p.via})` : 'напрямую') + (p.latencyMs != null ? ` · ${p.latencyMs} мс` : '');
    if (p.version) d += ` · v${p.version}`;
    const acts = [];
    if (p.online && p.sshUser && !srv.server) {
      acts.push(btn('SSH', () => trayTask('ssh-connect', `${p.sshUser}@${sshHost(p)}`, 120).catch(e => message('SSH', e.message)), 'small'));
      acts.push(btn('TailRemote', async () => {
        if (!await confirmBox('Установить TailRemote?', `По SSH скачать TailRemote на ${p.node} и открыть его установщик на экране того ПК.`, 'Установить')) return;
        trayTask('tailremote-remote', `${p.sshUser}@${sshHost(p)}`, 120).catch(e => message('TailRemote', e.message));
      }, 'small'));
    }
    list.append(h('div', { class: 'row', style: p.online ? '' : 'opacity:.6' }, h('span', { class: 'dot ' + (p.online ? 'ok' : '') }),
      h('div', { class: 'grow' }, h('div', { class: 'title' }, p.node), h('div', { class: 'sub' }, d)), ...acts));
  }
  el.append(list);
  if (!peers.length) el.append(note('Других устройств пока не видно. Чтобы добавить компьютер: поставьте на него Roy, здесь нажмите «Пригласить устройство», а там введите код.'));
  el.append(h('div', { class: 'btns' }, btn('Пригласить устройство', invite, 'gold'), btn('Ввести код', enterCode)));
}

async function invite() {
  let r;
  try { r = await post('/api/local/pair/start'); } catch (e) { return message('Не получилось', e.message); }
  if (!r.ok || !r.code) return message('Не получилось', r.message);
  const until = r.expires ? new Date(r.expires).toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' }) : '';
  const done = await dialog('Код для нового устройства', [h('div', { class: 'code' }, r.code),
    note(`На новом компьютере установите Roy, откройте его и нажмите «Ввести код». Код одноразовый и действует до ${until}. Оба компьютера должны быть в Tailscale или в одной локальной сети.`),
    note('Не отправляйте код посторонним: с ним устройство получит доступ к вашим папкам.')],
    [{ text: 'Готово', cls: 'gold', value: true }, { text: 'Отменить код', value: false }]);
  if (!done) await post('/api/local/pair/cancel').catch(() => { });
  refresh();
}

async function enterCode() {
  const box = h('input', { type: 'text', placeholder: 'K7M2-Q9XP', maxLength: 12, style: 'font-size:24px;text-transform:uppercase' });
  const go = await dialog('Подключиться к другому устройству', [note('На компьютере, где Roy уже работает, нажмите «Пригласить устройство» и введите показанный код.'), box,
    note('Этот компьютер перейдёт в сеть того устройства. Папки, которые здесь уже синхронизировались, останутся на диске, но в старой сети он больше участвовать не будет.')],
    [{ text: 'Подключиться', cls: 'gold', value: () => box.value }, { text: 'Отмена', value: null }]);
  if (!go) return;
  toast('Ищу устройство с этим кодом… (до минуты)', 60000);
  let r;
  try { r = await post('/api/local/pair/join?code=' + encodeURIComponent(go)); } catch (e) { r = { ok: false, message: e.message }; }
  $('toast').hidden = true;
  await message(r.ok ? 'Подключено' : 'Не подключено', r.message);
  if (r.ok) { await new Promise(res => setTimeout(res, 8000)); tab = 'folders'; location.hash = tab; }
  refresh();
}

// ---------- Журнал: конфликты и история ----------
async function renderHistory(el) {
  const conflicts = await api('/api/local/conflicts');
  el.append(h('h1', {}, 'Журнал'), h('h2', {}, 'Конфликты'));
  if (!conflicts.length) el.append(card(note('Конфликтов нет.')));
  else {
    el.append(note('Файл одновременно изменили на двух устройствах. Оставлены обе версии: основная и копия с пометкой «конфликт». Сравните, оставьте нужное, лишнюю копию удалите сами.'));
    const c = card();
    for (const x of conflicts) {
      const root = status.folders.find(f => f.id === x.folder)?.resolvedPath || '';
      c.append(h('div', { class: 'row' }, h('div', { class: 'grow' }, h('div', { class: 'title' }, x.path), h('div', { class: 'sub' }, `${x.folder} · ${size(x.size)} · ${time(x.modified)}`)),
        srv.server ? null : btn('Показать', () => trayTask('open-path', root + '\\' + x.path.replaceAll('/', '\\'), 30).catch(e => toast(e.message)), 'small')));
    }
    el.append(c);
  }

  el.append(h('h2', {}, 'История версий'));
  if (!status.folders.length) { el.append(note('Папки ещё не добавлены.')); return; }
  const folder = h('select', {}, status.folders.map(f => h('option', { value: f.id }, f.id)));
  const q = h('input', { type: 'text', placeholder: 'часть имени файла, например отчёт.docx' });
  const results = h('div');
  const search = async () => {
    results.replaceChildren(note('Ищу…'));
    const files = await api(`/api/local/files/${encodeURIComponent(folder.value)}?q=${encodeURIComponent(q.value)}`);
    results.replaceChildren();
    if (!files.length) { results.append(note('Ничего не найдено.')); return; }
    const c = card();
    for (const f of files.slice(0, 50)) {
      const holder = h('div');
      c.append(h('div', { class: 'row' }, h('div', { class: 'grow' }, h('div', { class: 'title' }, f.path),
        h('div', { class: 'sub' }, `${size(f.size)} · изменён ${time(f.modified)}`), holder),
        btn('Версии', () => versions(holder, folder.value, f.path), 'small')));
    }
    results.append(c);
    if (files.length > 50) results.append(note(`Показаны первые 50 из ${files.length}. Уточните имя.`));
  };
  q.addEventListener('keydown', e => { if (e.key === 'Enter') search(); });
  el.append(card(h('label', { class: 'f' }, 'Папка'), folder, h('label', { class: 'f' }, 'Имя файла'), h('div', { class: 'inline' }, q, btn('Найти', search, 'gold'))), results);
}

async function versions(holder, folder, path) {
  holder.replaceChildren(note('Ищу версии на всех устройствах на связи…'));
  let list;
  try { list = await api(`/api/local/history/${encodeURIComponent(folder)}?path=${encodeURIComponent(path)}`); }
  catch (e) { holder.replaceChildren(note('Ошибка: ' + e.message)); return; }
  holder.replaceChildren();
  if (!list.length) { holder.append(note('Старых версий нет.')); return; }
  for (const v of list) {
    holder.append(h('div', { class: 'inline', style: 'margin:4px 0' }, h('span', { class: 'note', style: 'flex:1' }, `${time(v.saved)} · ${size(v.size)} · ${v.node || ''}`),
      btn('Восстановить', async () => {
        if (!await confirmBox('Восстановить версию?', `${path}\nверсия от ${time(v.saved)} (${v.node || ''}).\n\nТекущий файл сохранится в истории, восстановленный разойдётся по всем устройствам.`, 'Восстановить')) return;
        const r = await post(`/api/local/history/${encodeURIComponent(folder)}/restore?path=${encodeURIComponent(path)}&v=${encodeURIComponent(v.id)}` + (v.node ? '&node=' + encodeURIComponent(v.node) : ''));
        message(r.ok ? 'Готово' : 'Не получилось', r.message);
      }, 'small')));
  }
}

// ---------- Настройки ----------
function toggle(text, value, set) {
  return h('label', { class: 'switch' }, h('input', { type: 'checkbox', checked: value, onchange: e => { set(e.target.checked); markDirty(); } }), text);
}
function number(text, value, min, max, set) {
  return [h('label', { class: 'f' }, text), h('input', { type: 'number', value, min, max, oninput: e => { const v = parseInt(e.target.value, 10); if (v >= min && v <= max) { set(v); markDirty(); } } })];
}

async function renderSettings(el) {
  const c = cfg;
  el.append(h('h1', {}, 'Настройки'), h('h2', {}, 'Этот компьютер'),
    card(h('label', { class: 'f' }, 'Имя в сети'), h('input', { type: 'text', value: c.nodeName, oninput: e => { c.nodeName = e.target.value; markDirty(); } }),
      h('label', { class: 'f' }, 'Роль'),
      h('select', { onchange: e => { c.nodeRole = e.target.value; markDirty(); } },
        h('option', { value: 'worker', selected: c.nodeRole !== 'archive' }, 'Рабочий (ПК)'),
        h('option', { value: 'archive', selected: c.nodeRole === 'archive' }, 'Архив (полная копия и история)')),
      ...number('Приоритет хранения истории (если архивов нет на связи; больше — важнее)', c.priority, 0, 100, v => c.priority = v)));

  // SSH и TailRemote — сразу, без «Сохранить»: включение требует прав администратора
  const sshOn = !!c.sshUser;
  if (!srv.server) el.append(h('h2', {}, 'Удалённое управление'), card(
    h('div', { class: 'inline' }, h('div', { style: 'flex:1' }, h('b', {}, 'SSH: ' + (sshOn ? `включён, вход под «${c.sshUser}»` : 'выключен')),
      note('Включает OpenSSH Server Windows и пускает только из сети Tailscale и только с ключом вашей сети Roy (пароль не нужен). Первое включение ставит компонент Windows — может занять несколько минут.')),
      btn(sshOn ? 'Выключить' : 'Включить', async e => {
        e.target.disabled = true; toast(sshOn ? 'Выключаю SSH…' : 'Включаю SSH… Подтвердите запрос Windows.', 60000);
        try { await trayTask('ssh', sshOn ? '' : '*', 1200); toast(sshOn ? 'SSH выключен' : 'SSH включён'); setTimeout(refresh, 4000); }
        catch (err) { $('toast').hidden = true; message('SSH', err.message); e.target.disabled = false; }
      }, sshOn ? '' : 'gold')),
    h('div', { class: 'btns' }, btn('Установить TailRemote на этот ПК', () => trayTask('tailremote-here', '', 600).catch(e => message('TailRemote', e.message))),
      btn('tailremote.com ↗', () => trayTask('open-url', 'https://tailremote.com', 30).catch(e => toast(e.message))))));

  el.append(h('h2', {}, 'Связь (общие для всех устройств, кроме адресов вручную)'), card(
    toggle('Искать устройства в локальной сети', c.lanDiscovery, v => c.lanDiscovery = v),
    toggle('Искать устройства через Tailscale', c.tailscalePeers, v => c.tailscalePeers = v),
    toggle('Пересылать данные между устройствами, которые не видят друг друга', c.relay, v => c.relay = v),
    h('label', { class: 'f' }, 'Адреса устройств вручную (необязательно), по одному в строке'),
    h('textarea', { value: c.peers.join('\n'), placeholder: 'nas:47800', oninput: e => { c.peers = lines(e.target.value); markDirty(); } }),
    ...number('Проверять устройства раз в, секунд', c.syncIntervalSeconds, 5, 3600, v => c.syncIntervalSeconds = v)));

  el.append(h('h2', {}, 'История (общие для всех устройств)'), card(
    ...number('Хранить старые версии, дней', c.historyDays, 1, 3650, v => c.historyDays = v),
    ...number('Держать версии на этом ПК, пока их не заберёт архив, часов', c.historyBufferHours, 1, 720, v => c.historyBufferHours = v)));

  const keyBox = h('input', { type: 'password', placeholder: 'оставьте пустым, чтобы не менять', oninput: e => { c.networkKey = e.target.value.trim(); markDirty(); } });
  el.append(h('h2', {}, 'Ключ сети'), card(
    note('Проще подключать устройства кодом («Устройства» → «Пригласить устройство»). Ключ — запасной способ.'),
    h('div', { class: 'btns' }, btn('Скопировать ключ сети', async () => {
      let key;
      try { key = await api('/api/local/key'); } catch (e) { message('Ключ сети', e.message); return; }
      // По http:// с другого устройства браузер не даёт доступ к буферу — показываем ключ
      try { await navigator.clipboard.writeText(key); toast('Ключ скопирован. Не пересылайте его в открытых чатах.'); }
      catch { message('Ключ сети', [h('div', { class: 'note', style: 'word-break:break-all;user-select:all' }, key), 'Скопируйте ключ вручную. Не пересылайте его в открытых чатах.']); }
    })),
    h('label', { class: 'f' }, 'Присоединиться к другой сети: вставьте её ключ'), keyBox));

  if (srv.server) {
    el.append(h('h2', {}, 'Обслуживание'), card(note('Обновить Roy или сменить пароль: запустите на сервере ту же команду установки ещё раз. Настройки и файлы сохранятся.')), saveBar());
    return;
  }

  el.append(h('h2', {}, 'Обновления устройств'), card(
    note('Обновления подписывает один управляющий ПК своим ключом. Остальные устройства ставят только то, что подписано этим ключом.'),
    h('label', { class: 'f' }, 'Ключ обновлений, которому доверяет это устройство'),
    h('input', { type: 'text', value: c.updateKey, placeholder: 'открытый ключ с управляющего ПК', oninput: e => { c.updateKey = e.target.value.trim(); markDirty(); } }),
    h('div', { class: 'btns' },
      btn('Ключ управляющего ПК', async () => {
        if (!await confirmBox('Ключ подписи', 'Создать (если ещё нет) ключ подписи обновлений на этом ПК и показать его открытую часть? Закрытая часть зашифрована для вашей учётной записи Windows.', 'Показать')) return;
        try {
          const pub = await trayTask('signing-key', '', 60);
          if (!c.updateKey) { c.updateKey = pub; markDirty(); }
          await navigator.clipboard.writeText(pub).catch(() => { });
          await message('Открытый ключ', ['Скопирован в буфер. Вставьте его на каждом устройстве в поле «Ключ обновлений» и сохраните.', h('div', { class: 'note', style: 'word-break:break-all;user-select:all' }, pub)]);
          render();
        } catch (e) { message('Ключ подписи', e.message); }
      }),
      btn('Отправить обновление…', sendUpdate))));

  el.append(h('h2', {}, 'Обслуживание'), card(note('Диагностика, обновление с GitHub, переустановка и полное удаление Roy (с двойным подтверждением; папки с файлами не удаляются).'),
    h('div', { class: 'btns' }, btn('Открыть обслуживание', () => trayTask('tools', '', 30).catch(e => toast(e.message))))));

  el.append(saveBar());
}

async function sendUpdate() {
  const peers = await api('/api/status/peers');
  const boxes = [status.nodeName, ...peers.filter(p => p.online).map(p => p.node)].map(n => ({ n, cb: h('input', { type: 'checkbox', checked: true }) }));
  const ok = await dialog('Отправить обновление', [note('Отметьте устройства. Затем выберите архив roy-windows.zip из сборки — значок в трее подпишет его и разошлёт.'),
    ...boxes.map(b => h('label', { class: 'switch' }, b.cb, b.n))],
    [{ text: 'Выбрать архив и отправить', cls: 'gold', value: true }, { text: 'Отмена', value: false }]);
  if (!ok) return;
  const targets = boxes.filter(b => b.cb.checked).map(b => b.n).join(',');
  if (!targets) return;
  try { message('Обновление отправлено', await trayTask('publish-update', targets, 1800)); }
  catch (e) { message('Не отправлено', e.message); }
}

// ---------- запуск ----------
$('nav').addEventListener('click', e => {
  const b = e.target.closest('button'); if (!b) return;
  tab = b.dataset.tab; location.hash = tab; renderShell(); render();
});
window.addEventListener('hashchange', () => { const t = location.hash.slice(1); if (t && t !== tab) { tab = t; renderShell(); render(); } });

async function start() {
  try { srv = await api('/api/local/web'); } catch { if (loginShown) return; }
  if (localStorage.getItem('roy-consent') !== CONSENT_VERSION) {
    const yes = await dialog('Добро пожаловать в Roy', [
      'Roy синхронизирует файлы между вашими устройствами.',
      '• Файлы передаются только между вашими устройствами — через вашу сеть Tailscale или локальную сеть. Разработчику ничего не отправляется: нет телеметрии и своих серверов.',
      '• Программа бесплатная, для личного использования и предоставляется «как есть», без гарантий.',
      '• Синхронизация переносит и удаления. Старые версии хранятся 30 дней, но это не замена резервному копированию — держите отдельную копию важных файлов.'],
      [{ text: 'Принимаю', cls: 'gold', value: true }, { text: 'Выйти', value: false }]);
    if (!yes) { window.close(); return; }
    localStorage.setItem('roy-consent', CONSENT_VERSION);
  }
  await refresh();
  // Живое обновление главной и устройств (не мешаем редактированию)
  setInterval(() => { if (!dirty && $('modal').hidden && (tab === 'sync' || tab === 'devices')) refresh(); }, 5000);
}
start();

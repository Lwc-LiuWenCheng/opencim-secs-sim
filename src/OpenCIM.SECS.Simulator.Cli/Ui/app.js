(function () {
  'use strict';

  const MAX_LOGS = 500;
  const state = {
    token: null,
    status: null,
    profilesKey: '',
    sessionsKey: '',
    logs: [],
    lastNextLine: 0,
    liveEnabled: true,
    liveAbort: null,
    liveTimer: null,
    stickToBottom: true,
    sendSelections: new Map(),
    sendResults: new Map(),
    lastPollError: '',
    logRenderScheduled: false,
  };

  const $ = (id) => document.getElementById(id);
  const els = {};

  function cacheElements() {
    [
      'instance-name', 'host-state', 'host-port', 'config-path', 'log-path',
      'refresh-btn', 'banner', 'banner-text', 'banner-close',
      'profiles', 'sessions', 'session-count',
      'filter-kind', 'filter-session', 'filter-stream', 'filter-function',
      'filter-event', 'filter-live', 'filter-apply', 'filter-clear',
      'logs', 'log-count', 'scroll-bottom',
    ].forEach((id) => {
      els[id] = $(id);
    });
  }

  function readToken() {
    const hash = location.hash.startsWith('#') ? location.hash.slice(1) : '';
    const fromHash = new URLSearchParams(hash).get('token');
    if (fromHash) {
      try { sessionStorage.setItem('secssim.token', fromHash); } catch (e) { /* ignore */ }
      history.replaceState(null, '', location.pathname + location.search);
      return fromHash;
    }
    try { return sessionStorage.getItem('secssim.token'); } catch (e) { return null; }
  }

  let bannerTimer = null;
  function showError(err) {
    const message = typeof err === 'string'
      ? err
      : '[' + (err.code || 'error') + '] ' + (err.message || String(err)) + (err.path ? '（' + err.path + '）' : '');
    els['banner-text'].textContent = message;
    els.banner.classList.remove('hidden');
    if (bannerTimer) clearTimeout(bannerTimer);
    bannerTimer = setTimeout(hideBanner, 8000);
  }

  function hideBanner() {
    els.banner.classList.add('hidden');
  }

  async function api(path, options) {
    const opts = options || {};
    const headers = Object.assign({ Authorization: 'Bearer ' + state.token }, opts.headers || {});
    if (opts.body !== undefined && opts.body !== null) {
      headers['Content-Type'] = 'application/json';
    }
    let response;
    try {
      response = await fetch(path, Object.assign({}, opts, { headers }));
    } catch (err) {
      throw { code: 'network_error', message: '无法连接宿主：' + err.message };
    }
    let payload;
    try {
      payload = await response.json();
    } catch (err) {
      throw { code: 'bad_response', message: '宿主响应不是 JSON（HTTP ' + response.status + '）' };
    }
    if (!payload || payload.ok !== true) {
      throw (payload && payload.error) || { code: 'http_' + response.status, message: '请求失败 HTTP ' + response.status };
    }
    return payload.data;
  }

  function createEl(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function jsonText(value) {
    try { return JSON.stringify(value, null, 2); } catch (e) { return String(value); }
  }

  function formatTime(ts) {
    if (!ts) return '';
    const date = new Date(ts);
    if (Number.isNaN(date.getTime())) return String(ts);
    const pad = (value, width) => String(value).padStart(width, '0');
    return pad(date.getHours(), 2) + ':' + pad(date.getMinutes(), 2) + ':' + pad(date.getSeconds(), 2) + '.' + pad(date.getMilliseconds(), 3);
  }

  function renderHeader() {
    const status = state.status;
    if (!status) return;
    els['instance-name'].textContent = status.instance || '-';
    els['host-port'].textContent = status.port !== undefined ? String(status.port) : '-';
    els['config-path'].textContent = status.configPath || '-';
    els['log-path'].textContent = status.logPath || '-';
    els['host-state'].className = 'dot ' + (state.lastPollError ? 'dot-err' : 'dot-ok');
    els['host-state'].title = state.lastPollError ? '宿主不可达' : '宿主在线';
  }

  function endpointText(profile) {
    if (profile.role === 'passive') {
      return 'listen ' + (profile.listenHost || '127.0.0.1') + ':' + (profile.listenPort || '-');
    }
    return 'remote ' + (profile.remoteHost || '-') + ':' + (profile.remotePort || '-');
  }

  function renderProfiles() {
    const profiles = (state.status && state.status.profiles) || [];
    const key = JSON.stringify(profiles);
    if (key === state.profilesKey) return;
    state.profilesKey = key;
    const container = els.profiles;
    container.textContent = '';
    if (!profiles.length) {
      container.appendChild(createEl('div', 'empty', '配置中没有 profile'));
      return;
    }
    profiles.forEach((profile) => {
      const card = createEl('div', 'profile');
      const head = createEl('div', 'profile-head');
      head.appendChild(createEl('span', 'profile-name', profile.name));
      head.appendChild(createEl('span', 'state-badge', profile.role));
      head.appendChild(createEl('span', 'state-badge', 'deviceId=' + profile.deviceId));
      card.appendChild(head);
      card.appendChild(createEl('div', 'profile-sub', endpointText(profile)));

      if (profile.replies && profile.replies.length) {
        const details = createEl('details');
        details.appendChild(createEl('summary', '', 'replies (' + profile.replies.length + ')'));
        profile.replies.forEach((reply) => {
          const line = createEl('div', 'profile-sub', 'S' + reply.stream + 'F' + reply.function + ' → 自动回 S' + reply.stream + 'F' + (reply.function + 1));
          details.appendChild(line);
          if (reply.body !== undefined && reply.body !== null) {
            const pre = createEl('pre', '', jsonText(reply.body));
            details.appendChild(pre);
          }
        });
        card.appendChild(details);
      }

      if (profile.sends && profile.sends.length) {
        const details = createEl('details');
        details.appendChild(createEl('summary', '', 'sends (' + profile.sends.length + ')'));
        profile.sends.forEach((send) => {
          const line = createEl('div', 'profile-sub', send.name + '  S' + send.stream + 'F' + send.function + ' W=' + (send.w ? 'true' : 'false'));
          details.appendChild(line);
          if (send.body !== undefined && send.body !== null) {
            details.appendChild(createEl('pre', '', jsonText(send.body)));
          }
        });
        card.appendChild(details);
      }

      const actions = createEl('div', 'profile-actions');
      const openBtn = createEl('button', 'btn btn-primary', 'Open');
      openBtn.type = 'button';
      openBtn.addEventListener('click', () => openSession(profile.name, openBtn));
      actions.appendChild(openBtn);
      card.appendChild(actions);
      container.appendChild(card);
    });
  }

  function findProfile(name) {
    const profiles = (state.status && state.status.profiles) || [];
    return profiles.find((profile) => profile.name === name) || null;
  }

  async function openSession(profileName, button) {
    if (button) button.disabled = true;
    try {
      await api('/api/sessions', { method: 'POST', body: JSON.stringify({ profile: profileName }) });
      await refreshStatus();
    } catch (err) {
      showError(err);
    } finally {
      if (button) button.disabled = false;
    }
  }

  function renderSessions() {
    const sessions = (state.status && state.status.sessions) || [];
    els['session-count'].textContent = String(sessions.length);
    const key = JSON.stringify(sessions.map((s) => ({ id: s.sessionId, profile: s.profile, state: s.state, role: s.role })));
    if (key === state.sessionsKey) return;
    state.sessionsKey = key;
    const container = els.sessions;
    container.textContent = '';
    if (!sessions.length) {
      container.appendChild(createEl('div', 'empty', '暂无会话：在 Profiles 中点击 Open 打开一个'));
      return;
    }
    sessions.forEach((session) => {
      const card = createEl('div', 'session');
      const head = createEl('div', 'session-head');
      head.appendChild(createEl('span', 'session-id', session.sessionId));
      head.appendChild(createEl('span', 'state-badge', session.profile));
      head.appendChild(createEl('span', 'state-badge', session.role));
      const stateBadge = createEl('span', 'state-badge state-' + session.state, session.state);
      head.appendChild(stateBadge);
      card.appendChild(head);

      const actions = createEl('div', 'session-actions');
      const profile = findProfile(session.profile);
      const sends = (profile && profile.sends) || [];
      if (sends.length) {
        const select = createEl('select');
        select.setAttribute('aria-label', '选择要发送的消息');
        sends.forEach((send) => {
          const option = createEl('option', '', send.name + ' (S' + send.stream + 'F' + send.function + ')');
          option.value = send.name;
          select.appendChild(option);
        });
        if (state.sendSelections.has(session.sessionId)) {
          const previous = state.sendSelections.get(session.sessionId);
          if (sends.some((send) => send.name === previous)) {
            select.value = previous;
          }
        }
        select.addEventListener('change', () => state.sendSelections.set(session.sessionId, select.value));
        const sendBtn = createEl('button', 'btn btn-primary', 'Send');
        sendBtn.type = 'button';
        sendBtn.addEventListener('click', () => sendNamed(session.sessionId, select.value, sendBtn, resultSpan));
        actions.appendChild(select);
        actions.appendChild(sendBtn);
        const resultSpan = createEl('span', 'send-result', state.sendResults.get(session.sessionId)?.text || '');
        if (state.sendResults.has(session.sessionId)) {
          resultSpan.classList.add(state.sendResults.get(session.sessionId).cls);
        }
        actions.appendChild(resultSpan);
      } else {
        actions.appendChild(createEl('span', 'profile-sub', '该 profile 没有配置 sends'));
      }

      const closeBtn = createEl('button', 'btn btn-danger', 'Close');
      closeBtn.type = 'button';
      closeBtn.addEventListener('click', () => closeSession(session.sessionId, closeBtn));
      actions.appendChild(closeBtn);
      card.appendChild(actions);
      container.appendChild(card);
    });
  }

  async function sendNamed(sessionId, name, button, resultSpan) {
    if (!name) return;
    if (button) button.disabled = true;
    try {
      const data = await api('/api/sessions/' + encodeURIComponent(sessionId) + '/send', {
        method: 'POST',
        body: JSON.stringify({ name }),
      });
      const ok = data.status === 'Queued';
      const text = data.status + ' (sysb=' + data.systemBytes + ')';
      if (resultSpan) {
        resultSpan.textContent = text;
        resultSpan.className = 'send-result ' + (ok ? 'ok' : 'warn');
      }
      state.sendResults.set(sessionId, { text, cls: ok ? 'ok' : 'warn' });
    } catch (err) {
      const message = '[' + (err.code || 'error') + '] ' + (err.message || '');
      if (resultSpan) {
        resultSpan.textContent = message;
        resultSpan.className = 'send-result err';
      }
      state.sendResults.set(sessionId, { text: message, cls: 'err' });
      showError(err);
    } finally {
      if (button) button.disabled = false;
    }
  }

  async function closeSession(sessionId, button) {
    if (button) button.disabled = true;
    try {
      await api('/api/sessions/' + encodeURIComponent(sessionId) + '/close', { method: 'POST', body: '{}' });
      await refreshStatus();
    } catch (err) {
      showError(err);
    } finally {
      if (button) button.disabled = false;
    }
  }

  function updateSessionFilter() {
    const sessions = (state.status && state.status.sessions) || [];
    const select = els['filter-session'];
    const current = select.value;
    const ids = sessions.map((session) => session.sessionId);
    const existing = Array.from(select.options).slice(1).map((option) => option.value);
    if (ids.length === existing.length && ids.every((id, i) => id === existing[i])) {
      return;
    }
    select.textContent = '';
    const all = createEl('option', '', '全部');
    all.value = '';
    select.appendChild(all);
    ids.forEach((id) => {
      const option = createEl('option', '', id);
      option.value = id;
      select.appendChild(option);
    });
    if (ids.includes(current)) {
      select.value = current;
    }
  }

  async function refreshStatus() {
    try {
      const data = await api('/api/status');
      state.status = data;
      state.lastPollError = '';
      renderHeader();
      renderProfiles();
      renderSessions();
      updateSessionFilter();
    } catch (err) {
      const key = (err.code || 'error') + ':' + (err.message || '');
      state.lastPollError = key;
      renderHeader();
      if (key !== state.lastShownPollError) {
        state.lastShownPollError = key;
        showError(err);
      }
    }
  }

  function currentFilterQuery() {
    const params = new URLSearchParams();
    const kind = els['filter-kind'].value;
    const session = els['filter-session'].value;
    const stream = els['filter-stream'].value.trim();
    const fn = els['filter-function'].value.trim();
    const event = els['filter-event'].value.trim();
    if (kind) params.set('kind', kind);
    if (session) params.set('sessionId', session);
    if (stream !== '') params.set('stream', stream);
    if (fn !== '') params.set('function', fn);
    if (event) params.set('event', event);
    return params;
  }

  function stopLive() {
    if (state.liveAbort) {
      const controller = state.liveAbort;
      state.liveAbort = null;
      controller.abort();
    }
    if (state.liveTimer) {
      clearTimeout(state.liveTimer);
      state.liveTimer = null;
    }
  }

  function scheduleReconnect() {
    if (!state.liveEnabled || state.liveTimer) return;
    state.liveTimer = setTimeout(() => {
      state.liveTimer = null;
      loadSnapshot();
    }, 1000);
  }

  function startLive() {
    stopLive();
    if (!state.liveEnabled) return;
    const controller = new AbortController();
    state.liveAbort = controller;
    const params = currentFilterQuery();
    params.set('afterLine', String(state.lastNextLine));
    connectSse(params, controller).catch((err) => {
      if (!controller.signal.aborted) {
        scheduleReconnect();
      }
    });
  }

  async function connectSse(params, controller) {
    let response;
    try {
      response = await fetch('/api/logs/stream?' + params.toString(), {
        headers: { Authorization: 'Bearer ' + state.token },
        signal: controller.signal,
      });
    } catch (err) {
      if (controller.signal.aborted) return;
      throw err;
    }
    if (!response.ok || !response.body) {
      throw { code: 'stream_error', message: '日志流连接失败 HTTP ' + response.status };
    }
    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    let buffer = '';
    try {
      while (true) {
        const chunk = await reader.read();
        if (chunk.done) break;
        buffer += decoder.decode(chunk.value, { stream: true });
        let index;
        while ((index = buffer.indexOf('\n\n')) >= 0) {
          const block = buffer.slice(0, index);
          buffer = buffer.slice(index + 2);
          handleSseBlock(block);
        }
      }
    } catch (err) {
      if (controller.signal.aborted) return;
      throw err;
    }
    if (!controller.signal.aborted && state.liveEnabled) {
      scheduleReconnect();
    }
  }

  function handleSseBlock(block) {
    const dataLines = [];
    block.split(/\r?\n/).forEach((line) => {
      if (line.startsWith('data:')) {
        dataLines.push(line.slice(5).trimStart());
      }
    });
    if (!dataLines.length) return;
    let entry;
    try {
      entry = JSON.parse(dataLines.join('\n'));
    } catch (err) {
      return;
    }
    state.logs.push(entry);
    if (state.logs.length > MAX_LOGS) {
      state.logs.splice(0, state.logs.length - MAX_LOGS);
    }
    renderLogsSoon();
  }

  async function loadSnapshot() {
    stopLive();
    try {
      const params = currentFilterQuery();
      params.set('limit', String(MAX_LOGS));
      params.set('offset', '0');
      let data = await api('/api/logs?' + params.toString());
      if (data.total > MAX_LOGS) {
        const tailParams = currentFilterQuery();
        tailParams.set('limit', String(MAX_LOGS));
        tailParams.set('offset', String(data.total - MAX_LOGS));
        data = await api('/api/logs?' + tailParams.toString());
      }
      state.logs = data.entries || [];
      state.lastNextLine = data.nextLine || 0;
      state.stickToBottom = true;
      els['scroll-bottom'].classList.add('hidden');
      renderLogs(true);
      if (state.liveEnabled) {
        startLive();
      }
    } catch (err) {
      showError(err);
    }
  }

  function renderLogsSoon() {
    if (state.logRenderScheduled) return;
    state.logRenderScheduled = true;
    requestAnimationFrame(() => {
      state.logRenderScheduled = false;
      renderLogs(false);
    });
  }

  function buildLogRow(entry) {
    const row = createEl('div', 'log-row');
    const line = createEl('div', 'log-line');
    line.appendChild(createEl('span', 'log-time', formatTime(entry.ts)));
    if (entry.ts) line.title = entry.ts;
    const kind = entry.kind || 'unknown';
    line.appendChild(createEl('span', 'kind-badge kind-' + kind, kind));
    if (entry.sessionId) line.appendChild(createEl('span', 'log-session', entry.sessionId));
    const summary = [];
    if (entry.event) summary.push('event=' + entry.event);
    if (entry.header) {
      const header = entry.header;
      summary.push('S' + header.stream + 'F' + header.function + ' W=' + (header.w ? '1' : '0') + ' sysb=' + header.systemBytes + ' dev=' + header.deviceId);
    }
    if (entry.source) summary.push('source=' + entry.source);
    if (entry.code) summary.push(entry.code + (entry.message ? ': ' + entry.message : ''));
    if (kind === 'meta') {
      if (entry.format) summary.push('format=' + entry.format);
      if (entry.version !== undefined) summary.push('version=' + entry.version);
    }
    if (summary.length) {
      line.appendChild(createEl('span', 'log-summary', summary.join('  ')));
    }
    row.appendChild(line);

    if (entry.rawHex) {
      row.appendChild(createEl('div', 'profile-sub', 'rawHex=' + entry.rawHex));
    }

    const hasBody = Object.prototype.hasOwnProperty.call(entry, 'body');
    if (hasBody && entry.body !== null && entry.body !== undefined) {
      const details = createEl('details');
      details.appendChild(createEl('summary', '', 'body'));
      details.appendChild(createEl('pre', '', jsonText(entry.body)));
      row.appendChild(details);
    } else if (hasBody) {
      row.appendChild(createEl('div', 'profile-sub', 'body: null'));
    }

    if (kind === 'error') {
      const details = createEl('details');
      details.appendChild(createEl('summary', '', 'raw JSON'));
      details.appendChild(createEl('pre', '', jsonText(entry)));
      row.appendChild(details);
    }
    return row;
  }

  function renderLogs(forceScroll) {
    const container = els.logs;
    els['log-count'].textContent = String(state.logs.length);
    if (forceScroll) {
      state.stickToBottom = true;
      els['scroll-bottom'].classList.add('hidden');
    }
    container.textContent = '';
    if (!state.logs.length) {
      container.appendChild(createEl('div', 'empty', '暂无日志'));
    } else {
      const fragment = document.createDocumentFragment();
      state.logs.forEach((entry) => fragment.appendChild(buildLogRow(entry)));
      container.appendChild(fragment);
    }
    if (forceScroll || state.stickToBottom) {
      container.scrollTop = container.scrollHeight;
    }
  }

  function updateScrollState() {
    const container = els.logs;
    const nearBottom = container.scrollHeight - container.scrollTop - container.clientHeight < 60;
    state.stickToBottom = nearBottom;
    els['scroll-bottom'].classList.toggle('hidden', nearBottom);
  }

  function bindEvents() {
    els['refresh-btn'].addEventListener('click', async () => {
      await refreshStatus();
      await loadSnapshot();
    });
    els['banner-close'].addEventListener('click', hideBanner);
    els['filter-apply'].addEventListener('click', () => loadSnapshot());
    els['filter-clear'].addEventListener('click', () => {
      state.logs = [];
      renderLogs(false);
    });
    els['filter-live'].addEventListener('change', () => {
      state.liveEnabled = els['filter-live'].checked;
      if (state.liveEnabled) {
        loadSnapshot();
      } else {
        stopLive();
      }
    });
    ['filter-stream', 'filter-function', 'filter-event'].forEach((id) => {
      els[id].addEventListener('keydown', (event) => {
        if (event.key === 'Enter') loadSnapshot();
      });
    });
    els.logs.addEventListener('scroll', updateScrollState, { passive: true });
    els['scroll-bottom'].addEventListener('click', () => {
      state.stickToBottom = true;
      els.logs.scrollTop = els.logs.scrollHeight;
      els['scroll-bottom'].classList.add('hidden');
    });
  }

  async function init() {
    cacheElements();
    bindEvents();
    state.token = readToken();
    if (!state.token) {
      showError('缺少 token：请使用 secssim start 输出中的 uiUrl（包含 #token=...）打开页面。');
      els['host-state'].className = 'dot dot-err';
      return;
    }
    await refreshStatus();
    await loadSnapshot();
    setInterval(refreshStatus, 1000);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();

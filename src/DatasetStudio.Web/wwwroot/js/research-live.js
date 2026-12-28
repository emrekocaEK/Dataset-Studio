/* ==========================================================================
   Dataset Studio — Research Jobs Live Monitoring (SignalR + Polling Fallback)
   ========================================================================== */
(function () {
  'use strict';

  const JOB_STATUS_NAMES = ['Queued', 'Running', 'Paused', 'Stopped', 'Completed', 'Failed'];
  const REQUESTED_ACTION_NAMES = ['None', 'Pause', 'Stop'];
  const EVENT_LEVEL_NAMES = ['Info', 'Success', 'Warning', 'Error'];
  const DISCOVERY_METHOD_NAMES = ['UserInput', 'Crawl', 'Tavily', 'Firecrawl', 'GeminiSearch', 'HuggingFace', 'GitHub', 'Upload', 'Kaggle', 'Uci', 'Zenodo'];
  const SOURCE_STATUS_NAMES = ['Pending', 'Fetching', 'Done', 'Failed', 'Skipped', 'NoData'];
  const DOCUMENT_KIND_NAMES = ['Unknown', 'Html', 'Csv', 'Json', 'Jsonl', 'Xlsx', 'Pdf', 'Parquet', 'Text', 'Zip'];
  const PROCESSING_STAGE_NAMES = ['Discovered', 'DownloadStarted', 'DownloadCompleted', 'Parsing', 'Parsed', 'NoDataFound', 'Validating', 'Completed', 'Failed'];

  const POLL_INTERVAL_MS = 5000;
  const MAX_CHART_POINTS = 60;
  const MAX_LOG_ITEMS = 500;
  const RING_RADIUS = 58;
  const RING_CIRCUMFERENCE = 2 * Math.PI * RING_RADIUS;

  function normalizeEnum(val, names, fallback) {
    if (val === null || val === undefined) return fallback;
    if (typeof val === 'number' && val >= 0 && val < names.length) return names[val];
    if (typeof val === 'string') {
      const asNum = Number(val);
      if (val.trim() !== '' && Number.isInteger(asNum) && asNum >= 0 && asNum < names.length) {
        return names[asNum];
      }
      const match = names.find(n => n.toLowerCase() === val.toLowerCase());
      return match || val;
    }
    return fallback;
  }

  function formatElapsed(totalSeconds) {
    const secs = Math.max(0, Math.floor(Number(totalSeconds) || 0));
    const h = Math.floor(secs / 3600);
    const m = Math.floor((secs % 3600) / 60);
    const s = secs % 60;
    const mm = String(m).padStart(2, '0');
    const ss = String(s).padStart(2, '0');
    return h > 0 ? `${String(h).padStart(2, '0')}:${mm}:${ss}` : `${mm}:${ss}`;
  }

  function formatTime(isoString) {
    if (!isoString) return '';
    const d = new Date(isoString);
    if (Number.isNaN(d.getTime())) return '';
    return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  }

  function safeHttpUrl(raw) {
    if (!raw || typeof raw !== 'string') return null;
    try {
      const parsed = new URL(raw, window.location.origin);
      if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
        return parsed.href;
      }
    } catch {
      return null;
    }
    return null;
  }

  function statusBadgeMeta(statusName, labels) {
    const map = {
      Running: { cls: 'ds-badge-blue', pulse: true, text: labels.running || 'Running' },
      Queued: { cls: 'ds-badge-cyan', pulse: false, text: labels.queued || 'Queued' },
      Paused: { cls: 'ds-badge-amber', pulse: false, text: labels.paused || 'Paused' },
      Stopped: { cls: 'ds-badge-slate', pulse: false, text: labels.stopped || 'Stopped' },
      Completed: { cls: 'ds-badge-emerald', pulse: false, text: labels.completed || 'Completed' },
      Failed: { cls: 'ds-badge-rose', pulse: false, text: labels.failed || 'Failed' },
      Pending: { cls: 'ds-badge-slate', pulse: false, text: labels.pending || 'Pending' },
      Fetching: { cls: 'ds-badge-blue', pulse: true, text: labels.fetching || 'Fetching' },
      Done: { cls: 'ds-badge-emerald', pulse: false, text: labels.done || 'Done' },
      Skipped: { cls: 'ds-badge-amber', pulse: false, text: labels.skipped || 'Skipped' },
      NoData: { cls: 'ds-badge-amber', pulse: false, text: labels.noData || 'Veri Bulunamadı' }
    };
    return map[statusName] || { cls: 'ds-badge-slate', pulse: false, text: statusName || 'Unknown' };
  }

  function renderBadge(container, statusName, labels) {
    if (!container) return;
    const meta = statusBadgeMeta(statusName, labels);
    container.innerHTML = '';
    const span = document.createElement('span');
    span.className = `ds-badge ${meta.cls}`;
    const dot = document.createElement('span');
    dot.className = meta.pulse ? 'ds-dot ds-dot-pulse' : 'ds-dot';
    const text = document.createElement('span');
    text.textContent = meta.text;
    span.appendChild(dot);
    span.appendChild(text);
    container.appendChild(span);
  }

  function getChartPalette() {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    return {
      isDark,
      text: isDark ? '#94a3b8' : '#64748b',
      grid: isDark ? 'rgba(148, 163, 184, 0.12)' : 'rgba(15, 23, 42, 0.06)',
      tooltipBg: isDark ? '#0f172a' : '#ffffff',
      tooltipText: isDark ? '#f1f5f9' : '#0f172a',
      tooltipBorder: isDark ? 'rgba(148, 163, 184, 0.25)' : 'rgba(15, 23, 42, 0.10)'
    };
  }

  function createActionButtonHandler(getEndpoint, onSuccess, labels) {
    return async function (btn) {
      const action = btn.dataset.jobAction;
      const jobId = btn.dataset.jobId;
      if (!action || !jobId || btn.disabled) return;

      if (action === 'Stop' && window.DS && typeof window.DS.confirm === 'function') {
        const confirmed = await window.DS.confirm(
          labels.confirmStopTitle || 'Stop research job?',
          labels.confirmStopBody || 'The running job will stop after the current operation finishes.',
          {
            confirmText: labels.stop || 'Stop',
            cancelText: labels.cancel || 'Cancel',
            danger: true
          }
        );
        if (!confirmed) return;
      }

      const originalChildren = Array.from(btn.childNodes);
      btn.disabled = true;
      const spinner = document.createElement('span');
      spinner.className = 'spinner-border spinner-border-sm me-1';
      spinner.setAttribute('role', 'status');
      spinner.setAttribute('aria-hidden', 'true');
      btn.prepend(spinner);

      try {
        const url = getEndpoint(action, jobId);
        const res = await window.DS.fetchJson(url, { method: 'POST' });
        if (window.DS && window.DS.toast) {
          window.DS.toast(res.message || 'Done', 'success');
        }
        if (typeof onSuccess === 'function') {
          onSuccess(action, jobId, res);
        }
      } catch (err) {
        if (window.DS && window.DS.toast) {
          window.DS.toast(err.message || labels.actionFailed || 'Action failed.', 'danger');
        }
      } finally {
        btn.disabled = false;
        btn.replaceChildren(...originalChildren);
      }
    };
  }

  /* ========================================================================
     1) Live Monitoring Details Page
     ======================================================================== */
  function initDetailsPage() {
    const root = document.querySelector('[data-ds-research-monitor]');
    if (!root) return;

    const bootstrapEl = document.getElementById('ds-job-bootstrap');
    if (!bootstrapEl) return;

    let bootstrap;
    try {
      bootstrap = JSON.parse(bootstrapEl.textContent || '{}');
    } catch {
      return;
    }

    const jobId = bootstrap.jobId;
    if (!jobId) return;

    const labels = bootstrap.labels || {};
    const statusLabels = bootstrap.statusLabels || {};

    const state = {
      status: normalizeEnum(bootstrap.status, JOB_STATUS_NAMES, 'Queued'),
      requestedAction: normalizeEnum(bootstrap.requestedAction, REQUESTED_ACTION_NAMES, 'None'),
      elapsedSeconds: Number(bootstrap.elapsedSeconds) || 0,
      lastElapsedSyncMs: Date.now(),
      durationMinutes: bootstrap.durationMinutes ? Number(bootstrap.durationMinutes) : null,
      discoveredCount: Number(bootstrap.discoveredCount) || 0,
      processedCount: Number(bootstrap.processedCount) || 0,
      succeededCount: Number(bootstrap.succeededCount) || 0,
      failedCount: Number(bootstrap.failedCount) || 0,
      recordCount: Number(bootstrap.recordCount) || 0,
      progressPercent: Number(bootstrap.progressPercent) || 0,
      stopReason: bootstrap.stopReason || null,
      lastError: bootstrap.lastError || null,
      autoScroll: true,
      logFilter: 'All',
      sourceFilter: '',
      seenEventIds: new Set(),
      lastEventTs: null,
      pollTimer: null,
      sourcesThrottleTimer: null,
      connectionMode: 'connecting',
      chartPoints: []
    };

    // DOM elements
    const elConnPill = document.getElementById('ds-conn-pill');
    const elStatusWrap = document.getElementById('ds-job-status-wrap');
    const elRequestedWrap = document.getElementById('ds-requested-action-wrap');
    const elStopReasonWrap = document.getElementById('ds-stop-reason-wrap');
    const elStopReasonText = document.getElementById('ds-stop-reason-text');
    const elErrorBanner = document.getElementById('ds-job-error-banner');
    const elErrorText = document.getElementById('ds-job-error-text');

    const elRingFg = document.getElementById('ds-ring-fg');
    const elRingPercent = document.getElementById('ds-ring-percent');
    const elRingMode = document.getElementById('ds-ring-mode');

    const elKpiElapsed = document.getElementById('ds-kpi-elapsed');
    const elKpiDiscovered = document.getElementById('ds-kpi-discovered');
    const elKpiProcessed = document.getElementById('ds-kpi-processed');
    const elKpiRecords = document.getElementById('ds-kpi-records');
    const elKpiSucceeded = document.getElementById('ds-kpi-succeeded');
    const elKpiFailed = document.getElementById('ds-kpi-failed');

    const elTerminal = document.getElementById('ds-terminal-log');
    const elTerminalEmpty = document.getElementById('ds-terminal-empty');
    const elLogCount = document.getElementById('ds-log-count');
    const elAutoScrollBtn = document.getElementById('ds-autoscroll-toggle');
    const elClearLogBtn = document.getElementById('ds-clear-log');

    const elSourcesBody = document.getElementById('ds-sources-body');
    const elSourcesCount = document.getElementById('ds-sources-count');
    const elSourcesRefreshBtn = document.getElementById('ds-sources-refresh');
    const elChartPointsCount = document.getElementById('ds-chart-points-count');

    const actionButtons = Array.from(document.querySelectorAll('[data-job-action]'));

    // Set SVG ring geometry
    if (elRingFg) {
      elRingFg.style.strokeDasharray = `${RING_CIRCUMFERENCE}`;
    }

    function setConnectionMode(mode) {
      state.connectionMode = mode;
      if (!elConnPill) return;
      elConnPill.innerHTML = '';
      const dot = document.createElement('span');
      const txt = document.createElement('span');

      if (mode === 'live') {
        elConnPill.className = 'ds-badge ds-badge-emerald';
        dot.className = 'ds-dot ds-dot-pulse';
        txt.textContent = labels.live || 'Live';
      } else if (mode === 'polling') {
        elConnPill.className = 'ds-badge ds-badge-amber';
        dot.className = 'ds-dot ds-dot-pulse';
        txt.textContent = labels.polling || 'Polling';
      } else if (mode === 'offline') {
        elConnPill.className = 'ds-badge ds-badge-rose';
        dot.className = 'ds-dot';
        txt.textContent = labels.disconnected || 'Offline';
      } else {
        elConnPill.className = 'ds-badge ds-badge-slate';
        dot.className = 'ds-dot';
        txt.textContent = labels.connecting || 'Connecting...';
      }
      elConnPill.appendChild(dot);
      elConnPill.appendChild(txt);
    }

    function computeEffectiveElapsed() {
      if (state.status === 'Running') {
        const deltaSec = Math.max(0, (Date.now() - state.lastElapsedSyncMs) / 1000);
        return state.elapsedSeconds + deltaSec;
      }
      return state.elapsedSeconds;
    }

    function computeRingPercent(effectiveElapsed) {
      if (state.status === 'Completed') return 100;
      if (state.durationMinutes && state.durationMinutes > 0) {
        return Math.min(100, Math.max(0, (effectiveElapsed / (state.durationMinutes * 60)) * 100));
      }
      if (state.discoveredCount > 0) {
        return Math.min(100, Math.max(0, (state.processedCount / state.discoveredCount) * 100));
      }
      return Math.min(100, Math.max(0, state.progressPercent));
    }

    function updateRingUI(effectiveElapsed) {
      const pct = computeRingPercent(effectiveElapsed);
      if (elRingFg) {
        const offset = RING_CIRCUMFERENCE - (pct / 100) * RING_CIRCUMFERENCE;
        elRingFg.style.strokeDashoffset = `${offset.toFixed(2)}`;
      }
      if (elRingPercent) {
        elRingPercent.textContent = `${Math.round(pct)}%`;
      }
      if (elRingMode) {
        elRingMode.textContent = state.durationMinutes && state.durationMinutes > 0
          ? (labels.progressModeTime || 'Time-based')
          : (labels.progressModeSources || 'Source-based');
      }
    }

    function updateActionButtonsUI() {
      const st = state.status;
      actionButtons.forEach(btn => {
        const action = btn.dataset.jobAction;
        let visible = false;
        if (action === 'Pause') visible = st === 'Queued' || st === 'Running';
        else if (action === 'Resume') visible = st === 'Paused' || st === 'Stopped' || st === 'Failed';
        else if (action === 'Stop') visible = st === 'Queued' || st === 'Running' || st === 'Paused';
        else if (action === 'Retry') visible = state.failedCount > 0 && st !== 'Queued' && st !== 'Running';
        else if (action === 'Continue') visible = st === 'Completed' || st === 'Stopped' || st === 'Failed' || st === 'Paused';

        btn.classList.toggle('d-none', !visible);
      });

      if (elRequestedWrap) {
        if (state.status === 'Running' && (state.requestedAction === 'Pause' || state.requestedAction === 'Stop')) {
          elRequestedWrap.classList.remove('d-none');
          elRequestedWrap.textContent = state.requestedAction === 'Pause'
            ? (labels.pauseRequested || 'Pause requested')
            : (labels.stopRequested || 'Stop requested');
        } else {
          elRequestedWrap.classList.add('d-none');
        }
      }
    }

    function updateStatusAndAlertsUI() {
      renderBadge(elStatusWrap, state.status, statusLabels);

      if (elStopReasonWrap && elStopReasonText) {
        if (state.stopReason) {
          elStopReasonText.textContent = state.stopReason;
          elStopReasonWrap.classList.remove('d-none');
        } else {
          elStopReasonWrap.classList.add('d-none');
        }
      }

      if (elErrorBanner && elErrorText) {
        if (state.lastError) {
          elErrorText.textContent = state.lastError;
          elErrorBanner.classList.remove('d-none');
        } else {
          elErrorBanner.classList.add('d-none');
        }
      }

      updateActionButtonsUI();
    }

    function updateKpisUI() {
      const effElapsed = computeEffectiveElapsed();
      if (elKpiElapsed) elKpiElapsed.textContent = formatElapsed(effElapsed);
      if (elKpiDiscovered) elKpiDiscovered.textContent = state.discoveredCount.toLocaleString();
      if (elKpiProcessed) elKpiProcessed.textContent = state.processedCount.toLocaleString();
      if (elKpiRecords) elKpiRecords.textContent = state.recordCount.toLocaleString();
      if (elKpiSucceeded) elKpiSucceeded.textContent = state.succeededCount.toLocaleString();
      if (elKpiFailed) elKpiFailed.textContent = state.failedCount.toLocaleString();
      updateRingUI(effElapsed);
    }

    // Real-time Chart.js area chart
    let liveChart = null;
    function initLiveChart() {
      const canvas = document.getElementById('ds-live-records-chart');
      if (!canvas || !window.Chart) return;
      const ctx = canvas.getContext('2d');
      const palette = getChartPalette();

      const startIso = bootstrap.startedAt || bootstrap.createdAt || new Date().toISOString();
      const startLabel = formatTime(startIso) || '00:00:00';
      const nowLabel = formatTime(new Date().toISOString()) || 'Now';

      state.chartPoints = [{ label: startLabel, value: 0 }];
      if (state.recordCount > 0 || startLabel !== nowLabel) {
        state.chartPoints.push({ label: nowLabel, value: state.recordCount });
      }

      const gradient = ctx.createLinearGradient(0, 0, 0, 220);
      gradient.addColorStop(0, 'rgba(6, 182, 212, 0.32)');
      gradient.addColorStop(0.55, 'rgba(59, 130, 246, 0.14)');
      gradient.addColorStop(1, 'rgba(59, 130, 246, 0.01)');

      liveChart = new window.Chart(ctx, {
        type: 'line',
        data: {
          labels: state.chartPoints.map(p => p.label),
          datasets: [{
            label: labels.chartSeries || 'Records',
            data: state.chartPoints.map(p => p.value),
            borderColor: '#06b6d4',
            backgroundColor: gradient,
            borderWidth: 2.5,
            fill: true,
            tension: 0.35,
            pointRadius: 2.5,
            pointHoverRadius: 5,
            pointBackgroundColor: '#3b82f6'
          }]
        },
        options: {
          responsive: true,
          maintainAspectRatio: false,
          animation: { duration: 250 },
          interaction: { mode: 'index', intersect: false },
          plugins: {
            legend: { display: false },
            tooltip: {
              backgroundColor: palette.tooltipBg,
              titleColor: palette.tooltipText,
              bodyColor: palette.tooltipText,
              borderColor: palette.tooltipBorder,
              borderWidth: 1,
              padding: 10,
              cornerRadius: 10
            }
          },
          scales: {
            x: {
              grid: { display: false },
              ticks: { color: palette.text, maxRotation: 0, autoSkip: true, maxTicksLimit: 8, font: { size: 11 } }
            },
            y: {
              beginAtZero: true,
              grid: { color: palette.grid },
              border: { display: false },
              ticks: { color: palette.text, precision: 0, font: { size: 11 } }
            }
          }
        }
      });

      updateChartPointsLabel();
      window.addEventListener('ds:themechange', () => {
        if (!liveChart) return;
        const p = getChartPalette();
        liveChart.options.plugins.tooltip.backgroundColor = p.tooltipBg;
        liveChart.options.plugins.tooltip.titleColor = p.tooltipText;
        liveChart.options.plugins.tooltip.bodyColor = p.tooltipText;
        liveChart.options.plugins.tooltip.borderColor = p.tooltipBorder;
        liveChart.options.scales.x.ticks.color = p.text;
        liveChart.options.scales.y.ticks.color = p.text;
        liveChart.options.scales.y.grid.color = p.grid;
        liveChart.update('none');
      });
    }

    function updateChartPointsLabel() {
      if (elChartPointsCount) {
        elChartPointsCount.textContent = `${state.chartPoints.length} ${labels.chartPoints || 'points'}`;
      }
    }

    function pushChartPoint(timestamp, recordCount) {
      if (!liveChart) return;
      const lbl = formatTime(timestamp || new Date().toISOString());
      const val = Number(recordCount) || 0;
      const last = state.chartPoints[state.chartPoints.length - 1];
      if (last && last.label === lbl) {
        last.value = val;
        liveChart.data.datasets[0].data[liveChart.data.datasets[0].data.length - 1] = val;
      } else {
        state.chartPoints.push({ label: lbl, value: val });
        liveChart.data.labels.push(lbl);
        liveChart.data.datasets[0].data.push(val);
        if (state.chartPoints.length > MAX_CHART_POINTS) {
          state.chartPoints.shift();
          liveChart.data.labels.shift();
          liveChart.data.datasets[0].data.shift();
        }
      }
      liveChart.update();
      updateChartPointsLabel();
    }

    function applyProgress(dto) {
      if (!dto) return;
      if (dto.status !== undefined && dto.status !== null) {
        state.status = normalizeEnum(dto.status, JOB_STATUS_NAMES, state.status);
      }
      if (dto.requestedAction !== undefined && dto.requestedAction !== null) {
        state.requestedAction = normalizeEnum(dto.requestedAction, REQUESTED_ACTION_NAMES, state.requestedAction);
      }
      if (dto.elapsedSeconds !== undefined) {
        state.elapsedSeconds = Number(dto.elapsedSeconds) || 0;
        state.lastElapsedSyncMs = Date.now();
      }
      if (dto.durationMinutes !== undefined) {
        state.durationMinutes = dto.durationMinutes ? Number(dto.durationMinutes) : null;
      }
      if (dto.discoveredCount !== undefined) state.discoveredCount = Number(dto.discoveredCount) || 0;
      if (dto.processedCount !== undefined) state.processedCount = Number(dto.processedCount) || 0;
      if (dto.succeededCount !== undefined) state.succeededCount = Number(dto.succeededCount) || 0;
      if (dto.failedCount !== undefined) state.failedCount = Number(dto.failedCount) || 0;
      if (dto.recordCount !== undefined) state.recordCount = Number(dto.recordCount) || 0;
      if (dto.progressPercent !== undefined) state.progressPercent = Number(dto.progressPercent) || 0;

      updateKpisUI();
      updateStatusAndAlertsUI();
      pushChartPoint(dto.timestamp, state.recordCount);

      if (state.status === 'Running' || state.status === 'Queued') {
        scheduleSourcesRefresh();
      }
    }

    function applyStatus(dto) {
      if (!dto) return;
      state.status = normalizeEnum(dto.status, JOB_STATUS_NAMES, state.status);
      if (dto.stopReason !== undefined) state.stopReason = dto.stopReason || null;
      if (dto.lastError !== undefined) state.lastError = dto.lastError || null;
      if (state.status !== 'Running') {
        state.requestedAction = 'None';
      }
      updateStatusAndAlertsUI();
      updateKpisUI();
      refreshSources();
    }

    // Event log
    function updateLogCount() {
      if (!elTerminal || !elLogCount) return;
      const lines = elTerminal.querySelectorAll('.ds-log-line').length;
      elLogCount.textContent = String(lines);
      if (elTerminalEmpty) {
        elTerminalEmpty.classList.toggle('d-none', lines > 0);
      }
    }

    function appendEvent(evt) {
      if (!elTerminal || !evt) return;
      const id = evt.id || `${evt.timestamp}-${evt.message}`;
      if (state.seenEventIds.has(id)) return;
      state.seenEventIds.add(id);

      if (evt.timestamp && (!state.lastEventTs || new Date(evt.timestamp) > new Date(state.lastEventTs))) {
        state.lastEventTs = evt.timestamp;
      }

      const level = normalizeEnum(evt.level, EVENT_LEVEL_NAMES, 'Info');
      const levelLower = level.toLowerCase();

      const row = document.createElement('div');
      row.className = 'ds-log-line';
      row.dataset.level = level;
      if (state.logFilter !== 'All' && state.logFilter !== level) {
        row.classList.add('d-none');
      }

      const tsSpan = document.createElement('span');
      tsSpan.className = 'ds-log-ts';
      tsSpan.textContent = formatTime(evt.timestamp);

      const badge = document.createElement('span');
      badge.className = `ds-log-lvl ds-log-lvl-${levelLower}`;
      badge.textContent = level.toUpperCase();

      const msgWrap = document.createElement('span');
      msgWrap.className = 'ds-log-msg';
      msgWrap.textContent = evt.message || '';

      const safeUrl = safeHttpUrl(evt.url);
      if (safeUrl) {
        const space = document.createTextNode(' ');
        const link = document.createElement('a');
        link.href = safeUrl;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.className = 'ds-log-url';
        link.textContent = evt.url;
        msgWrap.appendChild(space);
        msgWrap.appendChild(link);
      }

      row.appendChild(tsSpan);
      row.appendChild(badge);
      row.appendChild(msgWrap);
      elTerminal.appendChild(row);

      while (elTerminal.querySelectorAll('.ds-log-line').length > MAX_LOG_ITEMS) {
        const first = elTerminal.querySelector('.ds-log-line');
        if (first) first.remove();
      }

      updateLogCount();
      if (state.autoScroll) {
        elTerminal.scrollTop = elTerminal.scrollHeight;
      }
    }

    function applyLogFilter(level) {
      state.logFilter = level;
      document.querySelectorAll('[data-log-filter]').forEach(btn => {
        btn.classList.toggle('active', btn.dataset.logFilter === level);
      });
      if (!elTerminal) return;
      elTerminal.querySelectorAll('.ds-log-line').forEach(line => {
        const match = level === 'All' || line.dataset.level === level;
        line.classList.toggle('d-none', !match);
      });
    }

    // Sources table
    function renderSources(items) {
      if (!elSourcesBody) return;
      const list = Array.isArray(items) ? items : [];
      elSourcesBody.innerHTML = '';

      if (elSourcesCount) {
        const tmpl = labels.showingSources || '{0} source(s)';
        elSourcesCount.textContent = tmpl.replace('{0}', list.length.toLocaleString());
      }

      if (list.length === 0) {
        const tr = document.createElement('tr');
        const td = document.createElement('td');
        td.colSpan = 6;
        td.className = 'text-center text-muted py-4 small';
        td.textContent = labels.noSources || 'No sources discovered for this filter yet.';
        tr.appendChild(td);
        elSourcesBody.appendChild(tr);
        return;
      }

      const frag = document.createDocumentFragment();
      list.forEach(src => {
        const statusName = normalizeEnum(src.status, SOURCE_STATUS_NAMES, 'Pending');
        const methodName = normalizeEnum(src.discoveryMethod, DISCOVERY_METHOD_NAMES, 'UserInput');
        const kindName = normalizeEnum(src.documentKind, DOCUMENT_KIND_NAMES, 'Unknown');

        const tr = document.createElement('tr');

        // URL cell
        const tdUrl = document.createElement('td');
        tdUrl.className = 'ds-source-url-cell';
        const safeUrl = safeHttpUrl(src.url);
        if (safeUrl) {
          const a = document.createElement('a');
          a.href = safeUrl;
          a.target = '_blank';
          a.rel = 'noopener noreferrer';
          a.className = 'fw-medium text-truncate d-block';
          a.style.maxWidth = '280px';
          a.title = src.url;
          a.textContent = src.title || src.url;
          tdUrl.appendChild(a);
        } else {
          const div = document.createElement('div');
          div.className = 'fw-medium text-truncate';
          div.style.maxWidth = '280px';
          div.title = src.url || '';
          div.textContent = src.title || src.url || '-';
          tdUrl.appendChild(div);
        }
        const domDiv = document.createElement('div');
        domDiv.className = 'text-muted text-truncate';
        domDiv.style.fontSize = '0.73rem';
        domDiv.style.maxWidth = '280px';
        domDiv.textContent = src.domain || '';
        tdUrl.appendChild(domDiv);

        // Method cell
        const tdMethod = document.createElement('td');
        const methodBadge = document.createElement('span');
        methodBadge.className = 'ds-badge ds-badge-purple';
        methodBadge.textContent = methodName;
        tdMethod.appendChild(methodBadge);

        // Kind cell
        const tdKind = document.createElement('td');
        const kindBadge = document.createElement('span');
        kindBadge.className = 'ds-badge ds-badge-slate';
        kindBadge.textContent = kindName;
        tdKind.appendChild(kindBadge);

        // Status cell + error tooltip
        const tdStatus = document.createElement('td');
        const wrap = document.createElement('div');
        wrap.className = 'd-inline-flex align-items-center gap-1';
        const badgeHost = document.createElement('span');
        renderBadge(badgeHost, statusName, statusLabels);
        wrap.appendChild(badgeHost.firstChild);
        if (src.lastError) {
          const errIcon = document.createElement('i');
          errIcon.className = 'bi bi-exclamation-circle-fill text-danger ms-1';
          errIcon.title = src.lastError;
          wrap.appendChild(errIcon);
        }
        tdStatus.appendChild(wrap);

        // Attempts cell
        const tdAttempts = document.createElement('td');
        tdAttempts.className = 'text-center fw-medium';
        tdAttempts.textContent = String(src.attempts ?? 0);

        // Records cell
        const tdRecords = document.createElement('td');
        tdRecords.className = 'text-end fw-semibold';
        tdRecords.textContent = String(src.recordCount ?? 0);

        tr.appendChild(tdUrl);
        tr.appendChild(tdMethod);
        tr.appendChild(tdKind);
        tr.appendChild(tdStatus);
        tr.appendChild(tdAttempts);
        tr.appendChild(tdRecords);
        frag.appendChild(tr);
      });

      elSourcesBody.appendChild(frag);
    }

    async function refreshSources() {
      const qs = new URLSearchParams({ page: '1', pageSize: '100' });
      if (state.sourceFilter) qs.set('status', state.sourceFilter);
      try {
        const items = await window.DS.fetchJson(`/ResearchJobs/Sources/${encodeURIComponent(jobId)}?${qs.toString()}`);
        renderSources(items);
      } catch {
        // Keep current table intact on transient failure
      }
    }

    function scheduleSourcesRefresh() {
      if (state.sourcesThrottleTimer) return;
      state.sourcesThrottleTimer = setTimeout(() => {
        state.sourcesThrottleTimer = null;
        refreshSources();
      }, 4000);
    }

    // Polling fallback
    async function pollOnce() {
      const eventsQs = new URLSearchParams({ limit: '200' });
      if (state.lastEventTs) eventsQs.set('after', state.lastEventTs);

      const sourcesQs = new URLSearchParams({ page: '1', pageSize: '100' });
      if (state.sourceFilter) sourcesQs.set('status', state.sourceFilter);

      const [progRes, evtRes, srcRes] = await Promise.allSettled([
        window.DS.fetchJson(`/ResearchJobs/Progress/${encodeURIComponent(jobId)}`),
        window.DS.fetchJson(`/ResearchJobs/Events/${encodeURIComponent(jobId)}?${eventsQs.toString()}`),
        window.DS.fetchJson(`/ResearchJobs/Sources/${encodeURIComponent(jobId)}?${sourcesQs.toString()}`)
      ]);

      if (progRes.status === 'fulfilled') applyProgress(progRes.value);
      if (evtRes.status === 'fulfilled' && Array.isArray(evtRes.value)) {
        evtRes.value.forEach(appendEvent);
      }
      if (srcRes.status === 'fulfilled') renderSources(srcRes.value);
    }

    function startPolling() {
      if (state.pollTimer) return;
      setConnectionMode('polling');
      state.pollTimer = setInterval(pollOnce, POLL_INTERVAL_MS);
    }

    function stopPolling() {
      if (!state.pollTimer) return;
      clearInterval(state.pollTimer);
      state.pollTimer = null;
    }

    // Seed initial events & sources
    (bootstrap.initialEvents || []).forEach(appendEvent);
    renderSources(bootstrap.initialSources || []);
    initLiveChart();
    updateStatusAndAlertsUI();
    updateKpisUI();

    // 1s client-side elapsed tick
    setInterval(() => {
      if (state.status === 'Running') {
        const eff = computeEffectiveElapsed();
        if (elKpiElapsed) elKpiElapsed.textContent = formatElapsed(eff);
        if (state.durationMinutes && state.durationMinutes > 0) {
          updateRingUI(eff);
        }
      }
    }, 1000);

    // Wire log controls
    document.querySelectorAll('[data-log-filter]').forEach(btn => {
      btn.addEventListener('click', () => applyLogFilter(btn.dataset.logFilter || 'All'));
    });

    if (elAutoScrollBtn) {
      elAutoScrollBtn.addEventListener('click', () => {
        state.autoScroll = !state.autoScroll;
        elAutoScrollBtn.classList.toggle('active', state.autoScroll);
        const labelSpan = elAutoScrollBtn.querySelector('span');
        if (labelSpan) {
          labelSpan.textContent = state.autoScroll
            ? (labels.autoScrollOn || 'Auto-scroll: On')
            : (labels.autoScrollOff || 'Auto-scroll: Paused');
        }
        if (state.autoScroll && elTerminal) {
          elTerminal.scrollTop = elTerminal.scrollHeight;
        }
      });
    }

    if (elClearLogBtn && elTerminal) {
      elClearLogBtn.addEventListener('click', () => {
        elTerminal.querySelectorAll('.ds-log-line').forEach(el => el.remove());
        updateLogCount();
        if (elTerminalEmpty) {
          elTerminalEmpty.textContent = labels.logCleared || 'Log view cleared. New events will appear here.';
          elTerminalEmpty.classList.remove('d-none');
        }
      });
    }

    // Wire source filter pills & refresh
    document.querySelectorAll('[data-source-filter]').forEach(btn => {
      btn.addEventListener('click', () => {
        state.sourceFilter = btn.dataset.sourceFilter || '';
        document.querySelectorAll('[data-source-filter]').forEach(b => {
          b.classList.toggle('active', b === btn);
        });
        refreshSources();
      });
    });

    if (elSourcesRefreshBtn) {
      elSourcesRefreshBtn.addEventListener('click', async () => {
        const icon = elSourcesRefreshBtn.querySelector('i');
        if (icon) icon.classList.add('ds-spin');
        await refreshSources();
        setTimeout(() => { if (icon) icon.classList.remove('ds-spin'); }, 350);
      });
    }

    // Wire action buttons
    const handleAction = createActionButtonHandler(
      (action, id) => `/ResearchJobs/${action}/${encodeURIComponent(id)}`,
      (action, id, res) => {
        if (res && res.progress) {
          applyProgress(res.progress);
        } else {
          pollOnce();
        }
      },
      labels
    );
    actionButtons.forEach(btn => btn.addEventListener('click', () => handleAction(btn)));

    // SignalR connection with automatic polling fallback
    if (window.signalR) {
      const conn = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/research')
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .build();

      conn.on('progress', applyProgress);
      conn.on('event', appendEvent);
      conn.on('status', applyStatus);

      conn.onreconnecting(() => {
        startPolling();
      });

      conn.onreconnected(async () => {
        try {
          await conn.invoke('JoinJob', jobId);
          stopPolling();
          setConnectionMode('live');
          await pollOnce();
        } catch {
          startPolling();
        }
      });

      conn.onclose(() => {
        startPolling();
      });

      setConnectionMode('connecting');
      conn.start()
        .then(() => conn.invoke('JoinJob', jobId))
        .then(() => {
          stopPolling();
          setConnectionMode('live');
        })
        .catch(() => {
          startPolling();
        });
    } else {
      startPolling();
    }
  }

  /* ========================================================================
     2) Research Jobs Index Page (Live Cards + Quick Controls)
     ======================================================================== */
  function initIndexPage() {
    const root = document.querySelector('[data-ds-research-index]');
    if (!root) return;

    const bootstrapEl = document.getElementById('ds-index-bootstrap');
    let bootstrap = {};
    if (bootstrapEl) {
      try { bootstrap = JSON.parse(bootstrapEl.textContent || '{}'); } catch { }
    }
    const labels = bootstrap.labels || {};
    const statusLabels = bootstrap.statusLabels || {};

    const cardState = new Map();
    document.querySelectorAll('[data-job-card]').forEach(card => {
      const id = card.dataset.jobCard;
      cardState.set(id, {
        el: card,
        status: normalizeEnum(card.dataset.jobStatus, JOB_STATUS_NAMES, 'Queued'),
        elapsedSeconds: Number(card.dataset.jobElapsed) || 0,
        lastSyncMs: Date.now()
      });
    });

    function updateCard(jobId, dto) {
      const entry = cardState.get(jobId);
      if (!entry) return;
      const card = entry.el;

      if (dto.status !== undefined && dto.status !== null) {
        entry.status = normalizeEnum(dto.status, JOB_STATUS_NAMES, entry.status);
        card.dataset.jobStatus = entry.status;
        card.classList.toggle('is-running', entry.status === 'Running');
        renderBadge(card.querySelector('[data-field="status"]'), entry.status, statusLabels);

        card.querySelectorAll('[data-job-action]').forEach(btn => {
          const action = btn.dataset.jobAction;
          let show = false;
          if (action === 'Pause') show = entry.status === 'Queued' || entry.status === 'Running';
          else if (action === 'Resume') show = entry.status === 'Paused' || entry.status === 'Stopped' || entry.status === 'Failed';
          else if (action === 'Stop') show = entry.status === 'Queued' || entry.status === 'Running' || entry.status === 'Paused';
          btn.classList.toggle('d-none', !show);
        });
      }

      if (dto.elapsedSeconds !== undefined) {
        entry.elapsedSeconds = Number(dto.elapsedSeconds) || 0;
        entry.lastSyncMs = Date.now();
        const elElapsed = card.querySelector('[data-field="elapsed"]');
        if (elElapsed) elElapsed.textContent = formatElapsed(entry.elapsedSeconds);
      }

      if (dto.progressPercent !== undefined) {
        const pct = Math.min(100, Math.max(0, Number(dto.progressPercent) || 0));
        const bar = card.querySelector('[data-field="progress-bar"]');
        if (bar) bar.style.width = `${pct.toFixed(1)}%`;
        const pctTxt = card.querySelector('[data-field="progress-text"]');
        if (pctTxt) pctTxt.textContent = `${Math.round(pct)}%`;
      }

      if (dto.discoveredCount !== undefined) {
        const el = card.querySelector('[data-field="discovered"]');
        if (el) el.textContent = Number(dto.discoveredCount).toLocaleString();
      }
      if (dto.processedCount !== undefined) {
        const el = card.querySelector('[data-field="processed"]');
        if (el) el.textContent = Number(dto.processedCount).toLocaleString();
      }
      if (dto.recordCount !== undefined) {
        const el = card.querySelector('[data-field="records"]');
        if (el) el.textContent = Number(dto.recordCount).toLocaleString();
      }
    }

    // 1s tick for Running cards
    setInterval(() => {
      cardState.forEach(entry => {
        if (entry.status === 'Running') {
          const delta = Math.max(0, (Date.now() - entry.lastSyncMs) / 1000);
          const el = entry.el.querySelector('[data-field="elapsed"]');
          if (el) el.textContent = formatElapsed(entry.elapsedSeconds + delta);
        }
      });
    }, 1000);

    // Quick inline Pause/Resume/Stop buttons
    const handleAction = createActionButtonHandler(
      (action, id) => `/ResearchJobs/${action}/${encodeURIComponent(id)}`,
      (action, id, res) => {
        if (res && res.progress) {
          updateCard(id, res.progress);
        }
      },
      labels
    );
    document.querySelectorAll('[data-job-action]').forEach(btn => {
      btn.addEventListener('click', () => handleAction(btn));
    });

    // SignalR updates for dashboard + visible jobs
    if (window.signalR) {
      const pill = document.getElementById('ds-index-live-pill');
      const conn = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/research')
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .build();

      let reloadTimer = null;
      conn.on('progress', dto => {
        if (dto && dto.jobId) updateCard(dto.jobId, dto);
      });
      conn.on('status', dto => {
        if (dto && dto.jobId) updateCard(dto.jobId, dto);
      });
      conn.on('dashboardChanged', () => {
        clearTimeout(reloadTimer);
        reloadTimer = setTimeout(() => {
          window.location.reload();
        }, 2500);
      });

      const joinAll = async () => {
        try {
          await conn.invoke('JoinDashboard');
        } catch { }
        for (const [id] of cardState) {
          try {
            await conn.invoke('JoinJob', id);
          } catch { }
        }
      };

      const setPillLive = (live) => {
        if (!pill) return;
        pill.className = live ? 'ds-badge ds-badge-emerald' : 'ds-badge ds-badge-slate';
        const dot = pill.querySelector('.ds-dot');
        if (dot) dot.classList.toggle('ds-dot-pulse', live);
        const text = pill.querySelector('[data-pill-text]');
        if (text) text.textContent = live ? (labels.live || 'Live') : (labels.connecting || 'Connecting...');
      };

      conn.onreconnected(async () => {
        await joinAll();
        setPillLive(true);
      });
      conn.onreconnecting(() => setPillLive(false));
      conn.onclose(() => setPillLive(false));

      conn.start()
        .then(joinAll)
        .then(() => setPillLive(true))
        .catch(() => setPillLive(false));
    }
  }

  document.addEventListener('DOMContentLoaded', () => {
    initDetailsPage();
    initIndexPage();
  });
})();

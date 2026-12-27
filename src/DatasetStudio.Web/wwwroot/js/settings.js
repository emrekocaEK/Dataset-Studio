/* ==========================================================================
   Dataset Studio — Settings, Integrations, Defaults & Theme Logic
   ========================================================================== */
(function () {
  'use strict';

  const cfg = document.getElementById('settingsConfig');
  if (!cfg) return;

  const saveKeyUrl = cfg.dataset.saveKeyUrl;
  const removeKeyUrl = cfg.dataset.removeKeyUrl;
  const testUrl = cfg.dataset.testUrl;
  const saveDefaultsUrl = cfg.dataset.saveDefaultsUrl;
  const saveThemeUrl = cfg.dataset.saveThemeUrl;
  const i18n = JSON.parse(document.getElementById('settingsI18nData')?.textContent || '{}');

  function fmt(tpl, ...args) {
    return (tpl || '').replace(/\{(\d+)\}/g, (_, i) => args[i] ?? '');
  }

  function setBusy(btn, busy) {
    if (!btn) return;
    btn.disabled = busy;
    if (busy) {
      const sp = document.createElement('span');
      sp.className = 'spinner-border spinner-border-sm me-1';
      sp.dataset.dsSpinner = '1';
      btn.prepend(sp);
    } else {
      btn.querySelector('[data-ds-spinner]')?.remove();
    }
  }

  function updateProviderCard(providerKind, status) {
    const card = document.querySelector(`[data-provider-card="${providerKind}"]`);
    if (!card || !status) return;

    const source = status.source || 'None';
    const isDb = source.toLowerCase() === 'database';
    const isEnv = source.toLowerCase() === 'environment';
    const badge = card.querySelector('[data-status-badge]');
    const text = card.querySelector('[data-status-text]');
    const dot = badge?.querySelector('.ds-dot');

    if (badge) {
      badge.className = `ds-badge mt-1 ${isDb ? 'ds-badge-emerald' : isEnv ? 'ds-badge-cyan' : 'ds-badge-slate'}`;
    }
    if (dot) {
      dot.className = `ds-dot ${isDb ? 'ds-dot-pulse' : ''}`;
    }
    if (text) {
      text.textContent = isDb ? i18n.connected : isEnv ? i18n.envFallback : i18n.notConfigured;
    }

    const maskPill = card.querySelector('[data-key-mask]');
    const maskText = card.querySelector('[data-key-mask-text]');
    if (maskPill && maskText) {
      if (status.maskedKey) {
        maskText.textContent = status.maskedKey;
        maskPill.classList.remove('d-none');
      } else {
        maskText.textContent = '';
        maskPill.classList.add('d-none');
      }
    }

    const updatedEl = card.querySelector('[data-updated-at]');
    if (updatedEl) {
      if (status.updatedAt) {
        updatedEl.textContent = fmt(i18n.updatedAt, new Date(status.updatedAt).toLocaleString());
        updatedEl.classList.remove('d-none');
      } else {
        updatedEl.textContent = '';
        updatedEl.classList.add('d-none');
      }
    }

    const testBtn = card.querySelector('[data-action="test"]');
    if (testBtn) testBtn.disabled = !status.isConfigured;

    const removeBtn = card.querySelector('[data-action="remove"]');
    if (removeBtn) removeBtn.classList.toggle('d-none', !isDb);
  }

  // Modal state
  const modalEl = document.getElementById('providerConfigModal');
  const modalKindInput = document.getElementById('providerModalKind');
  const modalTitleEl = document.getElementById('providerModalTitle');
  const modalKeyInput = document.getElementById('providerModalKeyInput');
  const modalTestMsg = document.getElementById('providerModalTestMsg');
  let activeProviderName = '';
  let bsModal = null;

  function openModal(providerKind, providerName) {
    activeProviderName = providerName;
    modalKindInput.value = providerKind;
    modalTitleEl.textContent = fmt(i18n.modalTitle, providerName);
    modalKeyInput.value = '';
    modalKeyInput.type = 'password';
    const visIcon = document.querySelector('#btnToggleKeyVisibility i');
    if (visIcon) visIcon.className = 'bi bi-eye';
    modalTestMsg.className = 'mt-2 small d-none';
    modalTestMsg.textContent = '';

    bsModal = bsModal || new window.bootstrap.Modal(modalEl);
    bsModal.show();
    setTimeout(() => modalKeyInput.focus(), 200);
  }

  document.getElementById('btnToggleKeyVisibility')?.addEventListener('click', () => {
    const isPwd = modalKeyInput.type === 'password';
    modalKeyInput.type = isPwd ? 'text' : 'password';
    const icon = document.querySelector('#btnToggleKeyVisibility i');
    if (icon) icon.className = isPwd ? 'bi bi-eye-slash' : 'bi bi-eye';
  });

  // Wire integration cards
  document.querySelectorAll('[data-action="configure"]').forEach(btn => {
    btn.addEventListener('click', () => openModal(btn.dataset.provider, btn.dataset.providerName));
  });

  document.querySelectorAll('[data-action="test"]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const provider = btn.dataset.provider;
      const card = btn.closest('[data-provider-card]');
      const resultEl = card?.querySelector('[data-test-result]');
      setBusy(btn, true);
      if (resultEl) resultEl.className = 'mt-2 small d-none';
      try {
        const res = await window.DS.fetchJson(testUrl, {
          method: 'POST',
          body: { provider, candidateKey: null }
        });
        if (resultEl) {
          resultEl.className = `mt-2 small fw-medium ${res.ok ? 'text-success' : 'text-danger'}`;
          resultEl.textContent = res.ok ? `✓ ${i18n.testSuccess}` : `✕ ${fmt(i18n.testFailed, res.error || '')}`;
        }
        window.DS.toast(res.ok ? i18n.testSuccess : fmt(i18n.testFailed, res.error || ''), res.ok ? 'success' : 'danger');
      } catch (err) {
        window.DS.toast(err.message || i18n.requestFailed, 'danger');
      } finally {
        setBusy(btn, false);
      }
    });
  });

  document.querySelectorAll('[data-action="remove"]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const provider = btn.dataset.provider;
      const name = btn.dataset.providerName;
      const ok = await window.DS.confirm(
        fmt(i18n.removeConfirmTitle, name),
        i18n.removeConfirmBody,
        { confirmText: i18n.remove, cancelText: i18n.cancel, danger: true }
      );
      if (!ok) return;

      setBusy(btn, true);
      try {
        const res = await window.DS.fetchJson(removeKeyUrl, {
          method: 'POST',
          body: { provider }
        });
        updateProviderCard(provider, res.status);
        window.DS.toast(fmt(i18n.removedToast, name), 'success');
      } catch (err) {
        window.DS.toast(err.message || i18n.requestFailed, 'danger');
      } finally {
        setBusy(btn, false);
      }
    });
  });

  // Modal Test button
  const btnModalTest = document.getElementById('btnModalTestKey');
  btnModalTest?.addEventListener('click', async () => {
    const provider = modalKindInput.value;
    const candidateKey = modalKeyInput.value.trim();
    if (!candidateKey) {
      window.DS.toast(i18n.emptyKey, 'warning');
      return;
    }
    setBusy(btnModalTest, true);
    modalTestMsg.className = 'mt-2 small d-none';
    try {
      const res = await window.DS.fetchJson(testUrl, {
        method: 'POST',
        body: { provider, candidateKey }
      });
      modalTestMsg.className = `mt-2 small fw-medium ${res.ok ? 'text-success' : 'text-danger'}`;
      modalTestMsg.textContent = res.ok ? `✓ ${i18n.testSuccess}` : `✕ ${fmt(i18n.testFailed, res.error || '')}`;
    } catch (err) {
      modalTestMsg.className = 'mt-2 small fw-medium text-danger';
      modalTestMsg.textContent = err.message || i18n.requestFailed;
    } finally {
      setBusy(btnModalTest, false);
    }
  });

  // Modal Save button
  const btnModalSave = document.getElementById('btnModalSaveKey');
  btnModalSave?.addEventListener('click', async () => {
    const provider = modalKindInput.value;
    const apiKey = modalKeyInput.value.trim();
    if (!apiKey) {
      window.DS.toast(i18n.emptyKey, 'warning');
      return;
    }
    setBusy(btnModalSave, true);
    try {
      const res = await window.DS.fetchJson(saveKeyUrl, {
        method: 'POST',
        body: { provider, apiKey }
      });
      updateProviderCard(provider, res.status);
      window.DS.toast(fmt(i18n.savedToast, activeProviderName), 'success');
      bsModal?.hide();
    } catch (err) {
      window.DS.toast(err.message || i18n.requestFailed, 'danger');
    } finally {
      setBusy(btnModalSave, false);
    }
  });

  // Research Defaults Form
  const modelSelect = document.getElementById('defGeminiModelSelect');
  const customWrap = document.getElementById('defCustomModelWrap');
  const customInput = document.getElementById('defCustomModelInput');

  modelSelect?.addEventListener('change', () => {
    customWrap?.classList.toggle('d-none', modelSelect.value !== '__custom__');
  });

  document.getElementById('researchDefaultsForm')?.addEventListener('submit', async e => {
    e.preventDefault();
    const btn = document.getElementById('btnSaveDefaults');
    const selectedModel = modelSelect.value === '__custom__'
      ? (customInput.value.trim() || 'gemini-3.5-flash-lite')
      : modelSelect.value;

    setBusy(btn, true);
    try {
      const res = await window.DS.fetchJson(saveDefaultsUrl, {
        method: 'POST',
        body: {
          defaultMaxSources: parseInt(document.getElementById('defMaxSources').value, 10) || 200,
          defaultMaxDepth: parseInt(document.getElementById('defMaxDepth').value, 10) || 1,
          defaultParallelism: parseInt(document.getElementById('defParallelism').value, 10) || 3,
          defaultRequestDelayMs: parseInt(document.getElementById('defDelayMs').value, 10) || 500,
          defaultRespectRobotsTxt: document.getElementById('defRespectRobots').checked,
          defaultUseAiExtraction: document.getElementById('defUseAi').checked,
          resumeInterruptedJobs: document.getElementById('defResumeJobs').checked,
          geminiModel: selectedModel
        }
      });
      window.DS.toast(res.message || i18n.defaultsSaved, 'success');
    } catch (err) {
      window.DS.toast(err.message || i18n.requestFailed, 'danger');
    } finally {
      setBusy(btn, false);
    }
  });

  // Theme selector synced to server
  function syncThemeButtons(theme) {
    document.querySelectorAll('[data-theme-choice]').forEach(b => {
      b.classList.toggle('active', b.dataset.themeChoice === theme);
    });
  }

  document.querySelectorAll('[data-theme-choice]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const theme = btn.dataset.themeChoice;
      window.DS.applyTheme(theme);
      syncThemeButtons(theme);
      try {
        await window.DS.fetchJson(saveThemeUrl, {
          method: 'POST',
          body: { theme }
        });
        window.DS.toast(i18n.themeSaved, 'success');
      } catch (err) {
        window.DS.toast(err.message || i18n.requestFailed, 'danger');
      }
    });
  });

  window.addEventListener('ds:themechange', e => syncThemeButtons(e.detail.theme));
  syncThemeButtons(window.DS.getTheme());

  // Copy DataRoot path
  document.getElementById('btnCopyDataRoot')?.addEventListener('click', async () => {
    const val = document.getElementById('dataRootInput')?.value || '';
    try {
      await navigator.clipboard.writeText(val);
      window.DS.toast(i18n.copied, 'success');
    } catch {
      const input = document.getElementById('dataRootInput');
      input?.select();
      document.execCommand('copy');
      window.DS.toast(i18n.copied, 'success');
    }
  });

  // Mini API Usage Chart
  const usageCanvas = document.getElementById('settingsUsageChart');
  const usageDataEl = document.getElementById('settingsUsageData');
  let chartInstance = null;

  function renderUsageChart() {
    if (!usageCanvas || !usageDataEl || !window.Chart) return;
    const data = JSON.parse(usageDataEl.textContent || '{}');
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    if (chartInstance) chartInstance.destroy();

    chartInstance = new window.Chart(usageCanvas.getContext('2d'), {
      type: 'bar',
      data: {
        labels: data.labels || [],
        datasets: [{
          label: data.callsLabel || 'Calls',
          data: data.values || [],
          backgroundColor: ['rgba(139, 92, 246, 0.85)', 'rgba(6, 182, 212, 0.85)', 'rgba(245, 158, 11, 0.85)'],
          borderRadius: 8,
          maxBarThickness: 42
        }]
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        plugins: { legend: { display: false } },
        scales: {
          x: {
            grid: { display: false },
            ticks: { color: isDark ? '#94a3b8' : '#64748b', font: { size: 11, weight: '600' } }
          },
          y: {
            beginAtZero: true,
            grid: { color: isDark ? 'rgba(148,163,184,0.12)' : 'rgba(15,23,42,0.06)' },
            border: { display: false },
            ticks: { precision: 0, color: isDark ? '#94a3b8' : '#64748b', font: { size: 11 } }
          }
        }
      }
    });
  }

  renderUsageChart();
  window.addEventListener('ds:themechange', renderUsageChart);
})();

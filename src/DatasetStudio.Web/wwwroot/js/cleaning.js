/* ==========================================================================
   Dataset Studio — Cleaning Pipeline Builder, Diff Preview & Split Logic
   ========================================================================== */
(function () {
  'use strict';

  const cfg = document.getElementById('cleaningConfig');
  if (!cfg) return;

  const projectId = cfg.dataset.projectId;
  const previewUrl = cfg.dataset.previewUrl;
  const applyUrl = cfg.dataset.applyUrl;
  const splitUrl = cfg.dataset.splitUrl;
  const versionsUrl = cfg.dataset.versionsUrl;

  const columns = JSON.parse(document.getElementById('cleaningColumnsData')?.textContent || '[]');
  const i18n = JSON.parse(document.getElementById('cleaningI18nData')?.textContent || '{}');

  const FILTER_OPS = [
    'equals', 'notEquals', 'contains', 'notContains', 'startsWith', 'endsWith',
    'regex', 'isEmpty', 'isNotEmpty', 'gt', 'gte', 'lt', 'lte', 'between', 'inList'
  ];
  const TRANSFORM_OPS = [
    'trim', 'lower', 'upper', 'titleCase', 'replace', 'regexReplace',
    'stripHtml', 'normalizeWhitespace', 'castType', 'fillMissing', 'setNull', 'normalizeDate'
  ];
  const DATA_TYPES = ['Text', 'Integer', 'Decimal', 'Boolean', 'Date', 'Url', 'Email', 'Category'];

  let steps = [];
  let nextUid = 1;

  const stepsListEl = document.getElementById('pipelineStepsList');
  const previewPanelEl = document.getElementById('previewPanel');
  const applyBannerEl = document.getElementById('applySuccessBanner');

  function esc(val) {
    if (val === null || val === undefined) return '';
    return String(val)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function fmt(template, ...args) {
    return (template || '').replace(/\{(\d+)\}/g, (_, idx) => args[idx] ?? '');
  }

  function createStep(kind) {
    const defaultCol = columns.length > 0 ? columns[0].name : '';
    if (kind === 'filter') {
      return {
        uid: nextUid++,
        kind: 'filter',
        column: defaultCol,
        operation: 'contains',
        mode: 'keep',
        value: '',
        value2: '',
        keyColumns: [],
        fuzzy: false
      };
    }
    if (kind === 'transform') {
      return {
        uid: nextUid++,
        kind: 'transform',
        column: defaultCol || '*',
        operation: 'trim',
        mode: 'constant',
        value: '',
        value2: '',
        keyColumns: [],
        fuzzy: false
      };
    }
    return {
      uid: nextUid++,
      kind: 'dedupe',
      column: null,
      operation: 'dedupe',
      mode: null,
      value: null,
      value2: null,
      keyColumns: [],
      fuzzy: false
    };
  }

  function renderSteps() {
    if (!stepsListEl) return;
    if (steps.length === 0) {
      stepsListEl.innerHTML = `
        <div class="ds-empty py-4 rounded-3" style="border:1px dashed var(--ds-border-strong);background:var(--ds-surface-subtle);">
          <div class="ds-empty-icon" style="width:52px;height:52px;font-size:1.35rem;margin-bottom:0.75rem;">
            <i class="bi bi-layers"></i>
          </div>
          <h6 class="fw-bold mb-1">${esc(i18n.emptyTitle)}</h6>
          <p class="small text-muted mb-0">${esc(i18n.emptyDesc)}</p>
        </div>`;
      return;
    }

    stepsListEl.innerHTML = '';
    steps.forEach((step, idx) => {
      const card = document.createElement('div');
      card.className = 'ds-step-card';
      card.dataset.uid = step.uid;

      const kindTone = step.kind === 'filter' ? 'ds-badge-blue' : step.kind === 'transform' ? 'ds-badge-cyan' : 'ds-badge-purple';
      const kindIcon = step.kind === 'filter' ? 'bi-funnel' : step.kind === 'transform' ? 'bi-magic' : 'bi-intersect';
      const kindLabel = i18n.stepKind?.[step.kind] || step.kind;

      const header = document.createElement('div');
      header.className = 'd-flex align-items-center justify-content-between gap-2 mb-3';
      header.innerHTML = `
        <div class="d-flex align-items-center gap-2">
          <span class="ds-badge ds-badge-slate">#${idx + 1}</span>
          <span class="ds-badge ${kindTone}"><i class="bi ${kindIcon}"></i>${esc(kindLabel)}</span>
        </div>
        <div class="d-flex align-items-center gap-1">
          <button type="button" class="ds-icon-btn" style="width:30px;height:30px;border-radius:8px;" data-action="up" title="${esc(i18n.moveUp)}" ${idx === 0 ? 'disabled' : ''}>
            <i class="bi bi-arrow-up"></i>
          </button>
          <button type="button" class="ds-icon-btn" style="width:30px;height:30px;border-radius:8px;" data-action="down" title="${esc(i18n.moveDown)}" ${idx === steps.length - 1 ? 'disabled' : ''}>
            <i class="bi bi-arrow-down"></i>
          </button>
          <button type="button" class="ds-icon-btn text-danger" style="width:30px;height:30px;border-radius:8px;" data-action="remove" title="${esc(i18n.removeStep)}">
            <i class="bi bi-x-lg"></i>
          </button>
        </div>`;

      header.querySelector('[data-action="up"]').addEventListener('click', () => {
        if (idx === 0) return;
        [steps[idx - 1], steps[idx]] = [steps[idx], steps[idx - 1]];
        renderSteps();
      });
      header.querySelector('[data-action="down"]').addEventListener('click', () => {
        if (idx >= steps.length - 1) return;
        [steps[idx + 1], steps[idx]] = [steps[idx], steps[idx + 1]];
        renderSteps();
      });
      header.querySelector('[data-action="remove"]').addEventListener('click', () => {
        steps = steps.filter(s => s.uid !== step.uid);
        renderSteps();
      });

      const body = document.createElement('div');
      body.className = 'row g-2 align-items-end';

      if (step.kind === 'filter') {
        buildFilterControls(step, body);
      } else if (step.kind === 'transform') {
        buildTransformControls(step, body);
      } else {
        buildDedupeControls(step, body);
      }

      card.appendChild(header);
      card.appendChild(body);
      stepsListEl.appendChild(card);
    });
  }

  function buildColumnOptions(selected, includeAll) {
    let html = includeAll ? `<option value="*" ${selected === '*' ? 'selected' : ''}>${esc(i18n.allColumns)}</option>` : '';
    columns.forEach(c => {
      html += `<option value="${esc(c.name)}" ${c.name === selected ? 'selected' : ''}>${esc(c.displayName)} (${esc(c.dataType)})</option>`;
    });
    return html;
  }

  function buildFilterControls(step, container) {
    const needsVal = !['isEmpty', 'isNotEmpty'].includes(step.operation);
    const needsVal2 = step.operation === 'between';

    container.innerHTML = `
      <div class="col-md-3">
        <label class="form-label">${esc(i18n.column)}</label>
        <select class="form-select form-select-sm" data-field="column">${buildColumnOptions(step.column, false)}</select>
      </div>
      <div class="col-md-3">
        <label class="form-label">${esc(i18n.operation)}</label>
        <select class="form-select form-select-sm" data-field="operation">
          ${FILTER_OPS.map(op => `<option value="${op}" ${op === step.operation ? 'selected' : ''}>${esc(i18n.ops?.[op] || op)}</option>`).join('')}
        </select>
      </div>
      <div class="col-md-2">
        <label class="form-label">${esc(i18n.mode)}</label>
        <select class="form-select form-select-sm" data-field="mode">
          <option value="keep" ${step.mode === 'keep' ? 'selected' : ''}>${esc(i18n.modeKeep)}</option>
          <option value="remove" ${step.mode === 'remove' ? 'selected' : ''}>${esc(i18n.modeRemove)}</option>
        </select>
      </div>
      ${needsVal ? `
      <div class="col-md-${needsVal2 ? '2' : '4'}">
        <label class="form-label">${esc(i18n.value)}</label>
        <input type="text" class="form-control form-control-sm" data-field="value" value="${esc(step.value)}" placeholder="${step.operation === 'inList' ? 'a, b, c' : ''}" />
      </div>` : ''}
      ${needsVal2 ? `
      <div class="col-md-2">
        <label class="form-label">${esc(i18n.value2)}</label>
        <input type="text" class="form-control form-control-sm" data-field="value2" value="${esc(step.value2)}" />
      </div>` : ''}`;

    container.querySelectorAll('[data-field]').forEach(el => {
      el.addEventListener(el.tagName === 'SELECT' ? 'change' : 'input', () => {
        const field = el.dataset.field;
        step[field] = el.value;
        if (field === 'operation') renderSteps();
      });
    });
  }

  function buildTransformControls(step, container) {
    const op = step.operation;
    const isReplace = op === 'replace' || op === 'regexReplace';
    const isFill = op === 'fillMissing';
    const isCast = op === 'castType';
    const isSetNull = op === 'setNull';

    let extra = '';
    if (isReplace) {
      extra = `
        <div class="col-md-3">
          <label class="form-label">${esc(i18n.find)}</label>
          <input type="text" class="form-control form-control-sm" data-field="value" value="${esc(step.value)}" />
        </div>
        <div class="col-md-3">
          <label class="form-label">${esc(i18n.replaceWith)}</label>
          <input type="text" class="form-control form-control-sm" data-field="value2" value="${esc(step.value2)}" />
        </div>`;
    } else if (isFill) {
      const showConst = !step.mode || step.mode === 'constant';
      extra = `
        <div class="col-md-3">
          <label class="form-label">${esc(i18n.mode)}</label>
          <select class="form-select form-select-sm" data-field="mode">
            <option value="constant" ${step.mode === 'constant' ? 'selected' : ''}>${esc(i18n.fillConstant)}</option>
            <option value="mean" ${step.mode === 'mean' ? 'selected' : ''}>${esc(i18n.fillMean)}</option>
            <option value="median" ${step.mode === 'median' ? 'selected' : ''}>${esc(i18n.fillMedian)}</option>
            <option value="mode" ${step.mode === 'mode' ? 'selected' : ''}>${esc(i18n.fillMode)}</option>
          </select>
        </div>
        <div class="col-md-3">
          <label class="form-label">${esc(i18n.value)}</label>
          <input type="text" class="form-control form-control-sm" data-field="value" value="${esc(step.value)}" placeholder="${showConst ? '' : 'Fallback...'}" />
        </div>`;
    } else if (isCast) {
      extra = `
        <div class="col-md-4">
          <label class="form-label">${esc(i18n.targetType)}</label>
          <select class="form-select form-select-sm" data-field="value">
            ${DATA_TYPES.map(dt => `<option value="${dt}" ${step.value === dt ? 'selected' : ''}>${dt}</option>`).join('')}
          </select>
        </div>`;
    } else if (isSetNull) {
      extra = `
        <div class="col-md-4">
          <label class="form-label">${esc(i18n.value)}</label>
          <input type="text" class="form-control form-control-sm" data-field="value" value="${esc(step.value)}" placeholder="N/A" />
        </div>`;
    }

    container.innerHTML = `
      <div class="col-md-3">
        <label class="form-label">${esc(i18n.column)}</label>
        <select class="form-select form-select-sm" data-field="column">${buildColumnOptions(step.column, true)}</select>
      </div>
      <div class="col-md-3">
        <label class="form-label">${esc(i18n.operation)}</label>
        <select class="form-select form-select-sm" data-field="operation">
          ${TRANSFORM_OPS.map(o => `<option value="${o}" ${o === op ? 'selected' : ''}>${esc(i18n.ops?.[o] || o)}</option>`).join('')}
        </select>
      </div>
      ${extra}`;

    container.querySelectorAll('[data-field]').forEach(el => {
      el.addEventListener(el.tagName === 'SELECT' ? 'change' : 'input', () => {
        const field = el.dataset.field;
        step[field] = el.value;
        if (field === 'operation') {
          if (step.operation === 'castType' && !DATA_TYPES.includes(step.value)) step.value = 'Text';
          if (step.operation === 'fillMissing' && !step.mode) step.mode = 'constant';
          renderSteps();
        } else if (field === 'mode' && step.operation === 'fillMissing') {
          renderSteps();
        }
      });
    });
  }

  function buildDedupeControls(step, container) {
    const colChecks = columns.map(c => {
      const checked = (step.keyColumns || []).includes(c.name) ? 'checked' : '';
      return `
        <label class="d-inline-flex align-items-center gap-1 px-2 py-1 rounded-pill border small" style="background:var(--ds-surface);border-color:var(--ds-border)!important;cursor:pointer;">
          <input type="checkbox" class="form-check-input m-0" data-keycol="${esc(c.name)}" ${checked} />
          <span>${esc(c.displayName)}</span>
        </label>`;
    }).join('');

    container.innerHTML = `
      <div class="col-12">
        <label class="form-label d-block">${esc(i18n.keyColumns)}</label>
        <div class="d-flex flex-wrap gap-2 mb-2">${colChecks || `<span class="text-muted small">—</span>`}</div>
        <div class="form-check form-switch mt-2">
          <input class="form-check-input" type="checkbox" role="switch" data-field="fuzzy" id="fuzzy-${step.uid}" ${step.fuzzy ? 'checked' : ''} />
          <label class="form-check-label small" for="fuzzy-${step.uid}">${esc(i18n.fuzzy)}</label>
        </div>
      </div>`;

    container.querySelectorAll('[data-keycol]').forEach(cb => {
      cb.addEventListener('change', () => {
        const selected = [];
        container.querySelectorAll('[data-keycol]:checked').forEach(x => selected.push(x.dataset.keycol));
        step.keyColumns = selected;
      });
    });

    const fuzzyEl = container.querySelector('[data-field="fuzzy"]');
    if (fuzzyEl) {
      fuzzyEl.addEventListener('change', () => { step.fuzzy = fuzzyEl.checked; });
    }
  }

  function serializeSteps() {
    return steps.map(s => ({
      kind: s.kind,
      column: s.kind === 'dedupe' ? null : (s.column || null),
      operation: s.operation || '',
      value: s.value || null,
      value2: s.value2 || null,
      mode: s.mode || null,
      keyColumns: s.keyColumns || [],
      fuzzy: !!s.fuzzy
    }));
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

  function renderPreview(result) {
    if (!previewPanelEl || !result) return;
    previewPanelEl.classList.remove('d-none');

    document.getElementById('kpiInput').textContent = (result.inputCount ?? 0).toLocaleString();
    document.getElementById('kpiOutput').textContent = (result.outputCount ?? 0).toLocaleString();
    document.getElementById('kpiRemoved').textContent = (result.removedCount ?? 0).toLocaleString();
    document.getElementById('kpiModified').textContent = (result.modifiedCount ?? 0).toLocaleString();
    document.getElementById('kpiDuplicates').textContent = (result.duplicateCount ?? 0).toLocaleString();

    const rows = result.previewRows || [];
    const headEl = document.getElementById('previewDiffHead');
    const bodyEl = document.getElementById('previewDiffBody');

    const colNames = columns.length > 0
      ? columns.map(c => c.name)
      : Array.from(new Set(rows.flatMap(r => Object.keys(r.before || {}))));

    headEl.innerHTML = `<tr>
      <th style="width:110px;">${esc(i18n.actionCol || 'Action')}</th>
      ${colNames.map(n => `<th>${esc(n)}</th>`).join('')}
    </tr>`;

    if (rows.length === 0) {
      bodyEl.innerHTML = `<tr><td colspan="${colNames.length + 1}" class="text-center text-muted py-4">${esc(i18n.noDiff)}</td></tr>`;
      return;
    }

    const badgeMap = {
      keep: 'ds-badge-emerald',
      modify: 'ds-badge-amber',
      remove: 'ds-badge-rose',
      duplicate: 'ds-badge-purple'
    };

    bodyEl.innerHTML = rows.map(row => {
      const action = (row.action || 'keep').toLowerCase();
      const changed = new Set((row.changedColumns || []).map(c => c.toLowerCase()));
      const badgeClass = badgeMap[action] || 'ds-badge-slate';
      const actionLabel = i18n.actions?.[action] || action;
      const rowStyle = action === 'remove' ? 'opacity:0.72;' : '';

      const cells = colNames.map(col => {
        const bVal = row.before?.[col] ?? '';
        const aVal = row.after?.[col] ?? '';
        if (changed.has(col.toLowerCase())) {
          return `<td>
            <div class="ds-diff-changed">
              <div class="ds-diff-old">${esc(bVal || '∅')}</div>
              <div class="ds-diff-new">${esc(aVal || '∅')}</div>
            </div>
          </td>`;
        }
        return `<td class="small" style="max-width:220px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" title="${esc(bVal)}">${esc(bVal || '—')}</td>`;
      }).join('');

      return `<tr style="${rowStyle}">
        <td><span class="ds-badge ${badgeClass}">${esc(actionLabel)}</span></td>
        ${cells}
      </tr>`;
    }).join('');
  }

  function renderRunsTable(runs) {
    if (!Array.isArray(runs)) return;
    const badge = document.getElementById('runsCountBadge');
    if (badge) badge.textContent = runs.length;

    const emptyEl = document.getElementById('runsHistoryEmpty');
    const wrapEl = document.getElementById('runsHistoryTableWrap');
    const bodyEl = document.getElementById('runsHistoryBody');
    if (!bodyEl) return;

    if (runs.length === 0) {
      emptyEl?.classList.remove('d-none');
      wrapEl?.classList.add('d-none');
      return;
    }

    emptyEl?.classList.add('d-none');
    wrapEl?.classList.remove('d-none');

    bodyEl.innerHTML = runs.map(r => {
      const kind = r.kind || 'Clean';
      const kindCls = kind === 'Dedupe' ? 'ds-badge-purple' : kind === 'Split' ? 'ds-badge-cyan' : 'ds-badge-blue';
      const dt = r.createdAt ? new Date(r.createdAt).toLocaleString() : '—';
      const snap = r.versionBeforeId
        ? `<a href="${esc(versionsUrl)}" class="ds-badge ds-badge-emerald text-decoration-none"><i class="bi bi-check2"></i>${esc(i18n.snapshotBadge)}</a>`
        : `<span class="text-muted small">—</span>`;
      return `<tr>
        <td><span class="ds-badge ${kindCls}">${esc(kind)}</span></td>
        <td class="fw-medium">${Number(r.inputCount || 0).toLocaleString()}</td>
        <td class="fw-medium text-success">${Number(r.outputCount || 0).toLocaleString()}</td>
        <td class="text-danger">${Number(r.removedCount || 0).toLocaleString()}</td>
        <td class="text-warning">${Number(r.modifiedCount || 0).toLocaleString()}</td>
        <td>${snap}</td>
        <td class="text-muted small">${esc(dt)}</td>
      </tr>`;
    }).join('');
  }

  // Pipeline buttons
  document.getElementById('btnAddFilter')?.addEventListener('click', () => {
    steps.push(createStep('filter'));
    renderSteps();
  });
  document.getElementById('btnAddTransform')?.addEventListener('click', () => {
    steps.push(createStep('transform'));
    renderSteps();
  });
  document.getElementById('btnAddDedupe')?.addEventListener('click', () => {
    steps.push(createStep('dedupe'));
    renderSteps();
  });
  document.getElementById('btnClearSteps')?.addEventListener('click', () => {
    steps = [];
    renderSteps();
    previewPanelEl?.classList.add('d-none');
  });

  const btnPreview = document.getElementById('btnPreviewPipeline');
  btnPreview?.addEventListener('click', async () => {
    if (steps.length === 0) {
      window.DS.toast(i18n.needStep, 'warning');
      return;
    }
    setBusy(btnPreview, true);
    try {
      const data = await window.DS.fetchJson(previewUrl, {
        method: 'POST',
        body: { projectId, steps: serializeSteps(), createVersionFirst: false }
      });
      renderPreview(data.result);
    } catch (err) {
      window.DS.toast(err.message || i18n.requestFailed, 'danger');
    } finally {
      setBusy(btnPreview, false);
    }
  });

  const btnApply = document.getElementById('btnApplyPipeline');
  btnApply?.addEventListener('click', async () => {
    if (steps.length === 0) {
      window.DS.toast(i18n.needStep, 'warning');
      return;
    }
    const snapshotFirst = document.getElementById('chkSnapshotFirst')?.checked ?? true;
    const msg = fmt(snapshotFirst ? i18n.confirmBodyWithSnapshot : i18n.confirmBody, steps.length);
    const confirmed = await window.DS.confirm(i18n.confirmTitle, msg, {
      confirmText: i18n.confirmOk,
      cancelText: i18n.cancel
    });
    if (!confirmed) return;

    setBusy(btnApply, true);
    try {
      const data = await window.DS.fetchJson(applyUrl, {
        method: 'POST',
        body: { projectId, steps: serializeSteps(), createVersionFirst: snapshotFirst }
      });
      const r = data.result;
      renderPreview(r);
      if (data.runs) renderRunsTable(data.runs);

      const toastMsg = fmt(i18n.appliedToast, r.outputCount, r.removedCount, r.modifiedCount, r.duplicateCount);
      window.DS.toast(toastMsg, 'success');

      if (applyBannerEl) {
        applyBannerEl.classList.remove('d-none');
        document.getElementById('applySuccessText').textContent = toastMsg;
        const verLink = document.getElementById('applyVersionLink');
        if (r.versionBeforeId && verLink) {
          verLink.href = versionsUrl;
          verLink.classList.remove('d-none');
        } else if (verLink) {
          verLink.classList.add('d-none');
        }
      }

      const recLabel = document.getElementById('cleaningRecordCount');
      if (recLabel && typeof r.outputCount === 'number') {
        recLabel.textContent = recLabel.textContent.replace(/\d+/, r.outputCount.toString());
      }
    } catch (err) {
      window.DS.toast(err.message || i18n.requestFailed, 'danger');
    } finally {
      setBusy(btnApply, false);
    }
  });

  // Train / Validation / Test Split Controls
  const trainRange = document.getElementById('splitTrainRange');
  const trainInput = document.getElementById('splitTrainInput');
  const valRange = document.getElementById('splitValRange');
  const valInput = document.getElementById('splitValInput');
  const testRange = document.getElementById('splitTestRange');
  const testInput = document.getElementById('splitTestInput');
  const btnRunSplit = document.getElementById('btnRunSplit');

  function getRatios() {
    return {
      train: parseFloat(trainInput?.value || '0') || 0,
      val: parseFloat(valInput?.value || '0') || 0,
      test: parseFloat(testInput?.value || '0') || 0
    };
  }

  function updateSplitUi() {
    if (!trainInput || !valInput || !testInput) return;
    const { train, val, test } = getRatios();
    const sum = Math.round((train + val + test) * 1000) / 1000;
    const isValid = Math.abs(sum - 1.0) <= 0.005 && train >= 0 && val >= 0 && test >= 0;

    document.getElementById('splitTrainPct').textContent = `${Math.round(train * 100)}%`;
    document.getElementById('splitValPct').textContent = `${Math.round(val * 100)}%`;
    document.getElementById('splitTestPct').textContent = `${Math.round(test * 100)}%`;

    const denom = Math.max(train + val + test, 0.001);
    const segTrain = document.getElementById('segTrain');
    const segVal = document.getElementById('segVal');
    const segTest = document.getElementById('segTest');

    const tW = Math.round((train / denom) * 100);
    const vW = Math.round((val / denom) * 100);
    const eW = Math.max(0, 100 - tW - vW);

    if (segTrain) { segTrain.style.width = `${tW}%`; segTrain.textContent = tW >= 8 ? `${Math.round(train * 100)}%` : ''; }
    if (segVal) { segVal.style.width = `${vW}%`; segVal.textContent = vW >= 8 ? `${Math.round(val * 100)}%` : ''; }
    if (segTest) { segTest.style.width = `${eW}%`; segTest.textContent = eW >= 8 ? `${Math.round(test * 100)}%` : ''; }

    const sumStatus = document.getElementById('splitSumStatus');
    if (sumStatus) {
      if (isValid) {
        sumStatus.className = 'fw-semibold text-success';
        sumStatus.innerHTML = `<i class="bi bi-check-circle-fill me-1"></i>${esc(i18n.sumValid)}`;
      } else {
        sumStatus.className = 'fw-semibold text-danger';
        sumStatus.innerHTML = `<i class="bi bi-exclamation-circle-fill me-1"></i>${esc(fmt(i18n.sumInvalid, sum.toFixed(2)))}`;
      }
    }
    if (btnRunSplit) btnRunSplit.disabled = !isValid;
  }

  function bindRatioPair(rangeEl, numEl) {
    if (!rangeEl || !numEl) return;
    rangeEl.addEventListener('input', () => {
      numEl.value = parseFloat(rangeEl.value).toFixed(2);
      updateSplitUi();
    });
    numEl.addEventListener('input', () => {
      const v = Math.min(1, Math.max(0, parseFloat(numEl.value) || 0));
      rangeEl.value = v.toFixed(2);
      updateSplitUi();
    });
  }

  bindRatioPair(trainRange, trainInput);
  bindRatioPair(valRange, valInput);
  bindRatioPair(testRange, testInput);

  document.querySelectorAll('[data-split-preset]').forEach(btn => {
    btn.addEventListener('click', () => {
      const [t, v, e] = btn.dataset.splitPreset.split(',').map(Number);
      trainRange.value = trainInput.value = t.toFixed(2);
      valRange.value = valInput.value = v.toFixed(2);
      testRange.value = testInput.value = e.toFixed(2);
      updateSplitUi();
    });
  });

  btnRunSplit?.addEventListener('click', async () => {
    const { train, val, test } = getRatios();
    const seed = parseInt(document.getElementById('splitSeedInput')?.value || '42', 10) || 42;
    const stratifyColumn = document.getElementById('splitStratifySelect')?.value || null;

    setBusy(btnRunSplit, true);
    try {
      const data = await window.DS.fetchJson(splitUrl, {
        method: 'POST',
        body: {
          projectId,
          trainRatio: train,
          validationRatio: val,
          testRatio: test,
          seed,
          stratifyColumn
        }
      });
      const r = data.result;
      document.getElementById('splitResultPanel')?.classList.remove('d-none');
      document.getElementById('splitTotalCount').textContent = Number(r.totalCount || 0).toLocaleString();
      document.getElementById('splitTrainCount').textContent = Number(r.trainCount || 0).toLocaleString();
      document.getElementById('splitValCount').textContent = Number(r.validationCount || 0).toLocaleString();
      document.getElementById('splitTestCount').textContent = Number(r.testCount || 0).toLocaleString();

      if (data.runs) renderRunsTable(data.runs);
      window.DS.toast(fmt(i18n.splitResultToast, r.trainCount, r.validationCount, r.testCount, r.totalCount), 'success');
    } catch (err) {
      window.DS.toast(err.message || i18n.requestFailed, 'danger');
    } finally {
      setBusy(btnRunSplit, false);
    }
  });

  // Initial render
  renderSteps();
  updateSplitUi();
})();

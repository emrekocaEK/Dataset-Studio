/* ==========================================================================
   Dataset Studio — Orbital Spreadsheet Data Grid (Vanilla JS)
   ========================================================================== */
(function () {
  'use strict';

  const cfgEl = document.getElementById('ds-dataset-config');
  const rootEl = document.getElementById('ds-grid-root');
  if (!cfgEl || !rootEl) return;

  const cfg = JSON.parse(cfgEl.textContent || '{}');
  const projectId = cfg.projectId;
  const t = cfg.i18n || {};

  const fmt = (template, ...args) => {
    if (!template) return '';
    return String(template).replace(/\{(\d+)\}/g, (_, i) => (args[i] !== undefined ? args[i] : ''));
  };

  const escapeHtml = (value) => {
    if (value === null || value === undefined) return '';
    return String(value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  };

  const isSafeHttpUrl = (value) => {
    if (!value) return false;
    try {
      const parsed = new URL(String(value));
      return parsed.protocol === 'http:' || parsed.protocol === 'https:';
    } catch {
      return false;
    }
  };

  const formatBytes = (bytes) => {
    if (bytes === null || bytes === undefined || bytes < 0) return '—';
    const units = ['B', 'KB', 'MB', 'GB'];
    let val = Number(bytes);
    let idx = 0;
    while (val >= 1024 && idx < units.length - 1) {
      val /= 1024;
      idx++;
    }
    return `${val.toFixed(val < 10 && idx > 0 ? 2 : val < 100 && idx > 0 ? 1 : 0)} ${units[idx]}`;
  };

  const formatLocalDate = (iso) => {
    if (!iso) return '—';
    try {
      const d = new Date(iso);
      return isNaN(d.getTime()) ? iso : d.toLocaleString();
    } catch {
      return iso;
    }
  };

  const typeIconMap = {
    Text: 'bi-fonts',
    Integer: 'bi-123',
    Decimal: 'bi-hash',
    Boolean: 'bi-toggle-on',
    Date: 'bi-calendar3',
    Url: 'bi-link-45deg',
    Email: 'bi-envelope',
    Category: 'bi-tag'
  };

  const splitBadgeMap = {
    Train: { cls: 'ds-badge-blue', label: t.splitTrain || 'Train' },
    Validation: { cls: 'ds-badge-purple', label: t.splitValidation || 'Validation' },
    Test: { cls: 'ds-badge-emerald', label: t.splitTest || 'Test' },
    None: { cls: 'ds-badge-slate', label: t.splitNone || 'None' }
  };

  const colVisStorageKey = `ds-colvis-${projectId}`;
  const loadHiddenCols = () => {
    try {
      const raw = localStorage.getItem(colVisStorageKey);
      const parsed = raw ? JSON.parse(raw) : [];
      return new Set(Array.isArray(parsed) ? parsed : []);
    } catch {
      return new Set();
    }
  };
  const saveHiddenCols = (set) => {
    try {
      localStorage.setItem(colVisStorageKey, JSON.stringify(Array.from(set)));
    } catch { }
  };

  const state = {
    sourceId: cfg.sourceId || null,
    columns: Array.isArray(cfg.columns) ? cfg.columns : [],
    rows: [],
    totalCount: 0,
    totalPages: 0,
    page: 1,
    pageSize: 50,
    sortColumn: null,
    sortDesc: false,
    search: '',
    split: '',
    onlyDuplicates: false,
    columnFilters: {},
    hiddenColumns: loadHiddenCols(),
    selectedIds: new Set(),
    activeEditor: null,
    sourcesPage: 1,
    sourcesCount: Number(cfg.initialSourcesCount || 0),
    versionsCache: null,
    abortCtrl: null,
    hasLoadedOnce: false
  };

  // DOM References
  const theadEl = document.getElementById('ds-grid-thead');
  const tbodyEl = document.getElementById('ds-grid-tbody');
  const stateEl = document.getElementById('ds-grid-state');
  const rangeEl = document.getElementById('ds-grid-range');
  const paginationEl = document.getElementById('ds-grid-pagination');
  const searchEl = document.getElementById('ds-grid-search');
  const splitEl = document.getElementById('ds-grid-split');
  const dupBtn = document.getElementById('ds-grid-duplicates-btn');
  const colVisMenu = document.getElementById('ds-grid-colvis-menu');
  const clearFiltersBtn = document.getElementById('ds-grid-clear-filters');
  const clearFiltersLabel = document.getElementById('ds-grid-clear-label');
  const activeInfoEl = document.getElementById('ds-grid-active-info');
  const bulkDeleteBtn = document.getElementById('ds-grid-bulk-delete');
  const bulkDeleteLabel = document.getElementById('ds-grid-bulk-delete-label');
  const downloadCsvLink = document.getElementById('ds-grid-download-csv');
  const refreshBtn = document.getElementById('ds-grid-refresh');
  const pageSizeEl = document.getElementById('ds-grid-pagesize');
  const drawerEl = document.getElementById('ds-compare-drawer');
  const drawerBackdrop = document.getElementById('ds-compare-backdrop');
  const drawerCloseBtn = document.getElementById('ds-compare-close');
  const drawerBody = document.getElementById('ds-compare-body');

  const debounce = (fn, delay) => {
    let timer = null;
    return (...args) => {
      clearTimeout(timer);
      timer = setTimeout(() => fn(...args), delay);
    };
  };

  const getVisibleColumns = () => state.columns.filter(c => !state.hiddenColumns.has(c.name));

  const buildFilterQueryParams = (includePaging = true) => {
    const params = new URLSearchParams();
    if (state.sourceId) {
      params.set('sourceId', String(state.sourceId));
    }
    if (includePaging) {
      params.set('page', String(state.page));
      params.set('pageSize', String(state.pageSize));
    }
    if (state.sortColumn) {
      params.set('sortColumn', state.sortColumn);
      params.set('sortDesc', String(state.sortDesc));
    }
    if (state.search) params.set('search', state.search);
    if (state.split) params.set('split', state.split);
    if (state.onlyDuplicates) params.set('onlyDuplicates', 'true');
    Object.entries(state.columnFilters).forEach(([col, val]) => {
      if (val && String(val).trim() !== '') {
        params.set(`filter[${col}]`, String(val).trim());
      }
    });
    return params;
  };

  const countActiveFilters = () => {
    let count = 0;
    if (state.search) count++;
    if (state.split) count++;
    if (state.onlyDuplicates) count++;
    Object.values(state.columnFilters).forEach(v => {
      if (v && String(v).trim() !== '') count++;
    });
    return count;
  };

  const updateToolbarIndicators = () => {
    const csvParams = buildFilterQueryParams(false);
    const qs = csvParams.toString();
    if (downloadCsvLink) {
      downloadCsvLink.href = `/Datasets/DownloadCsv/${projectId}${qs ? `?${qs}` : ''}`;
    }

    const activeCount = countActiveFilters();
    if (clearFiltersBtn) {
      clearFiltersBtn.classList.toggle('d-none', activeCount === 0);
    }
    if (activeInfoEl) {
      activeInfoEl.classList.toggle('d-none', activeCount === 0);
      if (activeCount > 0) activeInfoEl.textContent = fmt(t.activeFilters, activeCount);
    }
    if (clearFiltersLabel && t.clearFilters) {
      clearFiltersLabel.textContent = activeCount > 0 ? `${t.clearFilters} (${activeCount})` : t.clearFilters;
    }

    const selCount = state.selectedIds.size;
    if (bulkDeleteBtn) {
      bulkDeleteBtn.classList.toggle('d-none', selCount === 0);
    }
    if (bulkDeleteLabel) {
      bulkDeleteLabel.textContent = selCount > 0 ? fmt(t.bulkDeleteCount, selCount) : (t.bulkDelete || 'Delete');
    }
  };

  const updateRecordCounters = (total) => {
    const gridCount = document.getElementById('ds-tab-count-grid');
    if (gridCount) gridCount.textContent = String(total);
    const pillRecords = document.getElementById('ds-pill-records');
    if (pillRecords) {
      const span = pillRecords.querySelector('span');
      if (span) {
        span.textContent = t.recordsPill
          ? fmt(t.recordsPill, Number(total).toLocaleString())
          : `${Number(total).toLocaleString()} records`;
      }
    }
  };

  const renderColVisMenu = () => {
    if (!colVisMenu) return;
    colVisMenu.innerHTML = '';

    const showAllBtn = document.createElement('button');
    showAllBtn.type = 'button';
    showAllBtn.className = 'btn btn-sm btn-link text-decoration-none p-1 mb-1 fw-semibold';
    showAllBtn.textContent = t.showAllColumns || 'Show all';
    showAllBtn.addEventListener('click', () => {
      state.hiddenColumns.clear();
      saveHiddenCols(state.hiddenColumns);
      renderColVisMenu();
      renderHeader();
      renderRows();
    });
    colVisMenu.appendChild(showAllBtn);

    const divider = document.createElement('hr');
    divider.className = 'dropdown-divider my-1';
    colVisMenu.appendChild(divider);

    state.columns.forEach(col => {
      const rowWrap = document.createElement('div');
      rowWrap.className = 'dropdown-item rounded-2 d-flex align-items-center justify-content-between gap-2 py-1 px-2';

      const wrapper = document.createElement('label');
      wrapper.className = 'd-flex align-items-center gap-2 flex-grow-1 min-w-0 m-0';
      wrapper.style.cursor = 'pointer';

      const cb = document.createElement('input');
      cb.type = 'checkbox';
      cb.className = 'form-check-input m-0 flex-shrink-0';
      cb.checked = !state.hiddenColumns.has(col.name);
      cb.addEventListener('change', () => {
        if (cb.checked) {
          state.hiddenColumns.delete(col.name);
        } else {
          state.hiddenColumns.add(col.name);
        }
        saveHiddenCols(state.hiddenColumns);
        renderHeader();
        renderRows();
      });

      const icon = document.createElement('i');
      icon.className = `bi ${typeIconMap[col.dataType] || 'bi-fonts'} text-muted small flex-shrink-0`;

      const text = document.createElement('span');
      text.className = 'small text-truncate';
      text.textContent = col.displayName || col.name;

      wrapper.appendChild(cb);
      wrapper.appendChild(icon);
      wrapper.appendChild(text);

      const delColBtn = document.createElement('button');
      delColBtn.type = 'button';
      delColBtn.className = 'btn btn-sm p-0 px-1 border-0 bg-transparent text-danger opacity-75';
      delColBtn.title = t.deleteColumn || 'Delete column';
      delColBtn.innerHTML = '<i class="bi bi-x-lg" style="font-size:0.72rem;"></i>';
      delColBtn.addEventListener('click', async ev => {
        ev.preventDefault();
        ev.stopPropagation();
        const confirmed = await window.DS.confirm(
          t.deleteColumnConfirmTitle || 'Delete column?',
          `${col.displayName || col.name}`,
          { confirmText: t.deleteColumn || 'Delete', cancelText: t.cancel || 'Cancel', danger: true }
        );
        if (!confirmed) return;
        try {
          await window.DS.fetchJson(`/Datasets/DeleteColumn/${projectId}`, {
            method: 'POST',
            body: { column: col.name }
          });
          state.columns = state.columns.filter(c => c.name !== col.name);
          state.hiddenColumns.delete(col.name);
          saveHiddenCols(state.hiddenColumns);
          renderColVisMenu();
          renderHeader();
          loadRecords();
          window.DS.toast(t.deleteColumnSuccess || 'Column deleted.', 'success');
        } catch (err) {
          window.DS.toast(err.message || t.deleteColumnError || 'Failed to delete column.', 'danger');
        }
      });

      rowWrap.appendChild(wrapper);
      rowWrap.appendChild(delColBtn);
      colVisMenu.appendChild(rowWrap);
    });
  };

  const renderHeader = () => {
    if (!theadEl) return;
    const visCols = getVisibleColumns();

    const headerRow = document.createElement('tr');
    headerRow.className = 'ds-grid-header-row';

    // Select-all checkbox cell
    const thCheck = document.createElement('th');
    thCheck.className = 'ds-grid-sticky-check';
    const checkAll = document.createElement('input');
    checkAll.type = 'checkbox';
    checkAll.className = 'form-check-input m-0';
    checkAll.id = 'ds-grid-check-all';
    checkAll.setAttribute('aria-label', t.selectAll || 'Select all');
    const allVisibleSelected = state.rows.length > 0 && state.rows.every(r => state.selectedIds.has(r.id));
    checkAll.checked = allVisibleSelected;
    checkAll.indeterminate = !allVisibleSelected && state.rows.some(r => state.selectedIds.has(r.id));
    checkAll.addEventListener('change', () => {
      if (checkAll.checked) {
        state.rows.forEach(r => state.selectedIds.add(r.id));
      } else {
        state.rows.forEach(r => state.selectedIds.delete(r.id));
      }
      updateSelectionStyles();
      updateToolbarIndicators();
    });
    thCheck.appendChild(checkAll);
    headerRow.appendChild(thCheck);

    // Inspect column cell
    const thInspect = document.createElement('th');
    thInspect.className = 'ds-grid-sticky-inspect';
    thInspect.innerHTML = '<i class="bi bi-arrows-angle-expand text-muted" style="font-size:0.74rem;"></i>';
    headerRow.appendChild(thInspect);

    // Data columns
    visCols.forEach(col => {
      const th = document.createElement('th');
      const isSorted = state.sortColumn && state.sortColumn.toLowerCase() === col.name.toLowerCase();
      const sortIcon = isSorted
        ? (state.sortDesc ? 'bi-sort-down' : 'bi-sort-up')
        : 'bi-chevron-expand';

      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `ds-grid-th-btn${isSorted ? ' sorted' : ''}`;
      btn.title = `${col.displayName || col.name} (${col.dataType})`;

      const left = document.createElement('span');
      left.className = 'd-inline-flex align-items-center gap-1 min-w-0';
      const icon = document.createElement('i');
      icon.className = `bi ${typeIconMap[col.dataType] || 'bi-fonts'} ds-col-type-icon`;
      const nameSpan = document.createElement('span');
      nameSpan.className = 'text-truncate';
      nameSpan.textContent = col.displayName || col.name;
      left.appendChild(icon);
      left.appendChild(nameSpan);

      const sIcon = document.createElement('i');
      sIcon.className = `bi ${sortIcon} ds-sort-icon`;

      btn.appendChild(left);
      btn.appendChild(sIcon);
      btn.addEventListener('click', () => {
        if (!isSorted) {
          state.sortColumn = col.name;
          state.sortDesc = false;
        } else if (!state.sortDesc) {
          state.sortDesc = true;
        } else {
          state.sortColumn = null;
          state.sortDesc = false;
        }
        state.page = 1;
        loadRecords();
      });

      th.appendChild(btn);
      headerRow.appendChild(th);
    });

    // Meta columns: _split & flags
    const thSplit = document.createElement('th');
    thSplit.innerHTML = `<div class="px-2 py-2 text-muted small">${escapeHtml(t.colSplit || 'Split')}</div>`;
    headerRow.appendChild(thSplit);

    const thFlags = document.createElement('th');
    thFlags.innerHTML = `<div class="px-2 py-2 text-muted small">${escapeHtml(t.colFlags || 'Flags')}</div>`;
    headerRow.appendChild(thFlags);

    // Filter Row
    const filterRow = document.createElement('tr');
    filterRow.className = 'ds-grid-filter-row';

    const fCheck = document.createElement('th');
    fCheck.className = 'ds-grid-sticky-check';
    filterRow.appendChild(fCheck);

    const fInspect = document.createElement('th');
    fInspect.className = 'ds-grid-sticky-inspect';
    filterRow.appendChild(fInspect);

    const onColFilterDebounced = debounce((colName, val) => {
      if (val.trim() === '') {
        delete state.columnFilters[colName];
      } else {
        state.columnFilters[colName] = val.trim();
      }
      state.page = 1;
      loadRecords();
    }, 300);

    visCols.forEach(col => {
      const fth = document.createElement('th');
      const input = document.createElement('input');
      input.type = 'search';
      input.className = 'ds-grid-filter-input';
      input.placeholder = t.filterPlaceholder || 'Filter...';
      input.value = state.columnFilters[col.name] || '';
      input.dataset.filterCol = col.name;
      input.setAttribute('aria-label', `${col.displayName || col.name} ${t.filterPlaceholder || 'Filter'}`);
      input.addEventListener('input', () => onColFilterDebounced(col.name, input.value));
      fth.appendChild(input);
      filterRow.appendChild(fth);
    });

    const fSplit = document.createElement('th');
    filterRow.appendChild(fSplit);
    const fFlags = document.createElement('th');
    filterRow.appendChild(fFlags);

    const activeEl = document.activeElement;
    const focusedFilterCol = activeEl && activeEl.dataset && activeEl.dataset.filterCol
      ? activeEl.dataset.filterCol
      : null;
    const selStart = focusedFilterCol ? activeEl.selectionStart : null;
    const selEnd = focusedFilterCol ? activeEl.selectionEnd : null;

    theadEl.innerHTML = '';
    theadEl.appendChild(headerRow);
    theadEl.appendChild(filterRow);

    if (focusedFilterCol) {
      const restored = Array.from(filterRow.querySelectorAll('input[data-filter-col]'))
        .find(el => el.dataset.filterCol === focusedFilterCol);
      if (restored) {
        restored.focus();
        try {
          if (typeof selStart === 'number' && typeof selEnd === 'number') {
            restored.setSelectionRange(selStart, selEnd);
          }
        } catch { }
      }
    }
  };

  const renderSkeletonRows = () => {
    if (!tbodyEl || !stateEl) return;
    stateEl.classList.add('d-none');
    const colCount = Math.max(getVisibleColumns().length, 3) + 4;
    tbodyEl.innerHTML = '';
    for (let i = 0; i < 8; i++) {
      const tr = document.createElement('tr');
      for (let j = 0; j < colCount; j++) {
        const td = document.createElement('td');
        const w = j < 2 ? '18px' : `${55 + ((i * 17 + j * 23) % 35)}%`;
        td.innerHTML = `<span class="ds-skeleton" style="height:14px;width:${w};border-radius:6px;"></span>`;
        tr.appendChild(td);
      }
      tbodyEl.appendChild(tr);
    }
  };

  const renderCellDisplay = (td, col, value) => {
    td.innerHTML = '';
    const isNumeric = col.dataType === 'Integer' || col.dataType === 'Decimal';
    td.classList.toggle('ds-cell-num', isNumeric);

    if (value === null || value === undefined || String(value).trim() === '') {
      const empty = document.createElement('span');
      empty.className = 'ds-cell-empty';
      empty.textContent = t.emptyValue || '—';
      td.appendChild(empty);
      td.title = '';
      return;
    }

    const str = String(value);
    td.title = str;

    if (col.dataType === 'Boolean') {
      const low = str.toLowerCase();
      const isTrue = low === 'true' || low === '1' || low === 'yes';
      const badge = document.createElement('span');
      badge.className = `ds-badge ${isTrue ? 'ds-badge-emerald' : 'ds-badge-slate'}`;
      badge.style.fontSize = '0.7rem';
      badge.style.padding = '0.12rem 0.5rem';
      badge.textContent = isTrue ? (t.boolTrue || 'True') : (t.boolFalse || 'False');
      td.appendChild(badge);
      return;
    }

    if (col.dataType === 'Url' && isSafeHttpUrl(str)) {
      const a = document.createElement('a');
      a.href = str;
      a.target = '_blank';
      a.rel = 'noopener noreferrer';
      a.className = 'text-decoration-none d-inline-flex align-items-center gap-1';
      a.style.maxWidth = '100%';
      a.addEventListener('click', (e) => e.stopPropagation());
      const icon = document.createElement('i');
      icon.className = 'bi bi-box-arrow-up-right small opacity-75 flex-shrink-0';
      const txt = document.createElement('span');
      txt.className = 'text-truncate';
      txt.textContent = str;
      a.appendChild(txt);
      a.appendChild(icon);
      td.appendChild(a);
      return;
    }

    if (col.dataType === 'Category') {
      const chip = document.createElement('span');
      chip.className = 'ds-badge ds-badge-slate';
      chip.style.fontSize = '0.72rem';
      chip.style.padding = '0.14rem 0.5rem';
      chip.textContent = str;
      td.appendChild(chip);
      return;
    }

    td.textContent = str;
  };

  const startCellEdit = (td, row, col) => {
    if (state.activeEditor) return;

    const currentVal = row.values && row.values[col.name] !== undefined && row.values[col.name] !== null
      ? String(row.values[col.name])
      : '';

    let editor;
    if (col.dataType === 'Boolean') {
      editor = document.createElement('select');
      editor.className = 'ds-inline-editor';
      [
        ['', t.boolUnset || '—'],
        ['true', t.boolTrue || 'True'],
        ['false', t.boolFalse || 'False']
      ].forEach(([val, lbl]) => {
        const opt = document.createElement('option');
        opt.value = val;
        opt.textContent = lbl;
        if (currentVal.toLowerCase() === val) opt.selected = true;
        editor.appendChild(opt);
      });
    } else if (col.dataType === 'Category' && Array.isArray(col.allowedValues) && col.allowedValues.length > 0) {
      editor = document.createElement('select');
      editor.className = 'ds-inline-editor';
      const blank = document.createElement('option');
      blank.value = '';
      blank.textContent = t.catPlaceholder || '—';
      editor.appendChild(blank);
      col.allowedValues.forEach(av => {
        const opt = document.createElement('option');
        opt.value = av;
        opt.textContent = av;
        if (currentVal === av) opt.selected = true;
        editor.appendChild(opt);
      });
    } else {
      editor = document.createElement('input');
      editor.className = 'ds-inline-editor';
      if (col.dataType === 'Integer') {
        editor.type = 'number';
        editor.step = '1';
      } else if (col.dataType === 'Decimal') {
        editor.type = 'number';
        editor.step = 'any';
      } else if (col.dataType === 'Date') {
        editor.type = 'date';
      } else if (col.dataType === 'Url') {
        editor.type = 'url';
      } else if (col.dataType === 'Email') {
        editor.type = 'email';
      } else {
        editor.type = 'text';
      }
      editor.value = currentVal;
    }

    td.classList.add('ds-grid-cell-editing');
    td.innerHTML = '';
    td.appendChild(editor);
    editor.focus();
    if (typeof editor.select === 'function' && editor.type !== 'date') editor.select();

    let finished = false;
    state.activeEditor = true;

    const cleanup = () => {
      td.classList.remove('ds-grid-cell-editing');
      state.activeEditor = null;
    };

    const cancel = () => {
      if (finished) return;
      finished = true;
      cleanup();
      renderCellDisplay(td, col, currentVal);
    };

    const commit = async () => {
      if (finished) return;
      finished = true;
      const newVal = editor.value;
      cleanup();

      if (newVal === currentVal) {
        renderCellDisplay(td, col, currentVal);
        return;
      }

      const payloadValue = newVal === '' ? null : newVal;
      renderCellDisplay(td, col, payloadValue);
      td.style.opacity = '0.6';

      try {
        const updated = await window.DS.fetchJson(`/Datasets/UpdateCell/${projectId}`, {
          method: 'PATCH',
          body: {
            recordId: row.id,
            column: col.name,
            value: payloadValue
          }
        });
        row.values = updated.values || row.values;
        row.updatedAt = updated.updatedAt || row.updatedAt;
        const savedVal = row.values ? row.values[col.name] : payloadValue;
        renderCellDisplay(td, col, savedVal);
        td.style.opacity = '';
        td.classList.remove('ds-cell-flash-ok', 'ds-cell-flash-err');
        void td.offsetWidth;
        td.classList.add('ds-cell-flash-ok');
        window.DS.toast(t.cellSaved || 'Cell updated.', 'success');
      } catch (err) {
        renderCellDisplay(td, col, currentVal);
        td.style.opacity = '';
        td.classList.remove('ds-cell-flash-ok', 'ds-cell-flash-err');
        void td.offsetWidth;
        td.classList.add('ds-cell-flash-err');
        window.DS.toast(err.message || t.cellSaveError || 'Failed to update cell.', 'danger');
      }
    };

    editor.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        commit();
      } else if (e.key === 'Escape') {
        e.preventDefault();
        cancel();
      }
    });
    editor.addEventListener('blur', commit);
    if (editor.tagName === 'SELECT') {
      editor.addEventListener('change', commit);
    }
  };

  const renderRows = () => {
    if (!tbodyEl || !stateEl) return;
    const visCols = getVisibleColumns();
    tbodyEl.innerHTML = '';

    if (state.rows.length === 0) {
      const hasFilters = countActiveFilters() > 0;
      stateEl.classList.remove('d-none');
      stateEl.innerHTML = `
        <div class="ds-empty py-5">
          <div class="ds-empty-icon"><i class="bi ${hasFilters ? 'bi-funnel' : 'bi-table'}"></i></div>
          <h5>${escapeHtml(hasFilters ? (t.emptyTitle || 'No matching records') : (t.emptyNoRowsTitle || 'This dataset is empty'))}</h5>
          <p>${escapeHtml(hasFilters ? (t.emptyDescription || '') : (t.emptyNoRowsDescription || ''))}</p>
          <div class="d-flex gap-2">
            ${hasFilters
              ? `<button type="button" class="ds-btn-soft" id="ds-empty-clear-btn"><i class="bi bi-x-circle"></i><span>${escapeHtml(t.clearFilters || 'Clear filters')}</span></button>`
              : `<button type="button" class="ds-btn-gradient" data-bs-toggle="modal" data-bs-target="#dsAddRowModal"><i class="bi bi-plus-lg"></i><span>${escapeHtml(t.addRow || 'Add Row')}</span></button>`}
          </div>
        </div>`;
      const clearBtn = document.getElementById('ds-empty-clear-btn');
      if (clearBtn) clearBtn.addEventListener('click', resetAllFilters);
      return;
    }

    stateEl.classList.add('d-none');

    state.rows.forEach(row => {
      const tr = document.createElement('tr');
      tr.dataset.recordId = row.id;
      if (state.selectedIds.has(row.id)) tr.classList.add('ds-row-selected');
      if (row.isDuplicate) tr.classList.add('ds-row-duplicate');

      // Checkbox
      const tdCheck = document.createElement('td');
      tdCheck.className = 'ds-grid-sticky-check';
      const cb = document.createElement('input');
      cb.type = 'checkbox';
      cb.className = 'form-check-input m-0';
      cb.checked = state.selectedIds.has(row.id);
      cb.setAttribute('aria-label', t.selectRow || 'Select row');
      cb.addEventListener('change', () => {
        if (cb.checked) state.selectedIds.add(row.id);
        else state.selectedIds.delete(row.id);
        tr.classList.toggle('ds-row-selected', cb.checked);
        syncHeaderCheckbox();
        updateToolbarIndicators();
      });
      tdCheck.appendChild(cb);
      tr.appendChild(tdCheck);

      // Inspect / Compare button
      const tdInspect = document.createElement('td');
      tdInspect.className = 'ds-grid-sticky-inspect';
      const inspectBtn = document.createElement('button');
      inspectBtn.type = 'button';
      inspectBtn.className = 'ds-row-inspect-btn';
      inspectBtn.title = t.inspectRow || 'Compare raw vs processed';
      inspectBtn.innerHTML = '<i class="bi bi-layout-split"></i>';
      inspectBtn.addEventListener('click', () => openCompareDrawer(row.id));
      tdInspect.appendChild(inspectBtn);
      tr.appendChild(tdInspect);

      // Data columns
      visCols.forEach(col => {
        const td = document.createElement('td');
        td.className = 'ds-grid-cell-editable';
        const val = row.values ? row.values[col.name] : null;
        renderCellDisplay(td, col, val);
        td.addEventListener('dblclick', () => startCellEdit(td, row, col));
        tr.appendChild(td);
      });

      // Split chip
      const tdSplit = document.createElement('td');
      const sp = splitBadgeMap[row.split] || splitBadgeMap.None;
      tdSplit.innerHTML = `<span class="ds-badge ${sp.cls}" style="font-size:0.7rem;padding:0.14rem 0.5rem;">${escapeHtml(sp.label)}</span>`;
      tr.appendChild(tdSplit);

      // Flags chip
      const tdFlags = document.createElement('td');
      if (row.isDuplicate) {
        tdFlags.innerHTML = `<span class="ds-badge ds-badge-amber" style="font-size:0.7rem;padding:0.14rem 0.5rem;"><i class="bi bi-copy"></i>${escapeHtml(t.duplicateChip || 'Duplicate')}</span>`;
      } else {
        tdFlags.innerHTML = '<span class="ds-cell-empty">—</span>';
      }
      tr.appendChild(tdFlags);

      tbodyEl.appendChild(tr);
    });

    syncHeaderCheckbox();
  };

  const syncHeaderCheckbox = () => {
    const checkAll = document.getElementById('ds-grid-check-all');
    if (!checkAll) return;
    const allSelected = state.rows.length > 0 && state.rows.every(r => state.selectedIds.has(r.id));
    checkAll.checked = allSelected;
    checkAll.indeterminate = !allSelected && state.rows.some(r => state.selectedIds.has(r.id));
  };

  const updateSelectionStyles = () => {
    if (!tbodyEl) return;
    tbodyEl.querySelectorAll('tr[data-record-id]').forEach(tr => {
      const id = tr.dataset.recordId;
      const sel = state.selectedIds.has(id);
      tr.classList.toggle('ds-row-selected', sel);
      const cb = tr.querySelector('input[type="checkbox"]');
      if (cb) cb.checked = sel;
    });
    syncHeaderCheckbox();
  };

  const renderPagination = () => {
    if (!rangeEl || !paginationEl) return;
    if (state.totalCount === 0) {
      rangeEl.textContent = t.showingZero || 'Showing 0 of 0';
      paginationEl.innerHTML = '';
      return;
    }

    const start = (state.page - 1) * state.pageSize + 1;
    const end = Math.min(state.page * state.pageSize, state.totalCount);
    rangeEl.textContent = fmt(t.showingRange, start.toLocaleString(), end.toLocaleString(), state.totalCount.toLocaleString());

    paginationEl.innerHTML = '';
    const totalPages = Math.max(1, state.totalPages);

    const makeBtn = (labelHtml, targetPage, disabled, active, aria) => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `ds-page-btn${active ? ' active' : ''}`;
      btn.innerHTML = labelHtml;
      btn.disabled = disabled;
      if (aria) btn.setAttribute('aria-label', aria);
      if (!disabled && !active) {
        btn.addEventListener('click', () => {
          state.page = targetPage;
          loadRecords();
        });
      }
      return btn;
    };

    paginationEl.appendChild(makeBtn('<i class="bi bi-chevron-double-left"></i>', 1, state.page <= 1, false, '«'));
    paginationEl.appendChild(makeBtn('<i class="bi bi-chevron-left"></i>', state.page - 1, state.page <= 1, false, '‹'));

    const windowSize = 5;
    let pStart = Math.max(1, state.page - 2);
    let pEnd = Math.min(totalPages, pStart + windowSize - 1);
    pStart = Math.max(1, pEnd - windowSize + 1);

    for (let p = pStart; p <= pEnd; p++) {
      paginationEl.appendChild(makeBtn(String(p), p, false, p === state.page));
    }

    paginationEl.appendChild(makeBtn('<i class="bi bi-chevron-right"></i>', state.page + 1, state.page >= totalPages, false, '›'));
    paginationEl.appendChild(makeBtn('<i class="bi bi-chevron-double-right"></i>', totalPages, state.page >= totalPages, false, '»'));
  };

  const loadRecords = async () => {
    if (state.abortCtrl) state.abortCtrl.abort();
    state.abortCtrl = new AbortController();

    updateToolbarIndicators();
    if (!state.hasLoadedOnce) renderHeader();
    renderSkeletonRows();

    const params = buildFilterQueryParams(true);
    try {
      const data = await window.DS.fetchJson(`/Datasets/Records/${projectId}?${params.toString()}`, {
        signal: state.abortCtrl.signal
      });
      state.columns = Array.isArray(data.columns) && data.columns.length > 0 ? data.columns : state.columns;
      state.rows = Array.isArray(data.rows) ? data.rows : [];
      state.totalCount = Number(data.totalCount || 0);
      state.page = Number(data.page || 1);
      state.pageSize = Number(data.pageSize || state.pageSize);
      state.totalPages = Number(data.totalPages || 0);
      state.hasLoadedOnce = true;

      renderColVisMenu();
      renderHeader();
      renderRows();
      renderPagination();
      updateToolbarIndicators();
      if (countActiveFilters() === 0) updateRecordCounters(state.totalCount);
    } catch (err) {
      if (err.name === 'AbortError') return;
      if (tbodyEl) tbodyEl.innerHTML = '';
      if (stateEl) {
        stateEl.classList.remove('d-none');
        stateEl.innerHTML = `
          <div class="ds-empty py-5">
            <div class="ds-empty-icon" style="background:rgba(239,68,68,0.14);color:#ef4444;">
              <i class="bi bi-exclamation-triangle"></i>
            </div>
            <h5>${escapeHtml(t.loadError || 'Could not load records.')}</h5>
            <p>${escapeHtml(err.message || '')}</p>
            <button type="button" class="ds-btn-soft" id="ds-grid-retry-btn">
              <i class="bi bi-arrow-clockwise"></i><span>${escapeHtml(t.retry || 'Retry')}</span>
            </button>
          </div>`;
        const retryBtn = document.getElementById('ds-grid-retry-btn');
        if (retryBtn) retryBtn.addEventListener('click', loadRecords);
      }
    }
  };

  const resetAllFilters = () => {
    state.search = '';
    state.split = '';
    state.onlyDuplicates = false;
    state.columnFilters = {};
    state.page = 1;
    if (searchEl) searchEl.value = '';
    if (splitEl) splitEl.value = '';
    if (dupBtn) {
      dupBtn.classList.remove('active');
      dupBtn.setAttribute('aria-pressed', 'false');
    }
    loadRecords();
  };

  // Compare Drawer
  const closeCompareDrawer = () => {
    drawerEl?.classList.remove('open');
    drawerBackdrop?.classList.remove('open');
    drawerEl?.setAttribute('aria-hidden', 'true');
  };

  const openCompareDrawer = async (recordId) => {
    if (!drawerEl || !drawerBody) return;
    drawerEl.classList.add('open');
    drawerBackdrop?.classList.add('open');
    drawerEl.setAttribute('aria-hidden', 'false');
    drawerBody.innerHTML = `
      <div class="ds-skeleton mb-3" style="height:56px;"></div>
      <div class="ds-skeleton mb-2" style="height:28px;"></div>
      <div class="ds-skeleton mb-2" style="height:28px;"></div>
      <div class="ds-skeleton mb-2" style="height:28px;"></div>`;

    try {
      const data = await window.DS.fetchJson(`/Datasets/Compare/${projectId}?recordId=${encodeURIComponent(recordId)}`);
      const diffs = Array.isArray(data.diffs) ? data.diffs : [];
      const changedCount = diffs.filter(d => d.changed).length;

      let metaHtml = '';
      if (!data.rawRecordId) {
        metaHtml = `
          <div class="alert d-flex align-items-center gap-2 py-2 px-3 small mb-3"
               style="background:var(--ds-surface-subtle);border:1px solid var(--ds-border);border-radius:12px;color:var(--ds-text-secondary);">
            <i class="bi bi-pencil-square text-primary"></i>
            <span>${escapeHtml(t.compareManual || 'Manually added record.')}</span>
          </div>`;
      } else {
        const safeUrl = isSafeHttpUrl(data.sourceUrl) ? data.sourceUrl : null;
        metaHtml = `
          <div class="p-3 mb-3 rounded-3" style="background:var(--ds-surface-subtle);border:1px solid var(--ds-border);">
            <div class="d-flex flex-wrap align-items-center justify-content-between gap-2 mb-2">
              <div class="d-flex align-items-center gap-2">
                ${data.extractorKind ? `<span class="ds-badge ds-badge-purple"><i class="bi bi-cpu"></i>${escapeHtml(data.extractorKind)}</span>` : ''}
                <span class="ds-badge ${changedCount > 0 ? 'ds-badge-amber' : 'ds-badge-emerald'}">
                  ${escapeHtml(changedCount > 0 ? fmt(t.compareChanged, changedCount) : (t.compareNoChanges || 'No changes'))}
                </span>
              </div>
            </div>
            ${data.sourceUrl ? `
              <div class="small">
                <span class="text-muted me-1">${escapeHtml(t.compareSourceUrl || 'Source URL')}:</span>
                ${safeUrl
                  ? `<a href="${escapeHtml(safeUrl)}" target="_blank" rel="noopener noreferrer" class="text-break">${escapeHtml(data.sourceUrl)} <i class="bi bi-box-arrow-up-right small"></i></a>`
                  : `<span class="text-break">${escapeHtml(data.sourceUrl)}</span>`}
              </div>` : ''}
          </div>`;
      }

      const rowsHtml = diffs.map(d => `
        <tr class="${d.changed ? 'ds-diff-changed' : ''}">
          <td class="fw-semibold small text-nowrap">
            <div>${escapeHtml(d.column)}</div>
            ${d.changed ? `<span class="ds-badge ds-badge-amber mt-1" style="font-size:0.62rem;padding:0.1rem 0.4rem;">${escapeHtml(t.compareChangedBadge || 'Modified')}</span>` : ''}
          </td>
          <td class="ds-diff-val text-muted">${d.rawValue !== null && d.rawValue !== undefined && d.rawValue !== '' ? escapeHtml(d.rawValue) : '<span class="opacity-50">—</span>'}</td>
          <td class="ds-diff-val fw-medium">${d.processedValue !== null && d.processedValue !== undefined && d.processedValue !== '' ? escapeHtml(d.processedValue) : '<span class="opacity-50">—</span>'}</td>
        </tr>`).join('');

      drawerBody.innerHTML = `
        ${metaHtml}
        <div class="ds-table-wrap">
          <table class="ds-table align-top">
            <thead>
              <tr>
                <th>${escapeHtml(t.compareColColumn || 'Column')}</th>
                <th>${escapeHtml(t.compareColRaw || 'Raw')}</th>
                <th>${escapeHtml(t.compareColProcessed || 'Processed')}</th>
              </tr>
            </thead>
            <tbody>${rowsHtml}</tbody>
          </table>
        </div>`;
    } catch (err) {
      drawerBody.innerHTML = `
        <div class="ds-empty py-5">
          <div class="ds-empty-icon" style="background:rgba(239,68,68,0.14);color:#ef4444;">
            <i class="bi bi-exclamation-triangle"></i>
          </div>
          <h5>${escapeHtml(t.compareLoadError || 'Failed to load comparison data.')}</h5>
          <p>${escapeHtml(err.message || '')}</p>
        </div>`;
    }
  };

  drawerCloseBtn?.addEventListener('click', closeCompareDrawer);
  drawerBackdrop?.addEventListener('click', closeCompareDrawer);
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && drawerEl?.classList.contains('open')) closeCompareDrawer();
  });

  // Toolbar Bindings
  searchEl?.addEventListener('input', debounce(() => {
    state.search = (searchEl.value || '').trim();
    state.page = 1;
    loadRecords();
  }, 300));

  splitEl?.addEventListener('change', () => {
    state.split = splitEl.value;
    state.page = 1;
    loadRecords();
  });

  dupBtn?.addEventListener('click', () => {
    state.onlyDuplicates = !state.onlyDuplicates;
    dupBtn.classList.toggle('active', state.onlyDuplicates);
    dupBtn.setAttribute('aria-pressed', String(state.onlyDuplicates));
    state.page = 1;
    loadRecords();
  });

  clearFiltersBtn?.addEventListener('click', resetAllFilters);

  refreshBtn?.addEventListener('click', () => {
    state.selectedIds.clear();
    loadRecords();
  });

  pageSizeEl?.addEventListener('change', () => {
    state.pageSize = Number(pageSizeEl.value) || 50;
    state.page = 1;
    loadRecords();
  });

  bulkDeleteBtn?.addEventListener('click', async () => {
    const ids = Array.from(state.selectedIds);
    if (ids.length === 0) return;
    const confirmed = await window.DS.confirm(
      t.bulkDeleteTitle || 'Delete selected records?',
      fmt(t.bulkDeleteConfirm, ids.length),
      { danger: true, confirmText: t.deleteText || 'Delete', cancelText: t.cancel || 'Cancel' }
    );
    if (!confirmed) return;

    try {
      const res = await window.DS.fetchJson(`/Datasets/BulkDelete/${projectId}`, {
        method: 'POST',
        body: { recordIds: ids }
      });
      state.selectedIds.clear();
      window.DS.toast(fmt(t.bulkDeleteSuccess, res.deletedCount ?? ids.length), 'success');
      loadRecords();
    } catch (err) {
      window.DS.toast(err.message || t.bulkDeleteError || 'Delete failed.', 'danger');
    }
  });

  // Add Row Modal Submit
  const addRowForm = document.getElementById('ds-add-row-form');
  addRowForm?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const values = {};
    addRowForm.querySelectorAll('[data-col-input]').forEach(el => {
      values[el.dataset.colInput] = el.value === '' ? null : el.value;
    });
    const submitBtn = document.getElementById('ds-add-row-submit');
    if (submitBtn) submitBtn.disabled = true;

    try {
      await window.DS.fetchJson(`/Datasets/AddRow/${projectId}`, {
        method: 'POST',
        body: { values }
      });
      addRowForm.reset();
      const modalEl = document.getElementById('dsAddRowModal');
      window.bootstrap?.Modal.getInstance(modalEl)?.hide();
      window.DS.toast(t.rowAdded || 'New row added.', 'success');
      state.page = 1;
      loadRecords();
    } catch (err) {
      window.DS.toast(err.message || t.rowAddError || 'Failed to add row.', 'danger');
    } finally {
      if (submitBtn) submitBtn.disabled = false;
    }
  });

  // Exports Refresh & Modal Submit
  const splitModeLabel = (mode) => {
    switch (mode) {
      case 'Train': return t.splitTrainMode || 'Train';
      case 'Validation': return t.splitValidationMode || 'Validation';
      case 'Test': return t.splitTestMode || 'Test';
      case 'SeparateFilesZip': return t.splitZipMode || 'Separate files (ZIP)';
      default: return t.splitAllMode || 'All records';
    }
  };
  const formatBadgeClass = (f) => ({
    Csv: 'ds-badge-emerald',
    Jsonl: 'ds-badge-blue',
    Parquet: 'ds-badge-purple',
    Xlsx: 'ds-badge-cyan'
  }[f] || 'ds-badge-slate');

  const refreshExports = async () => {
    try {
      const [exportsList, versionsList] = await Promise.all([
        window.DS.fetchJson(`/Datasets/Exports/${projectId}`),
        state.versionsCache ? Promise.resolve(state.versionsCache) : window.DS.fetchJson(`/Datasets/Versions/${projectId}`)
      ]);
      state.versionsCache = versionsList;
      const versionMap = new Map(versionsList.map(v => [v.id, v]));

      const countEl = document.getElementById('ds-tab-count-exports');
      if (countEl) countEl.textContent = String(exportsList.length);

      const emptyEl = document.getElementById('ds-exports-empty');
      const wrapEl = document.getElementById('ds-exports-table-wrap');
      const tbody = document.getElementById('ds-exports-tbody');
      if (!tbody) return;

      if (exportsList.length === 0) {
        emptyEl?.classList.remove('d-none');
        wrapEl?.classList.add('d-none');
        tbody.innerHTML = '';
        return;
      }

      emptyEl?.classList.add('d-none');
      wrapEl?.classList.remove('d-none');
      tbody.innerHTML = exportsList.map(exp => {
        const ver = exp.versionId ? versionMap.get(exp.versionId) : null;
        const srcBadge = ver
          ? `<span class="ds-badge ds-badge-slate">v${ver.number}</span>`
          : exp.versionId
            ? `<span class="ds-badge ds-badge-slate">Snapshot</span>`
            : `<span class="ds-badge ds-badge-emerald">${escapeHtml(t.exportsLive || 'Live')}</span>`;
        return `
          <tr>
            <td><span class="ds-badge ${formatBadgeClass(exp.format)}">${escapeHtml(String(exp.format || '').toUpperCase())}</span></td>
            <td>${escapeHtml(splitModeLabel(exp.splitMode))}</td>
            <td>${srcBadge}</td>
            <td class="text-end ds-tabular fw-semibold">${Number(exp.recordCount || 0).toLocaleString()}</td>
            <td class="text-end ds-tabular text-muted">${formatBytes(exp.fileSize)}</td>
            <td class="small text-muted text-nowrap">${escapeHtml(formatLocalDate(exp.createdAt))}</td>
            <td class="text-end">
              <a href="/Datasets/DownloadExport/${exp.id}" class="ds-btn-soft py-1 px-2 text-decoration-none" style="font-size:0.78rem;border-radius:9px;">
                <i class="bi bi-download"></i>
                <span>${escapeHtml(t.download || 'Download')}</span>
              </a>
            </td>
          </tr>`;
      }).join('');
    } catch (err) {
      window.DS.toast(err.message || t.exportsLoadError || 'Failed to load exports.', 'danger');
    }
  };

  const exportForm = document.getElementById('ds-export-form');
  exportForm?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const submitBtn = document.getElementById('ds-export-submit');
    if (submitBtn) submitBtn.disabled = true;

    const format = document.getElementById('ds-export-format')?.value || 'Csv';
    const splitMode = document.getElementById('ds-export-split')?.value || 'All';
    const versionIdVal = document.getElementById('ds-export-version')?.value || '';
    const includeMeta = !!document.getElementById('ds-export-meta')?.checked;

    try {
      const created = await window.DS.fetchJson(`/Datasets/Export/${projectId}`, {
        method: 'POST',
        body: {
          format,
          splitMode,
          versionId: versionIdVal || null,
          includeMetadataColumns: includeMeta
        }
      });
      const modalEl = document.getElementById('dsExportModal');
      window.bootstrap?.Modal.getInstance(modalEl)?.hide();
      window.DS.toast(t.exportSuccess || 'Export created.', 'success');
      await refreshExports();
      // Switch to Exports tab so user sees & downloads immediately
      const expTabBtn = document.getElementById('tab-exports-btn');
      if (expTabBtn && window.bootstrap?.Tab) {
        window.bootstrap.Tab.getOrCreateInstance(expTabBtn).show();
      }
      if (created && created.id) {
        const link = document.createElement('a');
        link.href = `/Datasets/DownloadExport/${created.id}`;
        link.download = '';
        document.body.appendChild(link);
        link.click();
        link.remove();
      }
    } catch (err) {
      window.DS.toast(err.message || t.exportError || 'Export failed.', 'danger');
    } finally {
      if (submitBtn) submitBtn.disabled = false;
    }
  });

  // Versions Create, Refresh & Restore
  const syncExportVersionDropdown = (versionsList) => {
    const sel = document.getElementById('ds-export-version');
    if (!sel) return;
    const prev = sel.value;
    sel.innerHTML = `<option value="">${escapeHtml(t.liveDataset || 'Current live dataset')}</option>`;
    versionsList.slice().sort((a, b) => b.number - a.number).forEach(v => {
      const opt = document.createElement('option');
      opt.value = v.id;
      const note = v.note ? ` (${v.note})` : '';
      opt.textContent = `v${v.number} — ${Number(v.recordCount || 0).toLocaleString()}${note}`;
      sel.appendChild(opt);
    });
    if (prev) sel.value = prev;
  };

  const bindRestoreButtons = () => {
    document.querySelectorAll('[data-ds-restore-version]').forEach(btn => {
      if (btn.dataset.dsBound) return;
      btn.dataset.dsBound = 'true';
      btn.addEventListener('click', async () => {
        const versionId = btn.dataset.dsRestoreVersion;
        const num = btn.dataset.dsVersionNumber;
        const confirmed = await window.DS.confirm(
          fmt(t.versionRestoreTitle, num),
          fmt(t.versionRestoreConfirm, num),
          { danger: true, confirmText: t.versionRestore || 'Restore', cancelText: t.cancel || 'Cancel' }
        );
        if (!confirmed) return;

        btn.disabled = true;
        try {
          await window.DS.fetchJson(`/Datasets/RestoreVersion/${versionId}`, { method: 'POST' });
          window.DS.toast(t.versionRestoreSuccess || 'Version restored.', 'success');
          state.selectedIds.clear();
          state.page = 1;
          await loadRecords();
        } catch (err) {
          window.DS.toast(err.message || t.versionRestoreError || 'Restore failed.', 'danger');
        } finally {
          btn.disabled = false;
        }
      });
    });
  };

  const refreshVersions = async () => {
    const list = await window.DS.fetchJson(`/Datasets/Versions/${projectId}`);
    state.versionsCache = list;

    const countEl = document.getElementById('ds-tab-count-versions');
    if (countEl) countEl.textContent = String(list.length);
    const pillEl = document.getElementById('ds-pill-versions');
    if (pillEl) {
      const span = pillEl.querySelector('span');
      if (span) {
        span.textContent = t.versionsPill
          ? fmt(t.versionsPill, list.length)
          : `${list.length} versions`;
      }
    }

    syncExportVersionDropdown(list);

    const emptyEl = document.getElementById('ds-versions-empty');
    const wrapEl = document.getElementById('ds-versions-table-wrap');
    const tbody = document.getElementById('ds-versions-tbody');
    if (!tbody) return;

    const sorted = list.slice().sort((a, b) => b.number - a.number);
    if (sorted.length === 0) {
      emptyEl?.classList.remove('d-none');
      wrapEl?.classList.add('d-none');
      tbody.innerHTML = '';
      return;
    }

    emptyEl?.classList.add('d-none');
    wrapEl?.classList.remove('d-none');
    tbody.innerHTML = sorted.map(v => `
      <tr>
        <td><span class="ds-badge ds-badge-blue">v${v.number}</span></td>
        <td class="text-end ds-tabular fw-semibold">${Number(v.recordCount || 0).toLocaleString()}</td>
        <td class="text-muted">${v.note ? escapeHtml(v.note) : escapeHtml(t.versionNoNote || '—')}</td>
        <td class="small text-muted text-nowrap">${escapeHtml(formatLocalDate(v.createdAt))}</td>
        <td class="text-end">
          <div class="d-inline-flex align-items-center gap-1">
            <button type="button" class="ds-btn-soft py-1 px-2" style="font-size:0.78rem;border-radius:9px;"
                    data-ds-restore-version="${v.id}" data-ds-version-number="${v.number}">
              <i class="bi bi-arrow-counterclockwise"></i>
              <span>${escapeHtml(t.versionRestore || 'Restore')}</span>
            </button>
            <a href="/Datasets/DownloadVersion/${v.id}" class="ds-btn-soft py-1 px-2 text-decoration-none" style="font-size:0.78rem;border-radius:9px;">
              <i class="bi bi-download"></i>
              <span>.jsonl.gz</span>
            </a>
          </div>
        </td>
      </tr>`).join('');
    bindRestoreButtons();
  };

  const versionForm = document.getElementById('ds-version-form');
  versionForm?.addEventListener('submit', async (e) => {
    e.preventDefault();
    const noteEl = document.getElementById('ds-version-note');
    const submitBtn = document.getElementById('ds-version-submit');
    if (submitBtn) submitBtn.disabled = true;

    try {
      const created = await window.DS.fetchJson(`/Datasets/CreateVersion/${projectId}`, {
        method: 'POST',
        body: { note: (noteEl?.value || '').trim() || null }
      });
      if (noteEl) noteEl.value = '';
      const modalEl = document.getElementById('dsVersionModal');
      window.bootstrap?.Modal.getInstance(modalEl)?.hide();
      window.DS.toast(fmt(t.versionCreateSuccess, created.number), 'success');
      await refreshVersions();
    } catch (err) {
      window.DS.toast(err.message || t.versionCreateError || 'Failed to create snapshot.', 'danger');
    } finally {
      if (submitBtn) submitBtn.disabled = false;
    }
  });

  // Sources Tab Refresh & Load More
  const statusBadgeHtml = (status) => {
    const map = {
      Done: ['ds-badge-emerald', false],
      Failed: ['ds-badge-rose', false],
      Fetching: ['ds-badge-blue', true],
      Skipped: ['ds-badge-amber', false],
      Pending: ['ds-badge-slate', false]
    };
    const [cls, pulse] = map[status] || ['ds-badge-slate', false];
    return `<span class="ds-badge ${cls}"><span class="ds-dot${pulse ? ' ds-dot-pulse' : ''}"></span><span>${escapeHtml(status)}</span></span>`;
  };
  const methodBadgeClass = (m) => ({
    Tavily: 'ds-badge-purple',
    Firecrawl: 'ds-badge-amber',
    GeminiSearch: 'ds-badge-blue',
    Upload: 'ds-badge-emerald',
    Crawl: 'ds-badge-cyan'
  }[m] || 'ds-badge-slate');

  const renderSourcesRows = (items, append = false) => {
    const emptyEl = document.getElementById('ds-sources-empty');
    const wrapEl = document.getElementById('ds-sources-table-wrap');
    const tbody = document.getElementById('ds-sources-tbody');
    const footerEl = document.getElementById('ds-sources-footer');
    const countLabel = document.getElementById('ds-sources-count-label');
    const loadMoreBtn = document.getElementById('ds-sources-load-more');
    if (!tbody) return;

    if (!append) state.sourcesCount = items.length;
    else state.sourcesCount += items.length;

    if (state.sourcesCount === 0) {
      emptyEl?.classList.remove('d-none');
      wrapEl?.classList.add('d-none');
      footerEl?.classList.add('d-none');
      tbody.innerHTML = '';
      return;
    }

    emptyEl?.classList.add('d-none');
    wrapEl?.classList.remove('d-none');
    footerEl?.classList.remove('d-none');
    if (countLabel) countLabel.textContent = fmt(t.sourcesShowingCount, state.sourcesCount);
    loadMoreBtn?.classList.toggle('d-none', items.length < 100);

    const html = items.map(src => {
      const safe = isSafeHttpUrl(src.url);
      const label = src.title && src.title.trim() ? src.title : src.url;
      const urlHtml = safe
        ? `<a href="${escapeHtml(src.url)}" target="_blank" rel="noopener noreferrer" class="text-decoration-none">${escapeHtml(label)} <i class="bi bi-box-arrow-up-right ms-1 small opacity-75"></i></a>`
        : escapeHtml(label);
      const httpHtml = src.latestHttpStatus !== null && src.latestHttpStatus !== undefined
        ? `<span class="fw-semibold">${src.latestHttpStatus}</span> · ${formatBytes(src.latestByteSize)}`
        : '—';
      const actionHtml = src.latestFetchId
        ? `<a href="/Datasets/DownloadRawFetch/${src.latestFetchId}" class="ds-btn-soft py-1 px-2 text-decoration-none" style="font-size:0.78rem;border-radius:9px;"><i class="bi bi-download"></i><span>${escapeHtml(t.sourcesDownloadRaw || 'Download Raw')}</span></a>`
        : '<span class="text-muted small">—</span>';
      return `
        <tr>
          <td style="max-width:340px;">
            <div class="text-truncate fw-medium">${urlHtml}</div>
            <div class="small text-muted text-truncate">${escapeHtml(src.domain || '')}</div>
          </td>
          <td><span class="ds-badge ${methodBadgeClass(src.discoveryMethod)}">${escapeHtml(src.discoveryMethod)}</span></td>
          <td>${statusBadgeHtml(src.status)}</td>
          <td><span class="ds-badge ds-badge-slate">${escapeHtml(src.documentKind)}</span></td>
          <td class="text-end ds-tabular text-muted">${src.attempts}</td>
          <td class="text-end ds-tabular fw-semibold">${src.recordCount}</td>
          <td class="small text-muted text-nowrap ds-tabular">${httpHtml}</td>
          <td class="text-end">${actionHtml}</td>
        </tr>`;
    }).join('');

    if (append) tbody.insertAdjacentHTML('beforeend', html);
    else tbody.innerHTML = html;
  };

  document.getElementById('ds-sources-refresh')?.addEventListener('click', async () => {
    state.sourcesPage = 1;
    try {
      const items = await window.DS.fetchJson(`/Datasets/Sources/${projectId}?page=1&pageSize=100`);
      renderSourcesRows(items, false);
    } catch (err) {
      window.DS.toast(err.message || t.sourcesLoadError || 'Failed to load sources.', 'danger');
    }
  });

  document.getElementById('ds-sources-load-more')?.addEventListener('click', async () => {
    const nextPage = state.sourcesPage + 1;
    try {
      const items = await window.DS.fetchJson(`/Datasets/Sources/${projectId}?page=${nextPage}&pageSize=100`);
      state.sourcesPage = nextPage;
      renderSourcesRows(items, true);
    } catch (err) {
      window.DS.toast(err.message || t.sourcesLoadError || 'Failed to load sources.', 'danger');
    }
  });

  // Update URL query string when switching tabs
  document.querySelectorAll('#dsDatasetTabs [data-tab-name]').forEach(btn => {
    btn.addEventListener('shown.bs.tab', () => {
      const tab = btn.dataset.tabName;
      try {
        const url = new URL(window.location.href);
        url.searchParams.set('tab', tab);
        url.searchParams.delete('openExport');
        window.history.replaceState({}, '', url.toString());
      } catch { }
    });
  });

  // Init
  bindRestoreButtons();
  renderColVisMenu();
  loadRecords();

  if (cfg.openExportModal) {
    const expModalEl = document.getElementById('dsExportModal');
    if (expModalEl && window.bootstrap?.Modal) {
      window.bootstrap.Modal.getOrCreateInstance(expModalEl).show();
    }
  }
})();

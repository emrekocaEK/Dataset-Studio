/* ==========================================================================
   Dataset Studio — Dynamic Column Designer & 5-Step Research Wizard
   ========================================================================== */
(function () {
  'use strict';

  const COL_NAME_RE = /^[A-Za-z_][A-Za-z0-9_]{0,63}$/;
  const DATA_TYPES = ['Text', 'Integer', 'Decimal', 'Boolean', 'Date', 'Url', 'Email', 'Category'];

  function escapeAttr(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/"/g, '&quot;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;');
  }

  function normalizeCol(col) {
    return {
      name: String(col?.name ?? col?.Name ?? '').trim(),
      displayName: String(col?.displayName ?? col?.DisplayName ?? '').trim(),
      dataType: DATA_TYPES.includes(col?.dataType ?? col?.DataType) ? (col?.dataType ?? col?.DataType) : 'Text',
      required: Boolean(col?.required ?? col?.Required ?? false),
      description: String(col?.description ?? col?.Description ?? ''),
      selector: String(col?.selector ?? col?.Selector ?? ''),
      allowedValues: Array.isArray(col?.allowedValues ?? col?.AllowedValues)
        ? (col?.allowedValues ?? col?.AllowedValues).map(v => String(v).trim()).filter(Boolean)
        : []
    };
  }

  function createColumnDesigner(config) {
    const container = document.getElementById(config.containerId);
    if (!container) return null;

    const listEl = container.querySelector('[data-cd-rows]');
    const emptyEl = container.querySelector('[data-cd-empty]');
    const summaryEl = container.querySelector('[data-cd-error-summary]');
    const hiddenInput = config.hiddenInputId ? document.getElementById(config.hiddenInputId) : null;
    const i18n = Object.assign({
      colName: 'Column Name',
      displayName: 'Display Label',
      dataType: 'Data Type',
      required: 'Required',
      description: 'AI / Extraction Hint',
      descriptionPlaceholder: 'Describe what value to extract...',
      advanced: 'Advanced',
      selector: 'CSS Selector (optional)',
      selectorPlaceholder: 'e.g. .product-price',
      allowedValues: 'Allowed Values (comma-separated)',
      allowedValuesPlaceholder: 'e.g. Electronics, Home, Books',
      moveUp: 'Move up',
      moveDown: 'Move down',
      duplicate: 'Duplicate',
      remove: 'Remove',
      drag: 'Drag to reorder',
      errRequired: 'Column name is required.',
      errPattern: 'Must match ^[A-Za-z_][A-Za-z0-9_]{0,63}$.',
      errDuplicate: 'Duplicate column name.',
      errAtLeastOne: 'At least one valid column is required.',
      importInvalid: 'Invalid JSON format. Expected an array of column objects.',
      typeLabels: {}
    }, config.i18n || {});

    const templates = config.templates || {};
    let columns = [];
    let dragIndex = -1;

    try {
      const initial = Array.isArray(config.initialColumns)
        ? config.initialColumns
        : JSON.parse((hiddenInput && hiddenInput.value) || '[]');
      columns = initial.map(normalizeCol);
    } catch {
      columns = [];
    }

    function toPayload() {
      return columns.map(c => ({
        name: c.name.trim(),
        displayName: (c.displayName || c.name).trim(),
        dataType: c.dataType,
        required: Boolean(c.required),
        description: c.description?.trim() || null,
        selector: c.selector?.trim() || null,
        allowedValues: (c.allowedValues || []).map(v => v.trim()).filter(Boolean)
      }));
    }

    function syncHidden() {
      if (hiddenInput) {
        hiddenInput.value = JSON.stringify(toPayload());
      }
    }

    function validate() {
      const seen = new Map();
      const rowErrors = columns.map(() => []);
      const globalErrors = [];

      if (columns.length === 0) {
        globalErrors.push(i18n.errAtLeastOne);
      }

      columns.forEach((col, idx) => {
        const name = (col.name || '').trim();
        if (!name) {
          rowErrors[idx].push(i18n.errRequired);
        } else if (!COL_NAME_RE.test(name)) {
          rowErrors[idx].push(i18n.errPattern);
        } else {
          const lower = name.toLowerCase();
          if (seen.has(lower)) {
            rowErrors[idx].push(i18n.errDuplicate);
            const firstIdx = seen.get(lower);
            if (!rowErrors[firstIdx].includes(i18n.errDuplicate)) {
              rowErrors[firstIdx].push(i18n.errDuplicate);
            }
          } else {
            seen.set(lower, idx);
          }
        }
      });

      const hasErrors = globalErrors.length > 0 || rowErrors.some(e => e.length > 0);
      return { valid: !hasErrors, globalErrors, rowErrors };
    }

    function updateValidationUi() {
      const result = validate();
      const rows = listEl.querySelectorAll('[data-cd-index]');
      rows.forEach((row, idx) => {
        const errs = result.rowErrors[idx] || [];
        const nameInput = row.querySelector('[data-cd-field="name"]');
        const errEl = row.querySelector('[data-cd-row-error]');
        if (nameInput) {
          nameInput.classList.toggle('is-invalid', errs.length > 0);
        }
        if (errEl) {
          errEl.textContent = errs.join(' ');
          errEl.classList.toggle('d-none', errs.length === 0);
        }
      });

      if (summaryEl) {
        if (result.valid) {
          summaryEl.classList.add('d-none');
          summaryEl.textContent = '';
        } else {
          const count = result.rowErrors.filter(e => e.length > 0).length;
          summaryEl.classList.remove('d-none');
          summaryEl.textContent = result.globalErrors.length > 0
            ? result.globalErrors[0]
            : `${count} invalid column(s).`;
        }
      }

      if (typeof config.onChange === 'function') {
        config.onChange(toPayload(), result.valid);
      }

      return result;
    }

    function render() {
      listEl.innerHTML = '';
      if (emptyEl) {
        emptyEl.classList.toggle('d-none', columns.length > 0);
      }

      columns.forEach((col, idx) => {
        const advId = `${config.containerId}-adv-${idx}`;
        const hasAdv = Boolean(col.selector || (col.allowedValues && col.allowedValues.length > 0));
        const row = document.createElement('div');
        row.className = 'ds-card p-3 mb-2 ds-cd-row';
        row.draggable = true;
        row.dataset.cdIndex = String(idx);
        row.style.borderRadius = '14px';
        row.style.background = 'var(--ds-surface-subtle)';

        const typeOptions = DATA_TYPES.map(t => {
          const label = i18n.typeLabels[t] || t;
          return `<option value="${t}" ${col.dataType === t ? 'selected' : ''}>${escapeAttr(label)}</option>`;
        }).join('');

        row.innerHTML = `
          <div class="d-flex align-items-start gap-2">
            <div class="pt-1 text-muted flex-shrink-0" style="cursor:grab;" title="${escapeAttr(i18n.drag)}" data-cd-handle>
              <i class="bi bi-grip-vertical fs-5"></i>
            </div>
            <div class="flex-grow-1 min-w-0">
              <div class="row g-2 align-items-end">
                <div class="col-12 col-md-3">
                  <label class="form-label mb-1 small">${escapeAttr(i18n.colName)} *</label>
                  <input type="text" class="form-control form-control-sm font-monospace" data-cd-field="name"
                         value="${escapeAttr(col.name)}" placeholder="column_name" maxlength="64" autocomplete="off" />
                </div>
                <div class="col-12 col-md-3">
                  <label class="form-label mb-1 small">${escapeAttr(i18n.displayName)}</label>
                  <input type="text" class="form-control form-control-sm" data-cd-field="displayName"
                         value="${escapeAttr(col.displayName)}" placeholder="${escapeAttr(i18n.displayName)}" maxlength="120" />
                </div>
                <div class="col-6 col-md-2">
                  <label class="form-label mb-1 small">${escapeAttr(i18n.dataType)}</label>
                  <select class="form-select form-select-sm" data-cd-field="dataType">${typeOptions}</select>
                </div>
                <div class="col-6 col-md-2">
                  <div class="form-check form-switch pb-1">
                    <input class="form-check-input" type="checkbox" data-cd-field="required" id="${advId}-req" ${col.required ? 'checked' : ''} />
                    <label class="form-check-label small" for="${advId}-req">${escapeAttr(i18n.required)}</label>
                  </div>
                </div>
                <div class="col-12 col-md-2 d-flex justify-content-md-end gap-1 pb-1">
                  <button type="button" class="ds-icon-btn" style="width:30px;height:30px;border-radius:8px;" data-cd-action="up" title="${escapeAttr(i18n.moveUp)}" ${idx === 0 ? 'disabled' : ''}>
                    <i class="bi bi-arrow-up small"></i>
                  </button>
                  <button type="button" class="ds-icon-btn" style="width:30px;height:30px;border-radius:8px;" data-cd-action="down" title="${escapeAttr(i18n.moveDown)}" ${idx === columns.length - 1 ? 'disabled' : ''}>
                    <i class="bi bi-arrow-down small"></i>
                  </button>
                  <button type="button" class="ds-icon-btn" style="width:30px;height:30px;border-radius:8px;" data-cd-action="duplicate" title="${escapeAttr(i18n.duplicate)}">
                    <i class="bi bi-copy small"></i>
                  </button>
                  <button type="button" class="ds-icon-btn text-danger" style="width:30px;height:30px;border-radius:8px;" data-cd-action="remove" title="${escapeAttr(i18n.remove)}">
                    <i class="bi bi-trash3 small"></i>
                  </button>
                </div>
              </div>
              <div class="small text-danger mt-1 d-none" data-cd-row-error></div>
              <div class="row g-2 mt-1 align-items-center">
                <div class="col-12 col-md-9">
                  <input type="text" class="form-control form-control-sm" data-cd-field="description"
                         value="${escapeAttr(col.description)}" placeholder="${escapeAttr(i18n.descriptionPlaceholder)}" maxlength="500" />
                </div>
                <div class="col-12 col-md-3 text-md-end">
                  <button type="button" class="btn btn-sm btn-link text-decoration-none p-0 small" data-bs-toggle="collapse" data-bs-target="#${advId}">
                    <i class="bi bi-sliders2 me-1"></i>${escapeAttr(i18n.advanced)}
                  </button>
                </div>
              </div>
              <div class="collapse ${hasAdv || col.dataType === 'Category' ? 'show' : ''} mt-2" id="${advId}">
                <div class="row g-2 pt-2 border-top" style="border-color:var(--ds-border)!important;">
                  <div class="col-12 col-md-6">
                    <label class="form-label mb-1 small">${escapeAttr(i18n.selector)}</label>
                    <input type="text" class="form-control form-control-sm font-monospace" data-cd-field="selector"
                           value="${escapeAttr(col.selector)}" placeholder="${escapeAttr(i18n.selectorPlaceholder)}" maxlength="500" />
                  </div>
                  <div class="col-12 col-md-6" data-cd-allowed-wrap>
                    <label class="form-label mb-1 small">${escapeAttr(i18n.allowedValues)}</label>
                    <input type="text" class="form-control form-control-sm" data-cd-field="allowedValues"
                           value="${escapeAttr((col.allowedValues || []).join(', '))}" placeholder="${escapeAttr(i18n.allowedValuesPlaceholder)}" />
                  </div>
                </div>
              </div>
            </div>
          </div>`;

        // Field bindings
        row.querySelectorAll('[data-cd-field]').forEach(el => {
          const field = el.dataset.cdField;
          const evt = el.type === 'checkbox' || el.tagName === 'SELECT' ? 'change' : 'input';
          el.addEventListener(evt, () => {
            if (field === 'required') {
              columns[idx].required = el.checked;
            } else if (field === 'allowedValues') {
              columns[idx].allowedValues = el.value.split(',').map(v => v.trim()).filter(Boolean);
            } else if (field === 'dataType') {
              columns[idx].dataType = el.value;
            } else {
              columns[idx][field] = el.value;
            }
            syncHidden();
            updateValidationUi();
          });
        });

        // Row action buttons
        row.querySelectorAll('[data-cd-action]').forEach(btn => {
          btn.addEventListener('click', () => {
            const action = btn.dataset.cdAction;
            if (action === 'remove') {
              columns.splice(idx, 1);
            } else if (action === 'duplicate') {
              const copy = Object.assign({}, columns[idx], {
                name: `${columns[idx].name}_copy`,
                allowedValues: [...(columns[idx].allowedValues || [])]
              });
              columns.splice(idx + 1, 0, copy);
            } else if (action === 'up' && idx > 0) {
              const [item] = columns.splice(idx, 1);
              columns.splice(idx - 1, 0, item);
            } else if (action === 'down' && idx < columns.length - 1) {
              const [item] = columns.splice(idx, 1);
              columns.splice(idx + 1, 0, item);
            }
            syncHidden();
            render();
          });
        });

        // Drag & Drop reordering
        row.addEventListener('dragstart', e => {
          if (e.target && ['INPUT', 'SELECT', 'TEXTAREA', 'BUTTON'].includes(e.target.tagName)) {
            e.preventDefault();
            return;
          }
          dragIndex = idx;
          row.style.opacity = '0.55';
          e.dataTransfer.effectAllowed = 'move';
          e.dataTransfer.setData('text/plain', String(idx));
        });
        row.addEventListener('dragend', () => {
          dragIndex = -1;
          row.style.opacity = '';
          listEl.querySelectorAll('.ds-cd-row').forEach(r => r.classList.remove('border-primary'));
        });
        row.addEventListener('dragover', e => {
          e.preventDefault();
          if (dragIndex >= 0 && dragIndex !== idx) {
            row.classList.add('border-primary');
          }
        });
        row.addEventListener('dragleave', () => {
          row.classList.remove('border-primary');
        });
        row.addEventListener('drop', e => {
          e.preventDefault();
          row.classList.remove('border-primary');
          if (dragIndex < 0 || dragIndex === idx) return;
          const [moved] = columns.splice(dragIndex, 1);
          columns.splice(idx, 0, moved);
          dragIndex = -1;
          syncHidden();
          render();
        });

        listEl.appendChild(row);
      });

      syncHidden();
      updateValidationUi();
    }

    // Toolbar buttons
    container.querySelectorAll('[data-cd-add]').forEach(btn => {
      btn.addEventListener('click', () => {
        columns.push(normalizeCol({
          name: `field_${columns.length + 1}`,
          displayName: `Field ${columns.length + 1}`,
          dataType: 'Text'
        }));
        syncHidden();
        render();
      });
    });

    container.querySelectorAll('[data-cd-template]').forEach(btn => {
      btn.addEventListener('click', () => {
        const key = btn.dataset.cdTemplate;
        if (templates[key]) {
          columns = templates[key].map(normalizeCol);
          syncHidden();
          render();
          if (window.DS) window.DS.toast(`Template applied: ${btn.textContent.trim()}`, 'info');
        }
      });
    });

    container.querySelectorAll('[data-cd-export]').forEach(btn => {
      btn.addEventListener('click', () => {
        const json = JSON.stringify(toPayload(), null, 2);
        const blob = new Blob([json], { type: 'application/json' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = 'dataset-schema.json';
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(url);
      });
    });

    // Import JSON modal binding
    const importModalEl = config.importModalId ? document.getElementById(config.importModalId) : null;
    if (importModalEl) {
      const textarea = importModalEl.querySelector('[data-cd-import-text]');
      const errBox = importModalEl.querySelector('[data-cd-import-error]');
      const applyBtn = importModalEl.querySelector('[data-cd-import-apply]');
      const fileInput = importModalEl.querySelector('[data-cd-import-file]');

      if (fileInput && textarea) {
        fileInput.addEventListener('change', async () => {
          const f = fileInput.files && fileInput.files[0];
          if (!f) return;
          textarea.value = await f.text();
        });
      }

      if (applyBtn && textarea) {
        applyBtn.addEventListener('click', () => {
          try {
            const parsed = JSON.parse(textarea.value);
            if (!Array.isArray(parsed)) throw new Error('Not an array');
            columns = parsed.map(normalizeCol);
            if (errBox) errBox.classList.add('d-none');
            syncHidden();
            render();
            if (window.bootstrap && window.bootstrap.Modal) {
              const m = window.bootstrap.Modal.getInstance(importModalEl);
              if (m) m.hide();
            }
          } catch {
            if (errBox) {
              errBox.textContent = i18n.importInvalid;
              errBox.classList.remove('d-none');
            }
          }
        });
      }
    }

    render();

    return {
      getColumns: toPayload,
      setColumns(newCols) {
        columns = (Array.isArray(newCols) ? newCols : []).map(normalizeCol);
        syncHidden();
        render();
      },
      validate,
      syncHidden
    };
  }

  function initWizard(config) {
    const form = document.getElementById(config.formId || 'ds-wizard-form');
    if (!form) return;

    const totalSteps = 5;
    let currentStep = 1;
    let maxVisited = 1;

    const stepPanels = form.querySelectorAll('[data-wizard-panel]');
    const stepButtons = document.querySelectorAll('[data-wizard-step]');
    const btnPrev = document.getElementById('ds-wizard-prev');
    const btnNext = document.getElementById('ds-wizard-next');
    const btnSubmit = document.getElementById('ds-wizard-submit');
    const urlsTextarea = document.getElementById('UrlsText');
    const autoDiscoverCheck = document.getElementById('AutoDiscover');
    const topicInput = document.getElementById('Topic');
    const projectSelect = document.getElementById('ProjectId');
    const newProjectNameInput = document.getElementById('NewProjectName');
    const jobNameInput = document.getElementById('JobName');
    const projectSchemas = config.projectSchemas || {};

    // Restore URLs passed via sessionStorage from Discovery when list is large
    try {
      const pendingUrls = sessionStorage.getItem('ds_discovery_urls');
      if (pendingUrls && urlsTextarea && !urlsTextarea.value.trim()) {
        urlsTextarea.value = pendingUrls;
        sessionStorage.removeItem('ds_discovery_urls');
      }
      const pendingTopic = sessionStorage.getItem('ds_discovery_topic');
      if (pendingTopic && topicInput && !topicInput.value.trim()) {
        topicInput.value = pendingTopic;
        sessionStorage.removeItem('ds_discovery_topic');
      }
    } catch { }

    const designer = createColumnDesigner({
      containerId: 'ds-wizard-column-designer',
      hiddenInputId: 'ColumnsJson',
      importModalId: 'ds-schema-import-modal',
      templates: config.templates || {},
      i18n: config.designerI18n || {}
    });

    function getProjectMode() {
      const checked = form.querySelector('input[name="ProjectMode"]:checked');
      return checked ? checked.value : 'existing';
    }

    function updateProjectModeUi() {
      const mode = getProjectMode();
      const existingWrap = document.getElementById('ds-project-existing-wrap');
      const newWrap = document.getElementById('ds-project-new-wrap');
      const saveSchemaWrap = document.getElementById('ds-save-schema-wrap');
      if (existingWrap) existingWrap.classList.toggle('d-none', mode !== 'existing');
      if (newWrap) newWrap.classList.toggle('d-none', mode !== 'new');
      if (saveSchemaWrap) saveSchemaWrap.classList.toggle('d-none', mode === 'new');
    }

    form.querySelectorAll('input[name="ProjectMode"]').forEach(r => {
      r.addEventListener('change', updateProjectModeUi);
    });
    updateProjectModeUi();

    if (projectSelect && designer) {
      projectSelect.addEventListener('change', () => {
        const pid = projectSelect.value;
        if (pid && projectSchemas[pid]) {
          try {
            designer.setColumns(JSON.parse(projectSchemas[pid]));
          } catch { }
        }
      });
    }

    // URL validator & duplicate detector
    function parseUrls() {
      const rawLines = (urlsTextarea ? urlsTextarea.value : '')
        .split(/\r?\n/)
        .map(l => l.trim())
        .filter(Boolean);

      const seen = new Set();
      const valid = [];
      const invalid = [];
      const duplicates = [];

      rawLines.forEach(line => {
        try {
          const u = new URL(line);
          if (u.protocol !== 'http:' && u.protocol !== 'https:') {
            invalid.push(line);
            return;
          }
          const key = u.href.toLowerCase();
          if (seen.has(key)) {
            duplicates.push(line);
          } else {
            seen.add(key);
            valid.push(u.href);
          }
        } catch {
          invalid.push(line);
        }
      });

      return { valid, invalid, duplicates };
    }

    function updateUrlStats() {
      const { valid, invalid, duplicates } = parseUrls();
      const validEl = document.getElementById('ds-url-valid-count');
      const invalidEl = document.getElementById('ds-url-invalid-count');
      const dupEl = document.getElementById('ds-url-dup-count');
      const cleanBtn = document.getElementById('ds-url-clean-btn');

      if (validEl) validEl.textContent = String(valid.length);
      if (invalidEl) invalidEl.textContent = String(invalid.length);
      if (dupEl) dupEl.textContent = String(duplicates.length);
      if (cleanBtn) cleanBtn.classList.toggle('d-none', invalid.length === 0 && duplicates.length === 0);
    }

    if (urlsTextarea) {
      urlsTextarea.addEventListener('input', updateUrlStats);
      updateUrlStats();
    }

    const cleanBtn = document.getElementById('ds-url-clean-btn');
    if (cleanBtn && urlsTextarea) {
      cleanBtn.addEventListener('click', () => {
        const { valid } = parseUrls();
        urlsTextarea.value = valid.join('\n');
        updateUrlStats();
      });
    }

    // Duration presets
    const durationHidden = document.getElementById('DurationPreset');
    const customDurationWrap = document.getElementById('ds-custom-duration-wrap');
    form.querySelectorAll('[data-duration-preset]').forEach(btn => {
      btn.addEventListener('click', () => {
        form.querySelectorAll('[data-duration-preset]').forEach(b => b.classList.remove('active'));
        btn.classList.add('active');
        const val = btn.dataset.durationPreset;
        if (durationHidden) durationHidden.value = val;
        if (customDurationWrap) customDurationWrap.classList.toggle('d-none', val !== 'custom');
      });
    });

    function buildReviewSummary() {
      const setText = (id, value) => {
        const el = document.getElementById(id);
        if (el) el.textContent = value;
      };

      const mode = getProjectMode();
      let projLabel = '—';
      if (mode === 'new') {
        projLabel = `${(newProjectNameInput?.value || '').trim() || '—'} ${config.reviewI18n?.newProjectSuffix || ''}`;
      } else if (projectSelect && projectSelect.selectedIndex >= 0) {
        projLabel = projectSelect.options[projectSelect.selectedIndex].text || '—';
      }

      const cols = designer ? designer.getColumns() : [];
      const urls = parseUrls().valid;
      const autoDisc = Boolean(autoDiscoverCheck?.checked);
      const maxSources = document.getElementById('MaxSources')?.value || '200';
      const maxDepth = document.getElementById('MaxDepth')?.value || '1';
      const durPreset = durationHidden?.value || '60';
      const durText = durPreset === 'unlimited'
        ? (config.reviewI18n?.unlimited || 'Unlimited')
        : durPreset === 'custom'
          ? `${document.getElementById('CustomDurationMinutes')?.value || 60} min`
          : `${durPreset} min`;

      const formats = Array.from(form.querySelectorAll('input[name="AllowedFormats"]:checked')).map(c => c.value);
      const ai = document.getElementById('UseAiExtraction')?.checked ? 'AI' : '';
      const fc = document.getElementById('UseFirecrawl')?.checked ? 'Firecrawl' : '';
      const aiFc = [ai, fc].filter(Boolean).join(' + ') || (config.reviewI18n?.none || 'None');
      const par = document.getElementById('Parallelism')?.value || '3';
      const delay = document.getElementById('RequestDelayMs')?.value || '500';
      const retries = document.getElementById('MaxRetries')?.value || '3';
      const exp = document.getElementById('PreferredExportFormat')?.value || 'Csv';

      setText('ds-rev-project', projLabel);
      setText('ds-rev-jobname', (jobNameInput?.value || '').trim() || '—');
      setText('ds-rev-topic', (topicInput?.value || '').trim() || '—');
      setText('ds-rev-columns', `${cols.length} (${cols.slice(0, 6).map(c => c.name).join(', ')}${cols.length > 6 ? '…' : ''})`);
      setText('ds-rev-urls', `${urls.length}`);
      setText('ds-rev-autodiscover', autoDisc ? (config.reviewI18n?.yes || 'Yes') : (config.reviewI18n?.no || 'No'));
      setText('ds-rev-limits-scope', `${maxSources} / depth ${maxDepth}`);
      setText('ds-rev-duration', durText);
      setText('ds-rev-formats', formats.join(', ') || '—');
      setText('ds-rev-ai', aiFc);
      setText('ds-rev-concurrency', `${par} / ${delay}ms / ${retries}`);
      setText('ds-rev-export', exp);
    }

    function validateStep(step) {
      if (step === 1) {
        const mode = getProjectMode();
        if (mode === 'new') {
          if (!newProjectNameInput || !newProjectNameInput.value.trim()) {
            newProjectNameInput?.classList.add('is-invalid');
            newProjectNameInput?.focus();
            return false;
          }
          newProjectNameInput.classList.remove('is-invalid');
        } else if (!projectSelect || !projectSelect.value) {
          projectSelect?.classList.add('is-invalid');
          projectSelect?.focus();
          return false;
        } else {
          projectSelect.classList.remove('is-invalid');
        }

        if (!jobNameInput || !jobNameInput.value.trim()) {
          jobNameInput?.classList.add('is-invalid');
          jobNameInput?.focus();
          return false;
        }
        jobNameInput.classList.remove('is-invalid');
        return true;
      }

      if (step === 2 && designer) {
        const schemaMode = form.querySelector('input[name="SchemaMode"]:checked')?.value || 'auto';
        if (schemaMode === 'auto') return true;
        const res = designer.validate();
        if (!res.valid && window.DS) {
          window.DS.toast(res.globalErrors[0] || config.designerI18n?.errPattern || 'Fix invalid columns.', 'warning');
        }
        return res.valid;
      }

      if (step === 3) {
        const { valid } = parseUrls();
        const autoDisc = Boolean(autoDiscoverCheck?.checked);
        const topic = (topicInput?.value || '').trim();
        const errEl = document.getElementById('ds-sources-error');
        const ok = valid.length > 0 || (autoDisc && topic.length > 0);
        if (errEl) errEl.classList.toggle('d-none', ok);
        if (!ok) urlsTextarea?.focus();
        return ok;
      }

      return true;
    }

    function showStep(step) {
      currentStep = Math.max(1, Math.min(totalSteps, step));
      if (currentStep > maxVisited) maxVisited = currentStep;

      stepPanels.forEach(p => {
        const s = Number(p.dataset.wizardPanel);
        p.classList.toggle('d-none', s !== currentStep);
      });

      stepButtons.forEach(btn => {
        const s = Number(btn.dataset.wizardStep);
        btn.classList.remove('active', 'done');
        if (s === currentStep) btn.classList.add('active');
        else if (s < currentStep) btn.classList.add('done');
      });

      if (btnPrev) btnPrev.disabled = currentStep === 1;
      if (btnNext) btnNext.classList.toggle('d-none', currentStep === totalSteps);
      if (btnSubmit) btnSubmit.classList.toggle('d-none', currentStep !== totalSteps);

      if (currentStep === 5) buildReviewSummary();
      window.scrollTo({ top: 0, behavior: 'smooth' });
    }

    btnPrev?.addEventListener('click', () => showStep(currentStep - 1));
    btnNext?.addEventListener('click', () => {
      if (validateStep(currentStep)) {
        showStep(currentStep + 1);
      }
    });

    stepButtons.forEach(btn => {
      btn.addEventListener('click', () => {
        const target = Number(btn.dataset.wizardStep);
        if (target <= currentStep || target <= maxVisited) {
          showStep(target);
        } else if (validateStep(currentStep)) {
          showStep(target);
        }
      });
    });

    const manualSchemaPanel = document.getElementById('ds-manual-schema-panel');
    function syncSchemaModeUi() {
      const mode = form.querySelector('input[name="SchemaMode"]:checked')?.value || 'auto';
      manualSchemaPanel?.classList.toggle('d-none', mode !== 'custom');
    }
    form.querySelectorAll('input[name="SchemaMode"]').forEach(r => r.addEventListener('change', syncSchemaModeUi));
    syncSchemaModeUi();

    form.addEventListener('submit', e => {
      const submitter = e.submitter;
      const isQuickAuto = submitter && submitter.name === 'QuickAutoLaunch';
      if (isQuickAuto) {
        if (!validateStep(1)) {
          e.preventDefault();
          showStep(1);
        }
        return;
      }
      if (designer) designer.syncHidden();
      for (let s = 1; s <= 3; s++) {
        if (!validateStep(s)) {
          e.preventDefault();
          showStep(s);
          return;
        }
      }
    });

    showStep(1);
  }

  window.DSColumnDesigner = { init: createColumnDesigner };
  window.DSWizard = { init: initWizard };
})();

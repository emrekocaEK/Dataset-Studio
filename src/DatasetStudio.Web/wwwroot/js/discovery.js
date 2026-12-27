/* ==========================================================================
   Dataset Studio — Data Discovery (Search AJAX + Drag-Drop File Upload)
   ========================================================================== */
(function () {
  'use strict';

  const ALLOWED_EXTS = ['.csv', '.json', '.jsonl', '.xlsx', '.pdf', '.parquet'];
  const MAX_FILE_BYTES = 100 * 1024 * 1024;

  function formatBytes(bytes) {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
  }

  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function providerBadgeClass(provider) {
    const p = String(provider || '').toLowerCase();
    if (p.includes('tavily')) return 'ds-badge-blue';
    if (p.includes('firecrawl')) return 'ds-badge-purple';
    if (p.includes('gemini')) return 'ds-badge-cyan';
    return 'ds-badge-slate';
  }

  function init(config) {
    const i18n = config.i18n || {};

    // ------------------ TOPIC SEARCH ------------------
    const searchForm = document.getElementById('ds-discovery-search-form');
    const topicInput = document.getElementById('ds-discovery-topic');
    const contextSelect = document.getElementById('ds-discovery-project-context');
    const maxInput = document.getElementById('ds-discovery-max');
    const searchBtn = document.getElementById('ds-discovery-search-btn');
    const skeleton = document.getElementById('ds-discovery-skeleton');
    const emptyState = document.getElementById('ds-discovery-empty');
    const noResultsState = document.getElementById('ds-discovery-no-results');
    const resultsWrap = document.getElementById('ds-discovery-results-wrap');
    const resultsList = document.getElementById('ds-discovery-results-list');
    const warningsBox = document.getElementById('ds-discovery-warnings');
    const providersUsedEl = document.getElementById('ds-discovery-providers-used');
    const selectedCountEl = document.getElementById('ds-discovery-selected-count');
    const selectAllBtn = document.getElementById('ds-discovery-select-all');
    const clearSelBtn = document.getElementById('ds-discovery-clear-selection');
    const startNewBtn = document.getElementById('ds-discovery-start-new');
    const addExistingBtn = document.getElementById('ds-discovery-add-existing');
    const addModalEl = document.getElementById('ds-discovery-add-modal');
    const addConfirmBtn = document.getElementById('ds-discovery-add-confirm');
    const addProjectSelect = document.getElementById('ds-discovery-add-project');
    const addJobNameInput = document.getElementById('ds-discovery-add-jobname');

    let currentHits = [];
    const selectedUrls = new Set();

    function updateSelectionUi() {
      const count = selectedUrls.size;
      if (selectedCountEl) selectedCountEl.textContent = String(count);
      if (startNewBtn) startNewBtn.disabled = count === 0;
      if (addExistingBtn) addExistingBtn.disabled = count === 0;
    }

    function renderHits(hits, providersUsed, warnings) {
      currentHits = hits || [];
      selectedUrls.clear();
      resultsList.innerHTML = '';

      if (warningsBox) {
        if (warnings && warnings.length > 0) {
          warningsBox.innerHTML = warnings.map(w => `<div><i class="bi bi-exclamation-circle me-1"></i>${escapeHtml(w)}</div>`).join('');
          warningsBox.classList.remove('d-none');
        } else {
          warningsBox.classList.add('d-none');
          warningsBox.innerHTML = '';
        }
      }

      if (providersUsedEl) {
        providersUsedEl.innerHTML = (providersUsed || [])
          .map(p => `<span class="ds-badge ${providerBadgeClass(p)}">${escapeHtml(p)}</span>`)
          .join(' ');
      }

      if (currentHits.length === 0) {
        resultsWrap?.classList.add('d-none');
        noResultsState?.classList.remove('d-none');
        updateSelectionUi();
        return;
      }

      noResultsState?.classList.add('d-none');
      resultsWrap?.classList.remove('d-none');

      currentHits.forEach((hit, idx) => {
        const pct = Math.max(0, Math.min(100, Math.round((hit.score || 0) <= 1 ? (hit.score || 0) * 100 : (hit.score || 0))));
        const item = document.createElement('label');
        item.className = 'ds-card p-3 mb-2 d-flex align-items-start gap-3 ds-card-hover';
        item.style.cursor = 'pointer';
        item.style.borderRadius = '14px';
        item.htmlFor = `ds-hit-${idx}`;

        item.innerHTML = `
          <input class="form-check-input mt-1 flex-shrink-0" type="checkbox" id="ds-hit-${idx}" value="${escapeHtml(hit.url)}" />
          <div class="flex-grow-1 min-w-0">
            <div class="d-flex flex-wrap align-items-center justify-content-between gap-2 mb-1">
              <div class="fw-semibold text-truncate" style="color:var(--ds-text);max-width:72%;">
                ${escapeHtml(hit.title || hit.url)}
              </div>
              <div class="d-flex align-items-center gap-2 flex-shrink-0">
                <span class="ds-badge ${providerBadgeClass(hit.provider)}">${escapeHtml(hit.provider)}</span>
                <span class="ds-badge ds-badge-slate">${escapeHtml(i18n.scoreLabel || 'Score')}: ${pct}%</span>
              </div>
            </div>
            <div class="small text-muted mb-1">${escapeHtml(hit.snippet || '')}</div>
            <div class="small font-monospace text-truncate" style="color:var(--ds-blue);">
              <a href="${escapeHtml(hit.url)}" target="_blank" rel="noopener noreferrer" onclick="event.stopPropagation();">
                ${escapeHtml(hit.url)} <i class="bi bi-box-arrow-up-right ms-1" style="font-size:0.7rem;"></i>
              </a>
            </div>
          </div>`;

        const cb = item.querySelector('input[type="checkbox"]');
        cb.addEventListener('change', () => {
          if (cb.checked) selectedUrls.add(hit.url);
          else selectedUrls.delete(hit.url);
          updateSelectionUi();
        });

        resultsList.appendChild(item);
      });

      updateSelectionUi();
    }

    if (searchForm) {
      searchForm.addEventListener('submit', async e => {
        e.preventDefault();
        const topic = (topicInput?.value || '').trim();
        if (!topic) {
          window.DS.toast(i18n.topicRequired || 'Please enter a topic.', 'warning');
          topicInput?.focus();
          return;
        }

        emptyState?.classList.add('d-none');
        noResultsState?.classList.add('d-none');
        resultsWrap?.classList.add('d-none');
        skeleton?.classList.remove('d-none');
        if (searchBtn) {
          searchBtn.disabled = true;
          searchBtn.dataset.origHtml = searchBtn.innerHTML;
          searchBtn.innerHTML = `<span class="spinner-border spinner-border-sm me-2"></span>${escapeHtml(i18n.searching || 'Searching...')}`;
        }

        try {
          const data = await window.DS.fetchJson('/Discovery/Search', {
            method: 'POST',
            body: {
              topic,
              projectId: contextSelect?.value || null,
              maxResults: Number(maxInput?.value || 15)
            }
          });

          renderHits(data.hits || [], data.providersUsed || [], data.warnings || []);
        } catch (err) {
          emptyState?.classList.remove('d-none');
          window.DS.toast(err.message || i18n.searchError || 'Search failed.', 'danger');
        } finally {
          skeleton?.classList.add('d-none');
          if (searchBtn) {
            searchBtn.disabled = false;
            if (searchBtn.dataset.origHtml) searchBtn.innerHTML = searchBtn.dataset.origHtml;
          }
        }
      });
    }

    selectAllBtn?.addEventListener('click', () => {
      resultsList?.querySelectorAll('input[type="checkbox"]').forEach(cb => {
        cb.checked = true;
        selectedUrls.add(cb.value);
      });
      updateSelectionUi();
    });

    clearSelBtn?.addEventListener('click', () => {
      resultsList?.querySelectorAll('input[type="checkbox"]').forEach(cb => {
        cb.checked = false;
      });
      selectedUrls.clear();
      updateSelectionUi();
    });

    startNewBtn?.addEventListener('click', () => {
      if (selectedUrls.size === 0) return;
      const topic = (topicInput?.value || '').trim();
      const urls = Array.from(selectedUrls);
      const joined = urls.join('\n');
      if (joined.length > 1200) {
        try {
          sessionStorage.setItem('ds_discovery_urls', joined);
          if (topic) sessionStorage.setItem('ds_discovery_topic', topic);
        } catch { }
        window.location.href = `/ResearchJobs/New?topic=${encodeURIComponent(topic)}`;
      } else {
        window.location.href = `/ResearchJobs/New?topic=${encodeURIComponent(topic)}&urls=${encodeURIComponent(joined)}`;
      }
    });

    addExistingBtn?.addEventListener('click', () => {
      if (selectedUrls.size === 0 || !addModalEl) return;
      if (addJobNameInput && !addJobNameInput.value.trim()) {
        const topic = (topicInput?.value || '').trim();
        addJobNameInput.value = topic ? `${topic.slice(0, 40)} Discovery` : `Discovery (${selectedUrls.size})`;
      }
      new window.bootstrap.Modal(addModalEl).show();
    });

    addConfirmBtn?.addEventListener('click', async () => {
      const projectId = addProjectSelect?.value;
      if (!projectId) {
        window.DS.toast(i18n.noProject || 'Select a project.', 'warning');
        return;
      }
      addConfirmBtn.disabled = true;
      try {
        const res = await window.DS.fetchJson('/Discovery/AddToProject', {
          method: 'POST',
          body: {
            projectId,
            jobName: addJobNameInput?.value || '',
            topic: topicInput?.value || '',
            urls: Array.from(selectedUrls)
          }
        });
        window.location.href = res.redirectUrl || `/ResearchJobs/Details/${res.jobId}`;
      } catch (err) {
        window.DS.toast(err.message || i18n.searchError || 'Failed to create job.', 'danger');
        addConfirmBtn.disabled = false;
      }
    });

    // ------------------ DRAG-DROP FILE UPLOAD ------------------
    const dropZone = document.getElementById('ds-upload-dropzone');
    const fileInput = document.getElementById('ds-upload-input');
    const fileListEl = document.getElementById('ds-upload-file-list');
    const uploadForm = document.getElementById('ds-upload-form');
    const uploadBtn = document.getElementById('ds-upload-submit');
    const progressWrap = document.getElementById('ds-upload-progress-wrap');
    const progressBar = document.getElementById('ds-upload-progress-bar');
    const progressLabel = document.getElementById('ds-upload-progress-label');
    const uploadProjectSelect = document.getElementById('ds-upload-project');
    const uploadNewNameInput = document.getElementById('ds-upload-new-project-name');
    const uploadNewTopicInput = document.getElementById('ds-upload-new-project-topic');

    let queuedFiles = [];

    function updateUploadTargetMode() {
      const isNew = uploadForm?.querySelector('input[name="uploadTargetMode"]:checked')?.value === 'new';
      document.getElementById('ds-upload-existing-wrap')?.classList.toggle('d-none', isNew);
      document.getElementById('ds-upload-new-wrap')?.classList.toggle('d-none', !isNew);
    }

    uploadForm?.querySelectorAll('input[name="uploadTargetMode"]').forEach(r => {
      r.addEventListener('change', updateUploadTargetMode);
    });
    updateUploadTargetMode();

    function renderFileList() {
      if (!fileListEl) return;
      fileListEl.innerHTML = '';
      queuedFiles.forEach((file, idx) => {
        const row = document.createElement('div');
        row.className = 'd-flex align-items-center justify-content-between gap-2 px-3 py-2 rounded-3 mb-2';
        row.style.background = 'var(--ds-surface-subtle)';
        row.style.border = '1px solid var(--ds-border)';
        row.innerHTML = `
          <div class="d-flex align-items-center gap-2 min-w-0">
            <i class="bi bi-file-earmark-arrow-up text-primary fs-5 flex-shrink-0"></i>
            <div class="min-w-0">
              <div class="small fw-semibold text-truncate">${escapeHtml(file.name)}</div>
              <div class="text-muted" style="font-size:0.72rem;">${formatBytes(file.size)}</div>
            </div>
          </div>
          <button type="button" class="ds-icon-btn text-danger flex-shrink-0" style="width:28px;height:28px;border-radius:8px;" data-remove-file="${idx}" title="${escapeHtml(i18n.removeFile || 'Remove')}">
            <i class="bi bi-x-lg small"></i>
          </button>`;
        row.querySelector('[data-remove-file]').addEventListener('click', () => {
          queuedFiles.splice(idx, 1);
          renderFileList();
        });
        fileListEl.appendChild(row);
      });
      if (uploadBtn) uploadBtn.disabled = queuedFiles.length === 0;
    }

    function addFiles(files) {
      Array.from(files || []).forEach(file => {
        const lower = file.name.toLowerCase();
        const dotIdx = lower.lastIndexOf('.');
        const ext = dotIdx >= 0 ? lower.slice(dotIdx) : '';
        if (!ALLOWED_EXTS.includes(ext)) {
          window.DS.toast(`${file.name}: ${i18n.invalidType || 'Unsupported file type.'}`, 'warning');
          return;
        }
        if (file.size > MAX_FILE_BYTES) {
          window.DS.toast(`${file.name}: ${i18n.tooLarge || 'Exceeds 100 MB limit.'}`, 'warning');
          return;
        }
        if (!queuedFiles.some(f => f.name === file.name && f.size === file.size)) {
          queuedFiles.push(file);
        }
      });
      renderFileList();
    }

    if (dropZone && fileInput) {
      dropZone.addEventListener('click', () => fileInput.click());
      fileInput.addEventListener('change', () => {
        addFiles(fileInput.files);
        fileInput.value = '';
      });
      ['dragenter', 'dragover'].forEach(evt => {
        dropZone.addEventListener(evt, e => {
          e.preventDefault();
          e.stopPropagation();
          dropZone.classList.add('border-primary');
          dropZone.style.background = 'var(--ds-gradient-soft)';
        });
      });
      ['dragleave', 'drop'].forEach(evt => {
        dropZone.addEventListener(evt, e => {
          e.preventDefault();
          e.stopPropagation();
          dropZone.classList.remove('border-primary');
          dropZone.style.background = 'var(--ds-surface-subtle)';
        });
      });
      dropZone.addEventListener('drop', e => {
        addFiles(e.dataTransfer?.files);
      });
    }

    if (uploadForm) {
      uploadForm.addEventListener('submit', e => {
        e.preventDefault();
        if (queuedFiles.length === 0) {
          window.DS.toast(i18n.noFiles || 'Please select a file.', 'warning');
          return;
        }

        const isNew = uploadForm.querySelector('input[name="uploadTargetMode"]:checked')?.value === 'new';
        if (isNew && !uploadNewNameInput?.value.trim()) {
          window.DS.toast(i18n.noProject || 'Enter a project name.', 'warning');
          uploadNewNameInput?.focus();
          return;
        }
        if (!isNew && !uploadProjectSelect?.value) {
          window.DS.toast(i18n.noProject || 'Select a project.', 'warning');
          uploadProjectSelect?.focus();
          return;
        }

        const fd = new FormData();
        fd.append('CreateNewProject', isNew ? 'true' : 'false');
        if (isNew) {
          fd.append('NewProjectName', uploadNewNameInput.value.trim());
          if (uploadNewTopicInput?.value.trim()) {
            fd.append('NewProjectTopic', uploadNewTopicInput.value.trim());
          }
        } else {
          fd.append('ProjectId', uploadProjectSelect.value);
        }
        queuedFiles.forEach(f => fd.append('Files', f, f.name));

        const xhr = new XMLHttpRequest();
        xhr.open('POST', '/Discovery/Upload', true);
        xhr.setRequestHeader('X-Requested-With', 'XMLHttpRequest');
        const token = window.DS.csrfToken();
        if (token) xhr.setRequestHeader('X-CSRF-TOKEN', token);

        progressWrap?.classList.remove('d-none');
        if (uploadBtn) uploadBtn.disabled = true;

        xhr.upload.addEventListener('progress', ev => {
          if (ev.lengthComputable) {
            const pct = Math.round((ev.loaded / ev.total) * 100);
            if (progressBar) progressBar.style.width = `${pct}%`;
            if (progressLabel) progressLabel.textContent = `${pct}%`;
          }
        });

        xhr.addEventListener('load', () => {
          let res = null;
          try { res = JSON.parse(xhr.responseText); } catch { }
          if (xhr.status >= 200 && xhr.status < 300 && res && res.ok) {
            window.location.href = res.redirectUrl || `/ResearchJobs/Details/${res.jobId}`;
          } else {
            progressWrap?.classList.add('d-none');
            if (uploadBtn) uploadBtn.disabled = false;
            window.DS.toast((res && res.message) || i18n.uploadError || 'Upload failed.', 'danger');
          }
        });

        xhr.addEventListener('error', () => {
          progressWrap?.classList.add('d-none');
          if (uploadBtn) uploadBtn.disabled = false;
          window.DS.toast(i18n.uploadError || 'Upload failed.', 'danger');
        });

        xhr.send(fd);
      });
    }
  }

  window.DSDiscovery = { init };
})();

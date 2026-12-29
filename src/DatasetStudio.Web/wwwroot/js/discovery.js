/* ==========================================================================
   Dataset Studio — 3-Mode Discovery, Smart Review Cards, Preview & Upload
   ========================================================================== */
(function () {
  'use strict';

  const ALLOWED_EXTS = ['.csv', '.json', '.jsonl', '.xlsx', '.pdf', '.parquet', '.zip'];
  const MAX_FILE_BYTES = 100 * 1024 * 1024;

  const RELEVANCE_META = {
    HighMatch: { cls: 'ds-badge-emerald', label: 'Yüksek Uyumlu' },
    PartialMatch: { cls: 'ds-badge-amber', label: 'Kısmen Uyumlu' },
    Irrelevant: { cls: 'ds-badge-slate', label: 'Alakasız' }
  };

  const MODALITY_LABELS = {
    Tabular: 'Tablo',
    Text: 'Metin',
    Image: 'Görüntü',
    Multimodal: 'Çok Modlu',
    Unknown: 'Bilinmiyor'
  };

  const STAGE_LABELS = {
    Discovered: 'Kaynak bulundu',
    DownloadStarted: 'İndirme başladı',
    DownloadCompleted: 'İndirme tamamlandı',
    Parsing: 'Veri ayrıştırılıyor',
    Parsed: 'Veri ayrıştırıldı',
    NoDataFound: 'Veri bulunamadı',
    Validating: 'Doğrulama yapılıyor',
    Completed: 'Tamamlandı',
    Failed: 'Başarısız'
  };

  function formatBytes(bytes) {
    if (bytes === null || bytes === undefined || bytes <= 0) return '—';
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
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
    if (p.includes('huggingface')) return 'ds-badge-amber';
    if (p.includes('kaggle')) return 'ds-badge-cyan';
    if (p.includes('github')) return 'ds-badge-slate';
    if (p.includes('uci')) return 'ds-badge-purple';
    if (p.includes('zenodo')) return 'ds-badge-blue';
    if (p.includes('tavily')) return 'ds-badge-blue';
    if (p.includes('firecrawl')) return 'ds-badge-purple';
    if (p.includes('gemini')) return 'ds-badge-cyan';
    return 'ds-badge-slate';
  }

  function init(config) {
    const i18n = config.i18n || {};

    // =========================================================================
    // TAB A: SMART READY DATASET DISCOVERY & REVIEW CARDS
    // =========================================================================
    const catalogForm = document.getElementById('ds-catalog-search-form');
    const catalogTopic = document.getElementById('ds-catalog-topic');
    const catalogCols = document.getElementById('ds-catalog-columns');
    const catalogProject = document.getElementById('ds-catalog-project');
    const catalogMax = document.getElementById('ds-catalog-max');
    const catalogBtn = document.getElementById('ds-catalog-search-btn');
    const catalogSkeleton = document.getElementById('ds-catalog-skeleton');
    const catalogEmpty = document.getElementById('ds-catalog-empty');
    const catalogNoResults = document.getElementById('ds-catalog-no-results');
    const catalogWrap = document.getElementById('ds-catalog-results-wrap');
    const catalogList = document.getElementById('ds-catalog-cards-list');
    const hideRejectedCb = document.getElementById('ds-hide-rejected');

    const previewModalEl = document.getElementById('ds-preview-modal');
    const previewTitleEl = document.getElementById('ds-preview-title');
    const previewMetaEl = document.getElementById('ds-preview-meta');
    const previewReadmeEl = document.getElementById('ds-preview-readme');
    const previewBodyEl = document.getElementById('ds-preview-body');
    const previewDownloadBtn = document.getElementById('ds-preview-download-full-btn');

    const filesModalEl = document.getElementById('ds-files-modal');
    const filesListEl = document.getElementById('ds-files-list');
    const filesSizeEl = document.getElementById('ds-files-selected-size');
    const filesConfirmBtn = document.getElementById('ds-files-confirm-btn');

    const largeModalEl = document.getElementById('ds-large-confirm-modal');
    const largeMsgEl = document.getElementById('ds-large-confirm-msg');
    const largeConfirmBtn = document.getElementById('ds-large-confirm-btn');

    let candidates = Array.isArray(config.initialCandidates) ? config.initialCandidates : [];
    let currentRelFilter = 'All';
    let activePreviewCandidateId = null;
    let activeFilesCandidate = null;
    let pendingDownloadPayload = null;

    function updateFilterCounts() {
      const visible = hideRejectedCb?.checked
        ? candidates.filter(c => c.reviewStatus !== 'Rejected')
        : candidates;
      const set = (id, n) => { const el = document.getElementById(id); if (el) el.textContent = String(n); };
      set('ds-cnt-all', visible.length);
      set('ds-cnt-high', visible.filter(c => c.relevance === 'HighMatch').length);
      set('ds-cnt-partial', visible.filter(c => c.relevance === 'PartialMatch').length);
      set('ds-cnt-irr', visible.filter(c => c.relevance === 'Irrelevant').length);
    }

    function renderCandidates() {
      if (!catalogList) return;
      updateFilterCounts();

      const hideRej = hideRejectedCb?.checked ?? true;
      const filtered = candidates.filter(c => {
        if (hideRej && c.reviewStatus === 'Rejected') return false;
        if (currentRelFilter !== 'All' && c.relevance !== currentRelFilter) return false;
        return true;
      });

      catalogList.innerHTML = '';
      if (candidates.length === 0) {
        catalogWrap?.classList.add('d-none');
        catalogNoResults?.classList.add('d-none');
        catalogEmpty?.classList.remove('d-none');
        return;
      }

      catalogEmpty?.classList.add('d-none');
      catalogWrap?.classList.remove('d-none');
      if (filtered.length === 0) {
        catalogNoResults?.classList.remove('d-none');
        return;
      }
      catalogNoResults?.classList.add('d-none');

      filtered.forEach(c => {
        const rel = RELEVANCE_META[c.relevance] || RELEVANCE_META.PartialMatch;
        const pct = Math.round((c.relevanceScore || 0) * 100);
        const modLabel = MODALITY_LABELS[c.modality] || c.modality || '—';
        const stageLabel = STAGE_LABELS[c.processingStage] || c.processingStage || 'Kaynak bulundu';
        const colList = Array.isArray(c.columns) ? c.columns : [];
        const tagList = Array.isArray(c.tags) ? c.tags : [];
        const fileList = Array.isArray(c.files) ? c.files : [];

        const colsHtml = colList.slice(0, 8)
          .map(col => `<span class="badge rounded-pill bg-body-secondary text-body-emphasis fw-normal border">${escapeHtml(col.name)}</span>`)
          .join(' ') + (colList.length > 8 ? ` <span class="small text-muted">+${colList.length - 8}</span>` : '');

        const tagsHtml = tagList.slice(0, 5)
          .map(tg => `<span class="small text-muted">#${escapeHtml(tg)}</span>`)
          .join(' ');

        const card = document.createElement('div');
        card.className = 'ds-card p-3 mb-3';
        if (c.reviewStatus === 'Rejected') card.style.opacity = '0.6';

        card.innerHTML = `
          <div class="d-flex flex-wrap justify-content-between align-items-start gap-2 mb-2">
            <div class="min-w-0 flex-grow-1">
              <div class="d-flex flex-wrap align-items-center gap-2 mb-1">
                <a href="${escapeHtml(c.datasetPageUrl)}" target="_blank" rel="noopener noreferrer" class="fw-bold fs-6 text-decoration-none">
                  ${escapeHtml(c.title)} <i class="bi bi-box-arrow-up-right small opacity-75"></i>
                </a>
                <span class="ds-badge ${providerBadgeClass(c.platform)}">${escapeHtml(c.platform)}</span>
                <span class="ds-badge ${rel.cls}">${escapeHtml(rel.label)} · %${pct}</span>
                <span class="ds-badge ds-badge-slate">${escapeHtml(modLabel)}</span>
                <span class="ds-badge ds-badge-blue">${escapeHtml(String(c.primaryFormat || 'UNKNOWN').toUpperCase())}</span>
                ${c.requiresAuth ? `<span class="ds-badge ds-badge-rose"><i class="bi bi-key me-1"></i>${escapeHtml(i18n.requiresAuthBadge || 'API Anahtarı Gerekli')}</span>` : ''}
              </div>
              ${c.relevanceReason ? `<div class="small text-primary fw-medium mb-1">${escapeHtml(c.relevanceReason)}</div>` : ''}
              ${c.description ? `<div class="small text-muted mb-2" style="display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden;">${escapeHtml(c.description)}</div>` : ''}
            </div>
            <div class="text-end flex-shrink-0">
              <span class="ds-badge ${c.processingStage === 'Completed' ? 'ds-badge-emerald' : c.processingStage === 'Failed' ? 'ds-badge-rose' : 'ds-badge-slate'}">${escapeHtml(stageLabel)}</span>
              ${c.importedRecordCount > 0 ? `<div class="small fw-semibold text-success mt-1">${escapeHtml(i18n.importedLabel || 'Alınan kayıt')}: ${Number(c.importedRecordCount).toLocaleString()}</div>` : ''}
            </div>
          </div>

          <div class="d-flex flex-wrap gap-3 small mb-2 py-2 px-3 rounded-3" style="background:var(--ds-surface-subtle);">
            <span><i class="bi bi-hdd me-1 text-muted"></i><strong>${formatBytes(c.totalSizeBytes)}</strong></span>
            <span><i class="bi bi-list-ol me-1 text-muted"></i><strong>${c.estimatedRowCount ? Number(c.estimatedRowCount).toLocaleString() : '—'}</strong> ${escapeHtml(i18n.rowsLabel || 'kayıt')}</span>
            <span><i class="bi bi-layout-three-columns me-1 text-muted"></i><strong>${c.columnCount || colList.length}</strong> ${escapeHtml(i18n.columnsCountLabel || 'kolon')}</span>
            <span><i class="bi bi-files me-1 text-muted"></i><strong>${fileList.length}</strong> dosya</span>
            ${c.license ? `<span><i class="bi bi-shield-check me-1 text-muted"></i>${escapeHtml(c.license)}</span>` : ''}
          </div>

          ${colsHtml ? `<div class="d-flex flex-wrap gap-1 mb-2">${colsHtml}</div>` : ''}
          ${tagsHtml ? `<div class="d-flex flex-wrap gap-2 mb-3">${tagsHtml}</div>` : ''}

          <div class="d-flex flex-wrap align-items-center gap-2 pt-2 border-top">
            <button type="button" class="ds-btn-soft py-1 px-3 small" data-act="preview">
              <i class="bi bi-eye"></i> <span>${escapeHtml(i18n.previewBtn || 'Önizleme (100 Kayıt)')}</span>
            </button>
            <button type="button" class="ds-btn-gradient py-1 px-3 small" data-act="download-full">
              <i class="bi bi-plus-circle"></i> <span>Projeye Veri Seti Ekle</span>
            </button>
            ${fileList.length > 0 ? `
              <button type="button" class="ds-btn-soft py-1 px-3 small" data-act="select-files">
                <i class="bi bi-ui-checks"></i> <span>${escapeHtml(i18n.downloadSelectedBtn || 'Seçili Dosyaları İndir')}</span>
              </button>` : ''}
            ${c.importedRecordCount > 0 && c.projectId ? `
              <a href="/Datasets/Details/${escapeHtml(c.projectId)}" class="ds-btn-soft py-1 px-3 small text-success text-decoration-none">
                <i class="bi bi-table"></i> <span>${escapeHtml(i18n.openDatasetBtn || 'Veri Setini İncele')}</span>
              </a>` : ''}
            <div class="ms-auto d-flex gap-2">
              <button type="button" class="ds-btn-soft py-1 px-2 small ${c.reviewStatus === 'Approved' ? 'text-success border-success' : ''}" data-act="approve" title="${escapeHtml(i18n.approveBtn || 'Dahil Et')}">
                <i class="bi bi-check-lg"></i>
              </button>
              <button type="button" class="ds-btn-soft py-1 px-2 small text-danger" data-act="reject" title="${escapeHtml(i18n.rejectBtn || 'Reddet')}">
                <i class="bi bi-x-lg"></i>
              </button>
            </div>
          </div>
          ${c.lastError ? `<div class="small text-danger mt-2"><i class="bi bi-exclamation-triangle me-1"></i>${escapeHtml(c.lastError)}</div>` : ''}
        `;

        card.querySelector('[data-act="preview"]')?.addEventListener('click', () => openPreview(c));
        card.querySelector('[data-act="download-full"]')?.addEventListener('click', (e) => triggerDownload({
          candidateId: c.id,
          projectId: catalogProject?.value || null,
          createNewProject: !(catalogProject?.value),
          downloadMode: 'FullDataset',
          confirmLargeDownload: false
        }, e.currentTarget));
        card.querySelector('[data-act="select-files"]')?.addEventListener('click', () => openFileSelector(c));
        card.querySelector('[data-act="approve"]')?.addEventListener('click', () => reviewCandidate(c.id, 'Approved'));
        card.querySelector('[data-act="reject"]')?.addEventListener('click', () => reviewCandidate(c.id, 'Rejected'));

        catalogList.appendChild(card);
      });
    }

    async function openPreview(c) {
      activePreviewCandidateId = c.id;
      if (previewTitleEl) previewTitleEl.textContent = c.title;
      if (previewMetaEl) previewMetaEl.textContent = `${c.platform} · ${c.estimatedRowCount ? Number(c.estimatedRowCount).toLocaleString() + ' kayıt' : 'Bilinmeyen kayıt sayısı'} · ${formatBytes(c.totalSizeBytes)}`;
      if (previewReadmeEl) {
        if (c.description) {
          previewReadmeEl.textContent = c.description;
          previewReadmeEl.classList.remove('d-none');
        } else {
          previewReadmeEl.classList.add('d-none');
        }
      }
      if (previewBodyEl) previewBodyEl.innerHTML = `<div class="text-center py-4 text-muted"><span class="spinner-border spinner-border-sm me-2"></span>${escapeHtml(i18n.previewLoading || 'Yükleniyor...')}</div>`;
      new window.bootstrap.Modal(previewModalEl).show();

      try {
        const res = await window.DS.fetchJson('/Discovery/PreviewCandidate', {
          method: 'POST',
          body: { candidateId: c.id, maxRows: 100 }
        });
        const pv = res.preview;
        if (!pv) return;

        if (pv.requiresAuth) {
          previewBodyEl.innerHTML = `<div class="alert alert-danger small">${escapeHtml(pv.message || 'API anahtarı gerekli.')} <a href="/Settings" class="fw-bold">Ayarlar</a></div>`;
          return;
        }
        if (!pv.rows || pv.rows.length === 0) {
          previewBodyEl.innerHTML = `<div class="text-muted small py-3">${escapeHtml(pv.message || 'Önizleme satırı bulunamadı.')}</div>`;
          return;
        }

        const cols = (pv.columns && pv.columns.length > 0)
          ? pv.columns
          : Object.keys(pv.rows[0]).map(k => ({ name: k, dataType: 'Text' }));

        const thead = `<tr><th class="text-muted">#</th>${cols.map(col => `<th class="text-nowrap">${escapeHtml(col.name)} <span class="text-muted fw-normal small">(${escapeHtml(col.dataType)})</span></th>`).join('')}</tr>`;
        const tbody = pv.rows.map((r, i) =>
          `<tr><td class="text-muted small">${i + 1}</td>${cols.map(col => `<td class="text-nowrap" style="max-width:220px;overflow:hidden;text-overflow:ellipsis;">${escapeHtml(r[col.name] ?? '')}</td>`).join('')}</tr>`
        ).join('');

        previewBodyEl.innerHTML = `
          <div class="small text-muted mb-2">Gösterilen örnek: <strong>${pv.previewRowCount}</strong> / Tahmini toplam: <strong>${pv.totalEstimatedRows ? Number(pv.totalEstimatedRows).toLocaleString() : '—'}</strong></div>
          <div class="table-responsive" style="max-height:420px;">
            <table class="table table-sm table-hover align-middle mb-0 small">
              <thead class="sticky-top bg-body">${thead}</thead>
              <tbody>${tbody}</tbody>
            </table>
          </div>`;
      } catch (err) {
        if (previewBodyEl) previewBodyEl.innerHTML = `<div class="alert alert-danger small">${escapeHtml(err.message || 'Önizleme hatası.')}</div>`;
      }
    }

    previewDownloadBtn?.addEventListener('click', () => {
      if (!activePreviewCandidateId) return;
      window.bootstrap.Modal.getInstance(previewModalEl)?.hide();
      triggerDownload({
        candidateId: activePreviewCandidateId,
        projectId: catalogProject?.value || null,
        createNewProject: !(catalogProject?.value),
        downloadMode: 'FullDataset',
        confirmLargeDownload: false
      });
    });

    function openFileSelector(c) {
      activeFilesCandidate = c;
      const files = Array.isArray(c.files) ? c.files : [];
      if (!filesListEl) return;

      const recalc = () => {
        let sum = 0;
        filesListEl.querySelectorAll('input[type="checkbox"]:checked').forEach(cb => {
          sum += Number(cb.dataset.size || 0);
        });
        if (filesSizeEl) filesSizeEl.textContent = formatBytes(sum);
        if (filesConfirmBtn) filesConfirmBtn.disabled = filesListEl.querySelectorAll('input[type="checkbox"]:checked').length === 0;
      };

      filesListEl.innerHTML = files.map((f, idx) => `
        <label class="d-flex align-items-center justify-content-between gap-2 p-2 px-3 rounded-3 mb-2 border" style="cursor:pointer;">
          <div class="d-flex align-items-center gap-2 min-w-0">
            <input class="form-check-input flex-shrink-0" type="checkbox" value="${escapeHtml(f.downloadUrl)}" data-size="${f.sizeBytes || 0}" checked id="ds-f-${idx}" />
            <div class="min-w-0">
              <div class="small fw-semibold text-truncate">${escapeHtml(f.path)}</div>
              <div class="d-flex gap-2 small text-muted">
                <span>${escapeHtml(String(f.format || '').toUpperCase())}</span>
                ${f.split ? `<span class="badge bg-primary-subtle text-primary">${escapeHtml(f.split)}</span>` : ''}
                ${f.estimatedRows ? `<span>${Number(f.estimatedRows).toLocaleString()} kayıt</span>` : ''}
              </div>
            </div>
          </div>
          <span class="small fw-semibold text-nowrap">${formatBytes(f.sizeBytes)}</span>
        </label>`).join('');

      filesListEl.querySelectorAll('input[type="checkbox"]').forEach(cb => cb.addEventListener('change', recalc));
      recalc();
      new window.bootstrap.Modal(filesModalEl).show();
    }

    filesConfirmBtn?.addEventListener('click', () => {
      if (!activeFilesCandidate || !filesListEl) return;
      const selected = Array.from(filesListEl.querySelectorAll('input[type="checkbox"]:checked')).map(cb => cb.value);
      if (selected.length === 0) return;
      window.bootstrap.Modal.getInstance(filesModalEl)?.hide();
      triggerDownload({
        candidateId: activeFilesCandidate.id,
        projectId: catalogProject?.value || null,
        createNewProject: !(catalogProject?.value),
        downloadMode: 'SelectedFiles',
        selectedFileUrls: selected,
        confirmLargeDownload: false
      });
    });

    async function triggerDownload(payload, sourceBtn) {
      try {
        const res = await window.DS.fetchJson('/Discovery/DownloadCandidate', {
          method: 'POST',
          body: payload
        });
        const r = res.result;
        if (!r) return;

        if (r.alreadyAdded) {
          window.DS.toast(r.message || 'Bu veri seti seçili projeye zaten eklenmiştir.', 'warning');
          if (sourceBtn) {
            sourceBtn.classList.remove('ds-btn-gradient');
            sourceBtn.classList.add('ds-btn-soft', 'text-success');
            sourceBtn.innerHTML = `<i class="bi bi-check2-circle"></i> <span>Zaten Eklendi</span>`;
          }
          return;
        }
        if (r.requiresProviderAuth) {
          window.DS.toast(r.message || 'API anahtarı gerekli. Ayarlar sayfasına gidin.', 'warning');
          return;
        }
        if (r.requiresLargeFileConfirmation) {
          pendingDownloadPayload = { ...payload, confirmLargeDownload: true };
          if (largeMsgEl) largeMsgEl.textContent = r.message || 'Büyük dosya indirmeyi onaylıyor musunuz?';
          new window.bootstrap.Modal(largeModalEl).show();
          return;
        }
        if (r.started) {
          window.DS.toast(r.message || 'İndirme görevi başlatıldı.', 'success');
          window.location.href = r.redirectUrl || `/ResearchJobs/Details/${r.jobId}`;
        }
      } catch (err) {
        window.DS.toast(err.message || 'İndirme başlatılamadı.', 'danger');
      }
    }

    largeConfirmBtn?.addEventListener('click', () => {
      if (!pendingDownloadPayload) return;
      const p = pendingDownloadPayload;
      pendingDownloadPayload = null;
      window.bootstrap.Modal.getInstance(largeModalEl)?.hide();
      triggerDownload(p);
    });

    async function reviewCandidate(candidateId, status) {
      try {
        const res = await window.DS.fetchJson('/Discovery/ReviewCandidate', {
          method: 'POST',
          body: { candidateId, status }
        });
        if (res.candidate) {
          const idx = candidates.findIndex(x => x.id === candidateId);
          if (idx >= 0) candidates[idx] = res.candidate;
          renderCandidates();
        }
      } catch (err) {
        window.DS.toast(err.message || 'Durum güncellenemedi.', 'danger');
      }
    }

    document.querySelectorAll('#ds-relevance-filters [data-rel-filter]').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('#ds-relevance-filters [data-rel-filter]').forEach(b => b.classList.remove('active'));
        btn.classList.add('active');
        currentRelFilter = btn.dataset.relFilter || 'All';
        renderCandidates();
      });
    });
    hideRejectedCb?.addEventListener('change', renderCandidates);

    if (catalogForm) {
      catalogForm.addEventListener('submit', async e => {
        e.preventDefault();
        const topic = (catalogTopic?.value || '').trim();
        if (!topic) {
          window.DS.toast(i18n.topicRequired || 'Lütfen bir konu girin.', 'warning');
          catalogTopic?.focus();
          return;
        }

        catalogEmpty?.classList.add('d-none');
        catalogNoResults?.classList.add('d-none');
        catalogWrap?.classList.add('d-none');
        catalogSkeleton?.classList.remove('d-none');
        if (catalogBtn) {
          catalogBtn.disabled = true;
          catalogBtn.dataset.origHtml = catalogBtn.innerHTML;
          catalogBtn.innerHTML = `<span class="spinner-border spinner-border-sm me-2"></span>${escapeHtml(i18n.catalogSearching || 'Aranıyor...')}`;
        }

        try {
          const data = await window.DS.fetchJson('/Discovery/SearchCatalog', {
            method: 'POST',
            body: {
              topic,
              requestedColumnsText: catalogCols?.value || '',
              projectId: catalogProject?.value || null,
              maxResults: Number(catalogMax?.value || 20)
            }
          });
          candidates = data.candidates || [];
          renderCandidates();
        } catch (err) {
          catalogEmpty?.classList.remove('d-none');
          window.DS.toast(err.message || i18n.searchError || 'Arama başarısız.', 'danger');
        } finally {
          catalogSkeleton?.classList.add('d-none');
          if (catalogBtn) {
            catalogBtn.disabled = false;
            if (catalogBtn.dataset.origHtml) catalogBtn.innerHTML = catalogBtn.dataset.origHtml;
          }
        }
      });
    }

    renderCandidates();

    // =========================================================================
    // TAB B: WEB DATA COLLECTION
    // =========================================================================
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
    const webCollectForm = document.getElementById('ds-web-collect-form');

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
                <span class="ds-badge ds-badge-slate">${escapeHtml(i18n.scoreLabel || 'Puan')}: ${pct}%</span>
              </div>
            </div>
            <div class="small text-muted mb-1">${escapeHtml(hit.snippet || '')}</div>
            <div class="d-flex flex-wrap align-items-center justify-content-between gap-2">
              <div class="small font-monospace text-truncate" style="color:var(--ds-blue);max-width:70%;">
                <a href="${escapeHtml(hit.url)}" target="_blank" rel="noopener noreferrer" onclick="event.stopPropagation();">
                  ${escapeHtml(hit.url)} <i class="bi bi-box-arrow-up-right ms-1" style="font-size:0.7rem;"></i>
                </a>
              </div>
              <button type="button" class="ds-btn-soft py-1 px-2 small flex-shrink-0" data-hit-add>
                <i class="bi bi-plus-circle"></i> <span>Projeye Ekle</span>
              </button>
            </div>
          </div>`;

        const addHitBtn = item.querySelector('[data-hit-add]');
        addHitBtn?.addEventListener('click', async ev => {
          ev.preventDefault();
          ev.stopPropagation();
          const targetProjId = contextSelect?.value;
          if (!targetProjId) {
            selectedUrls.clear();
            selectedUrls.add(hit.url);
            updateSelectionUi();
            if (addModalEl) new window.bootstrap.Modal(addModalEl).show();
            return;
          }
          addHitBtn.disabled = true;
          try {
            const res = await window.DS.fetchJson('/Discovery/AddToProject', {
              method: 'POST',
              body: {
                projectId: targetProjId,
                urls: [hit.url],
                topic: topicInput?.value || '',
                jobName: `Web: ${(hit.title || hit.url).slice(0, 60)}`
              }
            });
            if (res.alreadyAdded) {
              window.DS.toast(res.message || 'Bu veri seti bu projeye zaten eklenmiştir.', 'warning');
              addHitBtn.classList.add('text-success');
              addHitBtn.innerHTML = `<i class="bi bi-check2-circle"></i> <span>Zaten Eklendi</span>`;
            } else {
              window.DS.toast(res.message || 'Projeye eklendi.', 'success');
              addHitBtn.classList.add('text-success');
              addHitBtn.innerHTML = `<i class="bi bi-check2-circle"></i> <span>Eklendi</span>`;
            }
          } catch (err) {
            window.DS.toast(err.message || 'Projeye eklenemedi.', 'danger');
            addHitBtn.disabled = false;
          }
        });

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

    searchForm?.addEventListener('submit', async e => {
      e.preventDefault();
      const topic = (topicInput?.value || '').trim();
      if (!topic) {
        window.DS.toast(i18n.topicRequired || 'Lütfen bir konu girin.', 'warning');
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
        searchBtn.innerHTML = `<span class="spinner-border spinner-border-sm me-2"></span>${escapeHtml(i18n.searching || 'Aranıyor...')}`;
      }

      try {
        const data = await window.DS.fetchJson('/Discovery/Search', {
          method: 'POST',
          body: { topic, projectId: contextSelect?.value || null, maxResults: Number(maxInput?.value || 15) }
        });
        renderHits(data.hits || [], data.providersUsed || [], data.warnings || []);
      } catch (err) {
        emptyState?.classList.remove('d-none');
        window.DS.toast(err.message || i18n.searchError || 'Arama başarısız.', 'danger');
      } finally {
        skeleton?.classList.add('d-none');
        if (searchBtn) {
          searchBtn.disabled = false;
          if (searchBtn.dataset.origHtml) searchBtn.innerHTML = searchBtn.dataset.origHtml;
        }
      }
    });

    webCollectForm?.addEventListener('submit', async e => {
      e.preventDefault();
      const btn = document.getElementById('ds-web-collect-btn');
      if (btn) btn.disabled = true;
      try {
        const res = await window.DS.fetchJson('/Discovery/StartWebCollection', {
          method: 'POST',
          body: {
            topic: topicInput?.value || '',
            urlsText: document.getElementById('ds-web-urls')?.value || '',
            requestedColumnsText: document.getElementById('ds-web-columns')?.value || '',
            projectId: contextSelect?.value || null,
            createNewProject: !(contextSelect?.value),
            maxDepth: Number(document.getElementById('ds-web-depth')?.value || 0),
            useAiExtraction: document.getElementById('ds-web-ai')?.checked ?? true
          }
        });
        window.location.href = res.redirectUrl || `/ResearchJobs/Details/${res.jobId}`;
      } catch (err) {
        window.DS.toast(err.message || 'Web toplama başlatılamadı.', 'danger');
        if (btn) btn.disabled = false;
      }
    });

    selectAllBtn?.addEventListener('click', () => {
      resultsList?.querySelectorAll('input[type="checkbox"]').forEach(cb => { cb.checked = true; selectedUrls.add(cb.value); });
      updateSelectionUi();
    });
    clearSelBtn?.addEventListener('click', () => {
      resultsList?.querySelectorAll('input[type="checkbox"]').forEach(cb => { cb.checked = false; });
      selectedUrls.clear();
      updateSelectionUi();
    });
    startNewBtn?.addEventListener('click', () => {
      if (selectedUrls.size === 0) return;
      const topic = (topicInput?.value || '').trim();
      const joined = Array.from(selectedUrls).join('\n');
      window.location.href = `/ResearchJobs/New?topic=${encodeURIComponent(topic)}&urls=${encodeURIComponent(joined)}`;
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
          body: { projectId, jobName: addJobNameInput?.value || '', topic: topicInput?.value || '', urls: Array.from(selectedUrls) }
        });
        if (res.alreadyAdded) {
          window.bootstrap.Modal.getInstance(addModalEl)?.hide();
          window.DS.toast(res.message || 'Seçilen veri seti bu projeye zaten eklenmiştir.', 'warning');
          addConfirmBtn.disabled = false;
          return;
        }
        window.location.href = res.redirectUrl || `/ResearchJobs/Details/${res.jobId}`;
      } catch (err) {
        window.DS.toast(err.message || i18n.searchError || 'Failed to create job.', 'danger');
        addConfirmBtn.disabled = false;
      }
    });

    // =========================================================================
    // TAB C: USER FILE UPLOAD
    // =========================================================================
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
    uploadForm?.querySelectorAll('input[name="uploadTargetMode"]').forEach(r => r.addEventListener('change', updateUploadTargetMode));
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
      fileInput.addEventListener('change', () => { addFiles(fileInput.files); fileInput.value = ''; });
      ['dragenter', 'dragover'].forEach(evt => {
        dropZone.addEventListener(evt, e => {
          e.preventDefault(); e.stopPropagation();
          dropZone.classList.add('border-primary');
          dropZone.style.background = 'var(--ds-gradient-soft)';
        });
      });
      ['dragleave', 'drop'].forEach(evt => {
        dropZone.addEventListener(evt, e => {
          e.preventDefault(); e.stopPropagation();
          dropZone.classList.remove('border-primary');
          dropZone.style.background = 'var(--ds-surface-subtle)';
        });
      });
      dropZone.addEventListener('drop', e => addFiles(e.dataTransfer?.files));
    }

    uploadForm?.addEventListener('submit', e => {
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
        if (uploadNewTopicInput?.value.trim()) fd.append('NewProjectTopic', uploadNewTopicInput.value.trim());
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
        if (xhr.status >= 200 && xhr.status < 300 && res?.ok) {
          window.location.href = res.redirectUrl || `/ResearchJobs/Details/${res.jobId}`;
        } else {
          window.DS.toast(res?.message || i18n.uploadError || 'Upload failed.', 'danger');
          if (uploadBtn) uploadBtn.disabled = false;
        }
      });

      xhr.addEventListener('error', () => {
        window.DS.toast(i18n.uploadError || 'Upload failed.', 'danger');
        if (uploadBtn) uploadBtn.disabled = false;
      });

      xhr.send(fd);
    });
  }

  window.DSDiscovery = { init };
})();

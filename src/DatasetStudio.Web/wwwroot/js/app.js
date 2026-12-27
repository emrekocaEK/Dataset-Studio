/* ==========================================================================
   Dataset Studio — Global Client Utilities (window.DS)
   ========================================================================== */
(function () {
  'use strict';

  const THEME_KEY = 'ds-theme';

  function getTheme() {
    return document.documentElement.getAttribute('data-theme') || 'light';
  }

  function applyTheme(theme) {
    const normalized = theme === 'dark' ? 'dark' : 'light';
    document.documentElement.setAttribute('data-theme', normalized);
    try {
      localStorage.setItem(THEME_KEY, normalized);
    } catch { }
    updateThemeIcons(normalized);
    window.dispatchEvent(new CustomEvent('ds:themechange', { detail: { theme: normalized } }));
  }

  function updateThemeIcons(theme) {
    document.querySelectorAll('[data-ds-theme-toggle] i').forEach(icon => {
      icon.className = theme === 'dark' ? 'bi bi-sun-fill' : 'bi bi-moon-stars-fill';
    });
  }

  function toggleTheme() {
    applyTheme(getTheme() === 'dark' ? 'light' : 'dark');
  }

  function csrfToken() {
    const meta = document.querySelector('meta[name="csrf-token"]');
    if (meta && meta.content) return meta.content;
    const input = document.querySelector('input[name="__RequestVerificationToken"]');
    return input ? input.value : '';
  }

  async function fetchJson(url, opts = {}) {
    const headers = Object.assign({
      'Accept': 'application/json',
      'X-Requested-With': 'XMLHttpRequest'
    }, opts.headers || {});

    const token = csrfToken();
    if (token && !headers['X-CSRF-TOKEN']) {
      headers['X-CSRF-TOKEN'] = token;
    }

    let body = opts.body;
    if (body && typeof body === 'object' && !(body instanceof FormData)) {
      headers['Content-Type'] = headers['Content-Type'] || 'application/json';
      body = JSON.stringify(body);
    }

    const response = await fetch(url, Object.assign({}, opts, { headers, body }));
    const contentType = response.headers.get('content-type') || '';
    const data = contentType.includes('application/json') ? await response.json() : await response.text();

    if (!response.ok) {
      const err = new Error(
        (data && typeof data === 'object' && (data.message || data.error)) ||
        `HTTP ${response.status}`
      );
      err.status = response.status;
      err.data = data;
      throw err;
    }

    return data;
  }

  function getToastContainer() {
    let container = document.getElementById('ds-toast-container');
    if (!container) {
      container = document.createElement('div');
      container.id = 'ds-toast-container';
      container.className = 'toast-container position-fixed bottom-0 end-0 p-3';
      container.style.zIndex = '1090';
      document.body.appendChild(container);
    }
    return container;
  }

  function toast(message, type = 'info') {
    if (!message) return;
    const normalized = type === 'error' ? 'danger' : type;
    const iconMap = {
      success: 'bi-check-circle-fill text-success',
      danger: 'bi-exclamation-triangle-fill text-danger',
      warning: 'bi-exclamation-circle-fill text-warning',
      info: 'bi-info-circle-fill text-primary'
    };

    const el = document.createElement('div');
    el.className = 'toast ds-glass border-0 shadow-lg mb-2';
    el.setAttribute('role', 'alert');
    el.setAttribute('aria-live', 'assertive');
    el.setAttribute('aria-atomic', 'true');
    el.style.minWidth = '290px';

    const inner = document.createElement('div');
    inner.className = 'd-flex align-items-center p-3 gap-2';

    const icon = document.createElement('i');
    icon.className = `bi ${iconMap[normalized] || iconMap.info} fs-5 flex-shrink-0`;

    const text = document.createElement('div');
    text.className = 'small fw-medium flex-grow-1';
    text.style.color = 'var(--ds-text)';
    text.textContent = message;

    const closeBtn = document.createElement('button');
    closeBtn.type = 'button';
    closeBtn.className = 'btn-close ms-2 flex-shrink-0';
    closeBtn.setAttribute('data-bs-dismiss', 'toast');
    closeBtn.setAttribute('aria-label', 'Close');

    inner.appendChild(icon);
    inner.appendChild(text);
    inner.appendChild(closeBtn);
    el.appendChild(inner);

    getToastContainer().appendChild(el);

    if (window.bootstrap && window.bootstrap.Toast) {
      const instance = new window.bootstrap.Toast(el, { delay: 4500 });
      el.addEventListener('hidden.bs.toast', () => el.remove());
      instance.show();
    } else {
      setTimeout(() => el.remove(), 4500);
    }
  }

  function confirmDialog(title, body, options = {}) {
    return new Promise(resolve => {
      const modalId = 'ds-confirm-modal';
      let modalEl = document.getElementById(modalId);
      if (!modalEl) {
        modalEl = document.createElement('div');
        modalEl.id = modalId;
        modalEl.className = 'modal fade';
        modalEl.tabIndex = -1;
        modalEl.innerHTML = `
          <div class="modal-dialog modal-dialog-centered">
            <div class="modal-content" style="border-radius: 20px;">
              <div class="modal-header border-0 pb-1">
                <h5 class="modal-title fw-bold" data-ds-confirm-title></h5>
                <button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button>
              </div>
              <div class="modal-body pt-2 text-muted" data-ds-confirm-body></div>
              <div class="modal-footer border-0 pt-1">
                <button type="button" class="ds-btn-soft" data-bs-dismiss="modal" data-ds-confirm-cancel></button>
                <button type="button" class="ds-btn-gradient" data-ds-confirm-ok></button>
              </div>
            </div>
          </div>`;
        document.body.appendChild(modalEl);
      }

      modalEl.querySelector('[data-ds-confirm-title]').textContent = title || 'Confirm';
      modalEl.querySelector('[data-ds-confirm-body]').textContent = body || '';
      modalEl.querySelector('[data-ds-confirm-cancel]').textContent = options.cancelText || 'Cancel';
      const okBtn = modalEl.querySelector('[data-ds-confirm-ok]');
      okBtn.textContent = options.confirmText || 'Confirm';
      if (options.danger) {
        okBtn.className = 'btn btn-danger rounded-3 fw-semibold px-3';
      } else {
        okBtn.className = 'ds-btn-gradient';
      }

      const bsModal = new window.bootstrap.Modal(modalEl);
      let settled = false;

      const onOk = () => {
        if (!settled) {
          settled = true;
          bsModal.hide();
          resolve(true);
        }
      };

      const onHidden = () => {
        okBtn.removeEventListener('click', onOk);
        modalEl.removeEventListener('hidden.bs.modal', onHidden);
        if (!settled) {
          settled = true;
          resolve(false);
        }
      };

      okBtn.addEventListener('click', onOk, { once: true });
      modalEl.addEventListener('hidden.bs.modal', onHidden, { once: true });
      bsModal.show();
    });
  }

  function initLoadingForms() {
    document.querySelectorAll('form[data-loading]').forEach(form => {
      if (form.dataset.dsLoadingBound) return;
      form.dataset.dsLoadingBound = 'true';

      form.addEventListener('submit', () => {
        if (typeof form.checkValidity === 'function' && !form.checkValidity()) {
          return;
        }
        const btn = form.querySelector('button[type="submit"], input[type="submit"]');
        if (!btn || btn.disabled) return;
        btn.disabled = true;
        if (btn.tagName === 'BUTTON') {
          const spinner = document.createElement('span');
          spinner.className = 'spinner-border spinner-border-sm me-2';
          spinner.setAttribute('role', 'status');
          spinner.setAttribute('aria-hidden', 'true');
          btn.prepend(spinner);
        }
      });
    });
  }

  function initFlashToasts() {
    const el = document.getElementById('ds-flash-data');
    if (!el) return;
    if (el.dataset.success) toast(el.dataset.success, 'success');
    if (el.dataset.error) toast(el.dataset.error, 'danger');
    if (el.dataset.warning) toast(el.dataset.warning, 'warning');
    if (el.dataset.info) toast(el.dataset.info, 'info');
  }

  window.DS = {
    toast,
    csrfToken,
    fetchJson,
    confirm: confirmDialog,
    getTheme,
    applyTheme,
    toggleTheme,
    initLoadingForms
  };

  document.addEventListener('DOMContentLoaded', () => {
    updateThemeIcons(getTheme());
    document.querySelectorAll('[data-ds-theme-toggle]').forEach(btn => {
      btn.addEventListener('click', toggleTheme);
    });
    initLoadingForms();
    initFlashToasts();
  });
})();

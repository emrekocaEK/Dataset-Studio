/* ==========================================================================
   Dataset Studio — Theme-Aware Chart.js Builders
   ========================================================================== */
(function () {
  'use strict';

  const registry = {};

  function getPalette() {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    return {
      isDark,
      text: isDark ? '#94a3b8' : '#64748b',
      grid: isDark ? 'rgba(148, 163, 184, 0.12)' : 'rgba(15, 23, 42, 0.06)',
      tooltipBg: isDark ? '#0f172a' : '#ffffff',
      tooltipText: isDark ? '#f1f5f9' : '#0f172a',
      tooltipBorder: isDark ? 'rgba(148, 163, 184, 0.25)' : 'rgba(15, 23, 42, 0.10)',
      colors: ['#3b82f6', '#06b6d4', '#8b5cf6', '#10b981', '#f59e0b', '#ec4899', '#64748b']
    };
  }

  function makeGradient(ctx, colorTop, colorBottom) {
    const gradient = ctx.createLinearGradient(0, 0, 0, 260);
    gradient.addColorStop(0, colorTop);
    gradient.addColorStop(1, colorBottom);
    return gradient;
  }

  function destroyIfExists(id) {
    if (registry[id]) {
      registry[id].destroy();
      delete registry[id];
    }
  }

  function initActivityChart(canvasId, recordsByDay, jobsByDay, labels = {}) {
    const canvas = document.getElementById(canvasId);
    if (!canvas || !window.Chart) return null;

    destroyIfExists(canvasId);
    const ctx = canvas.getContext('2d');
    const palette = getPalette();

    const dates = (recordsByDay || []).map(x => x.date || x.Date);
    const recValues = (recordsByDay || []).map(x => x.count ?? x.Count ?? 0);
    const jobValues = (jobsByDay || []).map(x => x.count ?? x.Count ?? 0);

    const chart = new window.Chart(ctx, {
      type: 'line',
      data: {
        labels: dates,
        datasets: [
          {
            label: labels.records || 'Records',
            data: recValues,
            borderColor: '#3b82f6',
            backgroundColor: makeGradient(ctx, 'rgba(59, 130, 246, 0.28)', 'rgba(59, 130, 246, 0.01)'),
            borderWidth: 2.5,
            fill: true,
            tension: 0.4,
            pointRadius: 2.5,
            pointHoverRadius: 6,
            pointBackgroundColor: '#3b82f6'
          },
          {
            label: labels.jobs || 'Jobs',
            data: jobValues,
            borderColor: '#8b5cf6',
            backgroundColor: makeGradient(ctx, 'rgba(139, 92, 246, 0.22)', 'rgba(139, 92, 246, 0.01)'),
            borderWidth: 2.5,
            fill: true,
            tension: 0.4,
            pointRadius: 2.5,
            pointHoverRadius: 6,
            pointBackgroundColor: '#8b5cf6'
          }
        ]
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        interaction: { mode: 'index', intersect: false },
        plugins: {
          legend: {
            position: 'top',
            align: 'end',
            labels: {
              color: palette.text,
              usePointStyle: true,
              pointStyle: 'circle',
              boxWidth: 8,
              font: { family: "'Inter Variable', sans-serif", weight: '600', size: 12 }
            }
          },
          tooltip: {
            backgroundColor: palette.tooltipBg,
            titleColor: palette.tooltipText,
            bodyColor: palette.tooltipText,
            borderColor: palette.tooltipBorder,
            borderWidth: 1,
            padding: 12,
            cornerRadius: 12
          }
        },
        scales: {
          x: {
            grid: { display: false },
            ticks: {
              color: palette.text,
              maxRotation: 0,
              autoSkip: true,
              maxTicksLimit: 7,
              font: { size: 11 }
            }
          },
          y: {
            beginAtZero: true,
            grid: { color: palette.grid },
            border: { display: false },
            ticks: {
              color: palette.text,
              precision: 0,
              font: { size: 11 }
            }
          }
        }
      }
    });

    registry[canvasId] = chart;
    return chart;
  }

  function initSourcesChart(canvasId, dataMap, emptyLabel = 'No data') {
    const canvas = document.getElementById(canvasId);
    if (!canvas || !window.Chart) return null;

    destroyIfExists(canvasId);
    const ctx = canvas.getContext('2d');
    const palette = getPalette();

    const entries = Object.entries(dataMap || {}).filter(([, v]) => v > 0);
    const hasData = entries.length > 0;
    const labels = hasData ? entries.map(([k]) => k) : [emptyLabel];
    const values = hasData ? entries.map(([, v]) => v) : [1];
    const colors = hasData
      ? entries.map((_, i) => palette.colors[i % palette.colors.length])
      : [palette.isDark ? '#1e293b' : '#e2e8f0'];

    const chart = new window.Chart(ctx, {
      type: 'doughnut',
      data: {
        labels,
        datasets: [{
          data: values,
          backgroundColor: colors,
          borderColor: palette.isDark ? '#111827' : '#ffffff',
          borderWidth: 3,
          hoverOffset: hasData ? 6 : 0
        }]
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        cutout: '68%',
        plugins: {
          legend: {
            position: 'bottom',
            labels: {
              color: palette.text,
              usePointStyle: true,
              pointStyle: 'circle',
              padding: 14,
              font: { family: "'Inter Variable', sans-serif", size: 12, weight: '500' }
            }
          },
          tooltip: {
            enabled: hasData,
            backgroundColor: palette.tooltipBg,
            titleColor: palette.tooltipText,
            bodyColor: palette.tooltipText,
            borderColor: palette.tooltipBorder,
            borderWidth: 1,
            padding: 10,
            cornerRadius: 12
          }
        }
      }
    });

    registry[canvasId] = chart;
    return chart;
  }

  window.addEventListener('ds:themechange', () => {
    const palette = getPalette();
    Object.values(registry).forEach(chart => {
      if (chart.options.plugins?.legend?.labels) {
        chart.options.plugins.legend.labels.color = palette.text;
      }
      if (chart.options.plugins?.tooltip) {
        chart.options.plugins.tooltip.backgroundColor = palette.tooltipBg;
        chart.options.plugins.tooltip.titleColor = palette.tooltipText;
        chart.options.plugins.tooltip.bodyColor = palette.tooltipText;
        chart.options.plugins.tooltip.borderColor = palette.tooltipBorder;
      }
      if (chart.options.scales?.x?.ticks) chart.options.scales.x.ticks.color = palette.text;
      if (chart.options.scales?.y?.ticks) chart.options.scales.y.ticks.color = palette.text;
      if (chart.options.scales?.y?.grid) chart.options.scales.y.grid.color = palette.grid;
      if (chart.config.type === 'doughnut' && chart.data.datasets[0]) {
        chart.data.datasets[0].borderColor = palette.isDark ? '#111827' : '#ffffff';
      }
      chart.update();
    });
  });

  window.DSCharts = {
    initActivityChart,
    initSourcesChart
  };
})();

/* ==========================================================================
   Dataset Studio — Quality Report Score Gauge & Column Completeness Chart
   ========================================================================== */
(function () {
  'use strict';

  // Animate SVG Score Ring Gauge
  const arc = document.getElementById('qualityGaugeArc');
  if (arc && arc.dataset.targetOffset) {
    requestAnimationFrame(() => {
      setTimeout(() => {
        arc.style.strokeDashoffset = arc.dataset.targetOffset;
      }, 60);
    });
  }

  // Render Column Completeness Bar Chart
  const dataEl = document.getElementById('qualityChartData');
  const canvas = document.getElementById('columnCompletenessChart');
  if (!dataEl || !canvas || !window.Chart) return;

  const payload = JSON.parse(dataEl.textContent || '{}');
  const labels = payload.labels || [];
  const values = payload.values || [];
  let chartInstance = null;

  function palette() {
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

  function barColors() {
    return values.map(v => {
      if (v >= 90) return 'rgba(16, 185, 129, 0.85)';
      if (v >= 70) return 'rgba(245, 158, 11, 0.85)';
      return 'rgba(239, 68, 68, 0.85)';
    });
  }

  function buildChart() {
    if (chartInstance) chartInstance.destroy();
    const p = palette();
    const ctx = canvas.getContext('2d');

    chartInstance = new window.Chart(ctx, {
      type: 'bar',
      data: {
        labels,
        datasets: [{
          label: payload.datasetLabel || 'Completeness %',
          data: values,
          backgroundColor: barColors(),
          borderRadius: 8,
          borderSkipped: false,
          maxBarThickness: 48
        }]
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        plugins: {
          legend: { display: false },
          tooltip: {
            backgroundColor: p.tooltipBg,
            titleColor: p.tooltipText,
            bodyColor: p.tooltipText,
            borderColor: p.tooltipBorder,
            borderWidth: 1,
            padding: 10,
            cornerRadius: 10,
            callbacks: {
              label: ctx => `${ctx.dataset.label}: ${ctx.parsed.y}%`
            }
          }
        },
        scales: {
          x: {
            grid: { display: false },
            ticks: {
              color: p.text,
              font: { size: 11, weight: '500' }
            }
          },
          y: {
            beginAtZero: true,
            max: 100,
            grid: { color: p.grid },
            border: { display: false },
            ticks: {
              color: p.text,
              callback: v => `${v}%`,
              font: { size: 11 }
            }
          }
        }
      }
    });
  }

  buildChart();
  window.addEventListener('ds:themechange', buildChart);
})();

window.__ModuleLoader__.load({
  id: '@common/quota',
  factory: require => {
    const React = require('react')
    const {
      Button, Input, Tag,
      IconRefreshOutlineRegular, IconChevronDownOutlineRegular, IconChevronUpOutlineRegular,
      IconChevronsUpDownOutlineRegular,
    } = require('@deepseek-ai/dsh-client-ui-primitives')
    const { createElement: h, useCallback, useEffect, useId, useMemo, useRef, useState } = React

    let api
    const PREF_KEY = 'heron-ai.quota.prefs.v1'
    const REFRESH_PROVIDER = 'heron-ai:quota-provider-refresh'
    const refreshAgentQuota = id => window.dispatchEvent(new CustomEvent(REFRESH_PROVIDER, { detail: id }))

    const CSS = `
.heron-quota-trigger{
  display:flex;align-items:center;gap:var(--dsh-sidebar-label-gap,8px);width:100%;height:42px;
  margin:4px 0;
  padding:0 calc(var(--dsh-sidebar-row-padding,12px) - var(--dsh-sidebar-paint-inset,0px));
  border:0;border-inline:var(--dsh-sidebar-paint-inset,0px) solid transparent;
  background:transparent;background-clip:padding-box;
  border-radius:var(--dsw-radius-md,8px);color:var(--dsw-alias-label-primary);
  font-family:inherit;font-size:14px;line-height:22px;font-weight:400;cursor:pointer;text-align:left;
  transition:background .12s ease,color .12s ease;box-sizing:border-box;
}
.heron-quota-trigger:hover,.heron-quota-trigger[aria-expanded="true"]{
  background-color:var(--dsw-alias-interactive-bg-hover,rgba(127,127,127,.12));
  color:var(--dsw-alias-label-primary);
}
.heron-quota-trigger.is-rail{
  justify-content:center;width:36px;height:36px;padding:0;gap:0;margin:8px auto 10px;
  border-inline:0;background-clip:border-box;position:relative;
}
.heron-quota-trigger-label{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.heron-quota-trigger-pill{
  font-size:11px;line-height:16px;padding:1px 6px;border-radius:999px;
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.14));
  color:var(--dsw-alias-label-secondary);font-variant-numeric:tabular-nums;
  max-width:110px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;
}
.heron-quota-trigger-pill.is-warn{
  background:rgba(239,68,68,.16);color:#ef4444;
}
.heron-quota-rail-dot{
  position:absolute;top:6px;right:6px;width:6px;height:6px;border-radius:50%;background:#ef4444;
}

.heron-quota-popover{
  position:fixed;z-index:60;width:392px;max-width:calc(100vw - 24px);max-height:min(580px,calc(100vh - 32px));
  display:flex;flex-direction:column;overflow:hidden;box-sizing:border-box;
  border-radius:14px;border:1px solid var(--dsw-alias-border-l3,rgba(127,127,127,.26));
  background:var(--dsw-alias-bg-layer-2,Canvas);color:var(--dsw-alias-label-primary,CanvasText);
  box-shadow:0 16px 44px rgba(0,0,0,.32),0 2px 10px rgba(0,0,0,.16);
  font:inherit;font-size:13px;
}
.heron-quota-popover *{box-sizing:border-box}
.heron-quota-header{
  display:flex;align-items:center;justify-content:space-between;gap:8px;
  padding:13px 14px 10px;
}
.heron-quota-title-group{display:flex;align-items:center;gap:6px;min-width:0}
.heron-quota-title{font-size:14px;font-weight:600;color:var(--dsw-alias-label-primary);white-space:nowrap}
.heron-quota-subtitle{font-size:12px;color:var(--dsw-alias-label-secondary);white-space:nowrap}
.heron-quota-icon-btn{
  display:inline-flex;align-items:center;justify-content:center;gap:4px;
  height:26px;padding:0 6px;border:0;border-radius:6px;background:transparent;
  color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;cursor:pointer;
}
.heron-quota-icon-btn:hover:not(:disabled){
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.14));
  color:var(--dsw-alias-label-primary);
}
.heron-quota-icon-btn:disabled{opacity:.45;cursor:default}
.heron-quota-spin{animation:heron-quota-rotate .9s linear infinite}
@keyframes heron-quota-rotate{to{transform:rotate(360deg)}}

.heron-quota-seg-wrap{padding:0 14px 10px}
.heron-quota-seg{
  display:grid;grid-template-columns:1fr 1fr;gap:3px;padding:3px;border-radius:9px;
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.12));
  border:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.16));
}
.heron-quota-seg button{
  height:26px;border:0;border-radius:6px;background:transparent;
  color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;font-weight:500;cursor:pointer;
  transition:background .12s ease,color .12s ease;
}
.heron-quota-seg button[aria-pressed="true"]{
  background:var(--dsw-alias-bg-layer-2,rgba(255,255,255,.1));
  color:var(--dsw-alias-label-primary);
  box-shadow:0 1px 2px rgba(0,0,0,.18);
}

.heron-quota-body{
  flex:1;overflow-y:auto;border-top:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.16));
}
.heron-quota-empty{
  padding:22px 16px;text-align:center;color:var(--dsw-alias-label-secondary);font-size:12.5px;line-height:1.6;
}
.heron-quota-row{
  box-sizing:border-box;
  display:flex;align-items:center;gap:10px;width:100%;padding:12px 14px;
  border:0;border-bottom:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.12));
  background:transparent;color:inherit;font:inherit;text-align:left;cursor:pointer;
  transition:background .12s ease;
}
.heron-quota-row:last-child{border-bottom:0}
button.heron-quota-row:hover{background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.1))}
.heron-quota-row:not(button){cursor:default}
.heron-quota-row-main{flex:1;min-width:0;display:flex;flex-direction:column;gap:7px}
.heron-quota-row-top{display:flex;align-items:center;gap:8px;min-width:0}
.heron-quota-logo{
  width:20px;height:20px;flex:none;display:inline-flex;align-items:center;justify-content:center;
  border-radius:5px;color:var(--dsw-alias-label-primary);
}
.heron-quota-name{font-size:13.5px;font-weight:600;color:var(--dsw-alias-label-primary);white-space:nowrap}
.heron-quota-plan{
  font-size:11.5px;color:var(--dsw-alias-label-secondary);
  white-space:nowrap;overflow:hidden;text-overflow:ellipsis;
}
.heron-quota-badge{
  font-size:10.5px;line-height:16px;padding:0 6px;border-radius:999px;
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.16));
  color:var(--dsw-alias-label-secondary);flex:none;
}
.heron-quota-reset{
  margin-left:auto;font-size:11.5px;color:var(--dsw-alias-label-secondary);
  white-space:nowrap;flex:none;font-variant-numeric:tabular-nums;
}
.heron-quota-chevron{color:var(--dsw-alias-label-tertiary,var(--dsw-alias-label-secondary));flex:none;opacity:.75}

.heron-quota-metrics{
  display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:6px 12px;padding-left:28px;
}
.heron-quota-metrics.is-single{grid-template-columns:1fr}
.heron-quota-metric{display:flex;align-items:center;gap:7px;min-width:0}
.heron-quota-metric-label{
  font-size:12px;color:var(--dsw-alias-label-secondary);white-space:nowrap;
  overflow:hidden;text-overflow:ellipsis;flex:0 1 auto;
}
.heron-quota-bar-track{
  flex:1;min-width:34px;height:6px;border-radius:999px;overflow:hidden;
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.2));
}
.heron-quota-bar-fill{height:100%;border-radius:999px;transition:width .2s ease}
.heron-quota-metric-val{
  font-size:12px;font-weight:600;color:var(--dsw-alias-label-primary);
  font-variant-numeric:tabular-nums;white-space:nowrap;flex:none;
}
.heron-quota-window { display:flex; flex-direction:column; gap:5px }
.heron-quota-window-heading,.heron-quota-group-heading,.heron-quota-credit-row {
  display:flex; justify-content:space-between; align-items:center; gap:8px;
}
.heron-quota-window-label { display:flex; flex-wrap:wrap; align-items:baseline; gap:5px; min-width:0 }
.heron-quota-window-reset,.heron-quota-updated { color:var(--dsw-alias-label-secondary); font-size:11.5px }
.heron-quota-group-heading { margin-bottom:3px }
.heron-quota-group-heading > button { margin-left:auto }
.heron-quota-window + .heron-quota-window { margin-top:6px }
.heron-quota-credit-row { padding-top:9px; font-size:12px; color:var(--dsw-alias-label-secondary) }
.heron-quota-compact-line{
  display:flex;align-items:center;gap:8px;padding-left:28px;
}
.heron-quota-warn{
  padding-left:28px;font-size:11.5px;color:#ef4444;line-height:1.4;
}
.heron-quota-note{
  padding-left:28px;font-size:12px;color:var(--dsw-alias-label-secondary);line-height:1.45;
}
.heron-quota-note.is-error{color:var(--dsw-alias-state-error-primary,#ef4444)}

.heron-quota-more-toggle{
  display:flex;align-items:center;justify-content:space-between;width:100%;
  padding:9px 14px;border:0;border-top:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.16));
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.06));
  color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;cursor:pointer;
}
.heron-quota-more-toggle:hover{color:var(--dsw-alias-label-primary)}
.heron-quota-more-list .heron-quota-row{padding:9px 14px;opacity:.86}
.heron-quota-more-list .heron-quota-row:hover{opacity:1}

.heron-quota-detail{padding:12px 14px 14px;display:flex;flex-direction:column;gap:12px}
.heron-quota-detail-nav{
  display:flex;align-items:center;justify-content:space-between;gap:8px;
  padding:10px 14px;border-bottom:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.16));
}
.heron-quota-back{
  display:inline-flex;align-items:center;gap:4px;border:0;background:transparent;
  color:var(--dsw-alias-label-secondary);font:inherit;font-size:12.5px;padding:3px 6px;
  margin-left:-6px;border-radius:6px;cursor:pointer;
}
.heron-quota-back:hover{background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.12));color:var(--dsw-alias-label-primary)}
.heron-quota-card{
  padding:11px 12px;border-radius:10px;
  border:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.18));
  background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.06));
  display:flex;flex-direction:column;gap:8px;
}
.heron-quota-links{display:flex;flex-wrap:wrap;gap:6px 12px}
.heron-quota-link{
  color:var(--dsw-alias-accent-primary,#22c55e);font-size:12px;text-decoration:none;
}
.heron-quota-link:hover{text-decoration:underline}
.heron-quota-steps{
  margin:0;padding-left:16px;font-size:12px;color:var(--dsw-alias-label-secondary);line-height:1.6;
}
.heron-quota-field{display:flex;flex-direction:column;gap:4px}
.heron-quota-field label{font-size:12px;font-weight:500;color:var(--dsw-alias-label-primary)}
.heron-quota-field input{
  width:100%;height:34px;padding:0 10px;border-radius:8px;font:inherit;font-size:12.5px;
  border:1px solid var(--dsw-alias-border-l3,rgba(127,127,127,.3));
  background:var(--dsw-alias-bg-layer-2,Canvas);color:var(--dsw-alias-label-primary);
}
.heron-quota-field small{font-size:11.5px;color:var(--dsw-alias-label-secondary)}
.heron-quota-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px}
.heron-quota-btn{
  height:30px;padding:0 12px;border-radius:7px;font:inherit;font-size:12px;font-weight:500;cursor:pointer;
  border:1px solid var(--dsw-alias-border-l3,rgba(127,127,127,.28));
  background:transparent;color:var(--dsw-alias-label-primary);
}
.heron-quota-btn:hover:not(:disabled){background:var(--dsw-alias-bg-layer-3,rgba(127,127,127,.14))}
.heron-quota-btn.is-primary{
  border-color:transparent;background:#16a34a;color:#fff;
}
.heron-quota-btn.is-primary:hover:not(:disabled){background:#15803d}
.heron-quota-btn:disabled{opacity:.5;cursor:default}
.heron-quota-feedback{font-size:12px;line-height:1.5;color:#22c55e}
.heron-quota-feedback.is-error{color:#ef4444}

.heron-quota-footer{
  padding:8px 14px;border-top:1px solid var(--dsw-alias-border-l4,rgba(127,127,127,.16));
  display:flex;align-items:center;justify-content:space-between;gap:8px;
  font-size:11.5px;color:var(--dsw-alias-label-secondary);
}

/* Settings section cards for AgentQuota — aligned with official DSH settings cards */
.heron-aq-section{display:flex;flex-direction:column;gap:12px;min-width:0}
.heron-aq-section *{box-sizing:border-box}
.heron-aq-head{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px}
.heron-aq-title{margin:0;font-size:16px;line-height:24px;font-weight:500;color:var(--dsw-alias-label-primary)}
.heron-aq-head-actions{display:flex;align-items:center;flex-wrap:wrap;gap:8px}
.heron-aq-list{display:flex;flex-direction:column;gap:10px}
.heron-aq-card{
  border:.5px solid var(--dsw-alias-settings-card-stroke);
  border-radius:var(--dsw-radius-xl);
  background:var(--dsw-alias-settings-card-fill);
  padding:14px 16px;
  display:flex;flex-direction:column;gap:12px;min-width:0;
}
.heron-aq-card>[data-slot]:empty{display:none}
.heron-aq-card-head{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px 12px;min-width:0}
.heron-aq-identity{display:flex;align-items:center;gap:8px;min-width:0;flex-wrap:wrap}
.heron-aq-name{font-size:14px;line-height:22px;font-weight:500;color:var(--dsw-alias-label-primary);white-space:nowrap}
.heron-aq-card-actions{display:flex;align-items:center;gap:8px;margin-left:auto;flex:none}
.heron-aq-reset{font-size:12px;line-height:18px;color:var(--dsw-alias-label-tertiary);white-space:nowrap;font-variant-numeric:tabular-nums}
.heron-aq-metrics{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px 16px}
.heron-aq-metrics.is-single{grid-template-columns:1fr}
.heron-aq-note{margin:0;font-size:12px;line-height:18px;color:var(--dsw-alias-label-tertiary);overflow-wrap:anywhere}
.heron-aq-note.is-error{color:var(--dsw-alias-state-error-primary)}
.heron-aq-divider{border-top:.5px solid var(--dsw-alias-border-l2);padding-top:10px}
.heron-aq-credit-row{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px 12px;font-size:12px;line-height:18px;color:var(--dsw-alias-label-secondary)}
.heron-aq-config{
  border-radius:var(--dsw-radius-lg);
  background:var(--dsw-alias-bg-module-platform);
  padding:12px 14px;
  display:flex;flex-direction:column;gap:10px;
}
.heron-aq-config-title{font-size:13px;line-height:20px;font-weight:500;color:var(--dsw-alias-label-primary)}
.heron-aq-field{display:flex;flex-direction:column;gap:6px}
.heron-aq-field label{font-size:12px;line-height:18px;font-weight:500;color:var(--dsw-alias-label-secondary)}
.heron-aq-field small{font-size:12px;line-height:18px;color:var(--dsw-alias-label-tertiary)}
.heron-aq-form-actions{display:flex;align-items:center;justify-content:flex-end;flex-wrap:wrap;gap:8px}
`

    function loadPrefs() {
      try {
        const raw = JSON.parse(localStorage.getItem(PREF_KEY) || '{}')
        return {
          density: raw.density === 'compact' ? 'compact' : 'detailed',
          mode: raw.mode === 'remaining' ? 'remaining' : 'used',
        }
      } catch {
        return { density: 'detailed', mode: 'used' }
      }
    }

    function savePrefs(prefs) {
      try { localStorage.setItem(PREF_KEY, JSON.stringify(prefs)) } catch {}
    }

    function formatCountdown(iso, suffix = '后重置') {
      if (!iso) return ''
      const diffMs = Date.parse(iso) - Date.now()
      if (!Number.isFinite(diffMs) || diffMs <= 0) return ''
      const totalMins = Math.floor(diffMs / 60_000)
      const days = Math.floor(totalMins / 1440)
      const hours = Math.floor((totalMins % 1440) / 60)
      const mins = totalMins % 60
      if (days > 0) return `${days}天${hours ? ` ${hours}小时` : ''}${suffix}`
      if (hours > 0) return `${hours}小时${mins ? ` ${mins}分钟` : ''}${suffix}`
      return `${Math.max(1, mins)}分钟${suffix}`
    }

    function agyUpdated(item) {
      if (item.id !== 'agy' || item.state !== 'ready' || !item.updatedAt) return null
      return '更新于 ' + new Date(item.updatedAt).toLocaleString('zh-CN', {
        month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false,
      })
    }

    function updatedLabel(at) {
      if (!Number.isFinite(at)) return ''
      const minutes = Math.max(0, Math.floor((Date.now() - at) / 60_000))
      return minutes < 1 ? '刚刚更新' : `更新于 ${minutes < 60 ? `${minutes} 分钟` : `${Math.floor(minutes / 60)} 小时`}前`
    }

    function formatAmount(value, unit = '', format = 'currency') {
      if (typeof value !== 'number' || !Number.isFinite(value)) return '--'
      if (format === 'tokens') {
        if (value >= 1e8) return `${(value / 1e8).toFixed(2)}亿`
        if (value >= 1e4) return `${(value / 1e4).toFixed(1)}万`
        return String(Math.round(value))
      }
      const rounded = Math.round(value * 100) / 100
      return `${unit}${rounded}`
    }

    function healthColor(usedPercent) {
      const remaining = Math.max(0, Math.min(100, 100 - usedPercent))
      if (remaining >= 50) return '#22c55e'
      if (remaining >= 20) return '#eab308'
      if (remaining >= 10) return '#f97316'
      return '#ef4444'
    }

    function metricBarInfo(metric, mode) {
      if (metric.kind === 'percent') {
        const used = Math.max(0, Math.min(100, Number(metric.usedPercent) || 0))
        const displayPct = mode === 'remaining' ? Math.max(0, 100 - used) : used
        return {
          fillPct: displayPct,
          text: `${Math.round(displayPct)}%`,
          color: healthColor(used),
          usedPercent: used,
        }
      }
      const used = Number(metric.used) || 0
      const limit = typeof metric.limit === 'number' && metric.limit > 0 ? metric.limit : null
      if (!limit) {
        return {
          fillPct: 0,
          text: formatAmount(used, metric.unit, metric.format),
          color: '#64748b',
          usedPercent: 0,
        }
      }
      const usedPct = Math.max(0, Math.min(100, (used / limit) * 100))
      const remPct = Math.max(0, 100 - usedPct)
      const remaining = Math.max(0, limit - used)
      return {
        fillPct: mode === 'remaining' ? remPct : usedPct,
        text: mode === 'remaining'
          ? `${formatAmount(remaining, metric.unit, metric.format)} / ${formatAmount(limit, metric.unit, metric.format)}`
          : `${formatAmount(used, metric.unit, metric.format)} / ${formatAmount(limit, metric.unit, metric.format)}`,
        color: healthColor(usedPct),
        usedPercent: usedPct,
      }
    }

    function resolveIconAsset(item) {
      if (item?.iconAsset) return item.iconAsset
      const icons = globalThis.__HERON_PROVIDER_ICONS__
      return item?.id && icons && Object.hasOwn(icons, item.id) ? icons[item.id] : undefined
    }

    function ProviderIcon({ asset, size = 16 }) {
      if (asset?.src) {
        const box = { width: size, height: size, flex: 'none' }
        if (!asset.monochrome) {
          return h('img', { src: asset.src, alt: '', 'aria-hidden': true, style: { ...box, objectFit: 'contain' } })
        }
        return h('span', { 'aria-hidden': true, style: { ...box, display: 'inline-block',
          background: asset.color ?? 'currentColor', mask: `url("${asset.src}") center / contain no-repeat` } })
      }
      const common = { width: size, height: size, viewBox: '0 0 24 24', fill: 'none', 'aria-hidden': 'true' }
      return h('svg', { ...common, stroke: 'currentColor', strokeWidth: 1.8, strokeLinecap: 'round', strokeLinejoin: 'round' },
        h('path', { d: 'M12 3a9 9 0 1 0 9 9' }),
        h('path', { d: 'M12 12l5-5' }),
        h('circle', { cx: 12, cy: 12, r: 1.6, fill: 'currentColor' }))
    }

    function RefreshIcon({ spinning }) {
      return h('svg', {
        width: 14, height: 14, viewBox: '0 0 24 24', fill: 'none',
        stroke: 'currentColor', strokeWidth: 2, strokeLinecap: 'round', strokeLinejoin: 'round',
        className: spinning ? 'heron-quota-spin' : undefined, 'aria-hidden': 'true',
      },
      h('path', { d: 'M21 12a9 9 0 1 1-2.64-6.36' }),
      h('polyline', { points: '21 3 21 9 15 9' }))
    }

    function ChevronRight() {
      return h('svg', {
        width: 14, height: 14, viewBox: '0 0 24 24', fill: 'none',
        stroke: 'currentColor', strokeWidth: 2, strokeLinecap: 'round', strokeLinejoin: 'round',
        className: 'heron-quota-chevron', 'aria-hidden': 'true',
      }, h('polyline', { points: '9 18 15 12 9 6' }))
    }

    function ProviderHeading({ name, icon, plan, badge, children }) {
      return h('div', { className: 'heron-quota-row-top' },
        h('span', { className: 'heron-quota-logo' }, icon),
        h('span', { className: 'heron-quota-name' }, name),
        plan && h('span', { className: 'heron-quota-plan' }, '· ', plan),
        badge && h('span', { className: 'heron-quota-badge' }, badge),
        children)
    }

    function ProviderRow({ item, density, mode, onOpen, action, icon }) {
      const countdown = agyUpdated(item) ?? formatCountdown(item.resetsAt)
      const metrics = item.metrics || []
      const primary = metrics[0] ? metricBarInfo(metrics[0], mode) : null

      return h(onOpen ? 'button' : 'div', {
        className: 'heron-quota-row',
        ...(onOpen && { type: 'button', onClick: () => onOpen(item.id) }),
      },
        h('div', { className: 'heron-quota-row-main' },
          h(ProviderHeading, { name: item.name, icon: resolveIconAsset(item) ? h(ProviderIcon, { asset: resolveIconAsset(item), size: 17 }) : icon ?? h(ProviderIcon, { size: 17 }), plan: item.plan, badge: item.badge },
            countdown && h('span', { className: 'heron-quota-reset' }, countdown)),
          item.state === 'ready' && metrics.length > 0 && (
            density === 'compact'
              ? h('div', { className: 'heron-quota-compact-line' },
                h('div', { className: 'heron-quota-bar-track' },
                  h('div', {
                    className: 'heron-quota-bar-fill',
                    style: { width: `${Math.max(primary.fillPct, primary.fillPct > 0 ? 3 : 0)}%`, background: primary.color },
                  })),
                h('span', { className: 'heron-quota-metric-val' }, item.summary || primary.text))
              : h('div', { className: 'heron-quota-metrics' + (metrics.length === 1 || metrics.some(m => m.kind === 'amount') ? ' is-single' : '') },
                metrics.map((metric, idx) => {
                  const info = metricBarInfo(metric, mode)
                  return h('div', { key: `${metric.label}-${idx}`, className: 'heron-quota-metric' },
                    h('span', { className: 'heron-quota-metric-label', title: metric.label }, metric.label),
                    h('div', { className: 'heron-quota-bar-track' },
                      h('div', {
                        className: 'heron-quota-bar-fill',
                        style: { width: `${Math.max(info.fillPct, info.fillPct > 0 ? 3 : 0)}%`, background: info.color },
                      })),
                    h('span', { className: 'heron-quota-metric-val' }, info.text))
                }))),
          item.state === 'ready' && metrics.length === 0 && h('div', { className: 'heron-quota-note' },
            item.summary || (item.unlimited ? '无限额度' : item.note || '暂无可展示用量')),
          item.warning && h('div', { className: 'heron-quota-warn' }, '⚠ ', item.warning),
          item.state !== 'ready' && item.note && h('div', {
            className: 'heron-quota-note' + (item.state === 'error' ? ' is-error' : ''),
          }, item.note)),
        onOpen ? h(ChevronRight) : action)
    }

    function UsageWindow({ metric, mode }) {
      const info = metricBarInfo(metric, mode)
      const reset = formatCountdown(metric.resetsAt)
      return h('div', { className: 'heron-quota-window' },
        h('div', { className: 'heron-quota-window-heading' },
          h('span', { className: 'heron-quota-window-label' },
            h('span', { className: 'heron-quota-metric-label' }, metric.label),
            reset && h('span', { className: 'heron-quota-window-reset' }, '· ', reset)),
          h('span', { className: 'heron-quota-metric-val' }, info.text)),
        (metric.kind === 'percent' || metric.limit > 0) && h('div', { className: 'heron-quota-bar-track' },
          h('div', { className: 'heron-quota-bar-fill', style: { width: `${info.fillPct}%`, background: info.color } })))
    }

    function UsageWindows({ metrics = [], mode, onToggleMode }) {
      const groups = new Map()
      for (const metric of metrics) {
        const group = metric.group ?? ''
        if (!groups.has(group)) groups.set(group, [])
        groups.get(group).push(metric)
      }
      return [...groups].map(([group, windows], groupIndex) =>
        h('div', { key: group, className: 'heron-quota-card' },
          (group || groupIndex === 0) && h('div', { className: 'heron-quota-group-heading' },
            group && h('strong', null, group),
            groupIndex === 0 && h('button', { type: 'button', className: 'heron-quota-icon-btn',
              onClick: onToggleMode, title: '切换已用或剩余额度' },
              mode === 'used' ? '已用' : '剩余',
              h(IconChevronsUpDownOutlineRegular, { size: 13 }))),
          windows.map((metric, idx) => h(UsageWindow, { key: `${metric.label}-${idx}`, metric, mode }))))
    }

    function ResetCredits({ credits, pending, disabled, onRedeem }) {
      if (!credits) return null
      const expires = formatCountdown(credits.nextExpiresAt, '后到期')
      return h('div', { className: 'heron-quota-credit-row' },
        h('span', null, `可重置速率限制 ${credits.availableCount} 次`, expires && h('span', null, ' · ', expires)),
        credits.canRedeem && h('button', { type: 'button', className: 'heron-quota-icon-btn',
          disabled: pending || disabled, onClick: onRedeem }, pending ? '重置中…' : '立即重置'))
    }

    function ProviderDetail({ item, mode, density, onToggleMode, refreshing, onBack, onRefreshOne, onSaveConfig, onRedeem, renderSlot, icon, children }) {
      const fieldId = useId()
      const [values, setValues] = useState({})
      const [saving, setSaving] = useState(false)
      const [feedback, setFeedback] = useState(null)
      const [resetPending, setResetPending] = useState(false)
      const [showManagement, setShowManagement] = useState(false)

      useEffect(() => {
        setValues({})
        setFeedback(null)
        setShowManagement(false)
      }, [item.id])

      async function handleAction(action) {
        setSaving(true)
        setFeedback(null)
        try {
          const result = await onSaveConfig(item.id, action, values)
          if (action === 'save' || action === 'clear') setValues({})
          setFeedback({ error: false, text: result.message || (action === 'clear' ? '已清除配置' : '已保存并刷新') })
        } catch (error) {
          setFeedback({ error: true, text: error?.message || '操作失败' })
        } finally {
          setSaving(false)
        }
      }

      const customDetail = renderSlot ? renderSlot('quota.provider.detail', {
        provider: item,
        refresh: () => onRefreshOne(item.id),
      }) : null
      const credits = item.resetCredits
      async function redeem() {
        if (resetPending || !window.confirm('使用 1 次 Codex 重置额度？')) return
        setResetPending(true)
        try {
          const result = await onRedeem(item.id)
          setFeedback({ error: false, text: result.message })
        } catch (error) {
          setFeedback({ error: true, text: error.message })
        } finally {
          setResetPending(false)
        }
      }

      const refresh = h('button', {
        type: 'button', className: 'heron-quota-icon-btn', disabled: refreshing,
        onClick: () => onRefreshOne(item.id), title: '刷新该渠道额度',
      }, h(RefreshIcon, { spinning: refreshing }), '刷新')
      return h(React.Fragment, null,
        onBack && h('div', { className: 'heron-quota-detail-nav' },
          h('button', { type: 'button', className: 'heron-quota-back', onClick: onBack }, '← 全部渠道'),
          refresh),
        h('div', { className: onBack ? 'heron-quota-body' : undefined },
          h('div', { className: onBack ? 'heron-quota-detail' : undefined },
            onBack
              ? h(ProviderHeading, { name: item.name, icon: h(ProviderIcon, { asset: resolveIconAsset(item), size: 19 }), plan: item.plan, badge: item.badge },
                item.updatedAt && h('span', { className: 'heron-quota-reset heron-quota-updated' }, agyUpdated(item) ?? updatedLabel(item.updatedAt)))
              : h(ProviderRow, { item, density, mode, action: refresh, icon }),

            children,

            (onBack || credits) && h('div', { className: 'heron-quota-card' },
              onBack && h(React.Fragment, null,
              (item.metrics?.length > 0)
                ? h(UsageWindows, { metrics: item.metrics, mode, onToggleMode })
                : h('div', { style: { fontSize: 12.5, color: 'var(--dsw-alias-label-secondary)' } },
                  item.summary || item.note || (item.unlimited ? '此渠道无固定额度上限' : '暂无可显示的额度')),
              item.warning && h('div', { style: { fontSize: 12, color: '#ef4444' } }, '⚠ ', item.warning),
              item.note && item.metrics?.length > 0 && h('div', {
                style: { fontSize: 12, color: 'var(--dsw-alias-label-secondary)', whiteSpace: 'pre-line' },
              }, item.note)),
              h(ResetCredits, { credits, pending: resetPending, disabled: refreshing, onRedeem: redeem }),
              credits && feedback && h('div', { role: 'status', className: feedback.error ? 'heron-quota-note is-error' : 'heron-quota-note' }, feedback.text)),

            item.id === 'agy' && item.config && h('button', { type: 'button', className: 'heron-quota-icon-btn',
              'aria-expanded': showManagement, onClick: () => setShowManagement(value => !value) }, '管理账户…'),
            item.hasConfig && item.config && (item.id !== 'agy' || showManagement) && h('div', { className: 'heron-quota-card' },
              item.config.title && h('strong', { style: { fontSize: 13 } }, item.config.title),
              item.config.description && h('div', { style: { fontSize: 12, color: 'var(--dsw-alias-label-secondary)' } }, item.config.description),
              item.config.links?.length > 0 && h('div', { className: 'heron-quota-links' },
                item.config.links.map(link => h('a', {
                  key: link.url, href: link.url, target: '_blank', rel: 'noreferrer', className: 'heron-quota-link',
                }, link.label))),
              !item.configured && item.config.steps?.length > 0 && h('ol', { className: 'heron-quota-steps' },
                item.config.steps.map((step, i) => h('li', { key: i }, step))),
              item.config.fields.map(field => h('div', { key: field.key, className: 'heron-quota-field' },
                h('label', { htmlFor: `${fieldId}-${field.key}` }, field.label),
                h('input', {
                  id: `${fieldId}-${field.key}`,
                  type: field.type === 'secret' ? 'password' : 'text',
                  autoComplete: 'off',
                  placeholder: item.configured && field.type === 'secret' ? '已保存（粘贴新值可覆盖）' : field.placeholder,
                  value: values[field.key] ?? '',
                  onChange: e => setValues(prev => ({ ...prev, [field.key]: e.target.value })),
                }),
                field.hint && h('small', null, field.hint))),
              item.config.fields.length > 0 && h('div', { className: 'heron-quota-actions' },
                item.configured && item.config.canClear && h('button', {
                  type: 'button', className: 'heron-quota-btn', disabled: saving,
                  onClick: () => handleAction('clear'),
                }, '清除'),
                h('button', {
                  type: 'button', className: 'heron-quota-btn is-primary', disabled: saving,
                  onClick: () => handleAction('save'),
                }, saving ? '保存中…' : '保存并刷新')),
              feedback && h('div', {
                className: 'heron-quota-feedback' + (feedback.error ? ' is-error' : ''),
              }, feedback.text)),

            customDetail)))
    }

    function useQuotaData() {
      const [loading, setLoading] = useState(false)
      const [providers, setProviders] = useState([])
      const [error, setError] = useState('')
      const mountedRef = useRef(true)

      useEffect(() => {
        mountedRef.current = true
        return () => { mountedRef.current = false }
      }, [])

      const fetchAll = useCallback(async (force = false, { fast = false } = {}) => {
        setLoading(true)
        setError('')
        try {
          const data = await api('quota/usage' + (force ? '?refresh=1' : fast ? '?fast=1' : ''))
          if (!mountedRef.current) return false
          setProviders(Array.isArray(data.providers) ? data.providers : [])
          return data.refreshing === true
        } catch {
          if (mountedRef.current) setError('无法连接到本机额度服务')
          return false
        } finally {
          if (mountedRef.current) setLoading(false)
        }
      }, [])

      const refreshOne = useCallback(async id => {
        setLoading(true)
        setError('')
        try {
          const data = await api('quota/usage?refresh=1&provider=' + encodeURIComponent(id))
          if (mountedRef.current && data.provider) {
            setProviders(prev => [...prev.filter(p => p.id !== id), data.provider].sort((a, b) => a.order - b.order))
          } else if (mountedRef.current) {
            setError(data?.error || '额度刷新失败')
          }
        } catch {
          if (mountedRef.current) setError('无法连接到本机额度服务')
        } finally {
          if (mountedRef.current) setLoading(false)
        }
      }, [])

      useEffect(() => {
        const refresh = event => { void refreshOne(event.detail) }
        window.addEventListener(REFRESH_PROVIDER, refresh)
        return () => window.removeEventListener(REFRESH_PROVIDER, refresh)
      }, [refreshOne])

      const saveConfig = useCallback(async (providerId, action, values) => {
        const data = await api('quota/config', { provider: providerId, action, values })
        if (mountedRef.current && data.snapshot) {
          setProviders(prev => prev.map(p => (p.id === providerId ? data.snapshot : p)))
        }
        return data
      }, [])

      return { loading, providers, error, mountedRef, fetchAll, refreshOne, saveConfig }
    }

    function AgentCard({ item, icon, mode, refreshing, onRefreshOne, onSaveConfig, onRedeem, children }) {
      const fieldId = useId()
      const [values, setValues] = useState({})
      const [saving, setSaving] = useState(false)
      const [feedback, setFeedback] = useState(null)
      const [resetPending, setResetPending] = useState(false)
      const [showManagement, setShowManagement] = useState(false)

      useEffect(() => {
        setValues({})
        setFeedback(null)
        setShowManagement(false)
      }, [item.id])

      async function handleAction(action) {
        setSaving(true)
        setFeedback(null)
        try {
          const result = await onSaveConfig(item.id, action, values)
          if (action === 'save') setValues({})
          setFeedback({ error: false, text: result.message || (action === 'clear' ? '已清除配置' : '已保存并刷新') })
        } catch (error) {
          setFeedback({ error: true, text: error?.message || '操作失败' })
        } finally {
          setSaving(false)
        }
      }

      const credits = item.resetCredits
      async function redeem() {
        if (resetPending || !window.confirm('使用 1 次 Codex 重置额度？')) return
        setResetPending(true)
        try {
          const result = await onRedeem(item.id)
          setFeedback({ error: false, text: result.message })
        } catch (error) {
          setFeedback({ error: true, text: error.message })
        } finally {
          setResetPending(false)
        }
      }

      const countdown = agyUpdated(item) ?? formatCountdown(item.resetsAt)
      const metrics = item.metrics || []
      const expires = credits ? formatCountdown(credits.nextExpiresAt, '后到期') : ''

      return h('article', { className: 'heron-aq-card' },
        h('div', { className: 'heron-aq-card-head' },
          h('div', { className: 'heron-aq-identity' },
            h('span', { className: 'heron-quota-logo' }, resolveIconAsset(item) ? h(ProviderIcon, { asset: resolveIconAsset(item), size: 17 }) : icon ?? h(ProviderIcon, { size: 17 })),
            h('span', { className: 'heron-aq-name' }, item.name),
            item.plan && h(Tag, { tone: 'neutral' }, item.plan),
            item.badge && h(Tag, { tone: 'outline' }, item.badge)),
          h('div', { className: 'heron-aq-card-actions' },
            countdown && h('span', { className: 'heron-aq-reset' }, countdown),
            onRefreshOne && h(Button, {
              variant: 'ghost', size: 'sm', disabled: refreshing,
              icon: h(IconRefreshOutlineRegular, { size: 14, className: refreshing ? 'heron-quota-spin' : undefined }),
              onClick: () => onRefreshOne(item.id), title: '刷新该渠道额度',
            }, '刷新'))),

        item.state === 'ready' && metrics.length > 0 && h('div', {
          className: 'heron-aq-metrics' + (metrics.length === 1 || metrics.some(m => m.kind === 'amount') ? ' is-single' : ''),
        }, metrics.map((metric, idx) => {
          const info = metricBarInfo(metric, mode)
          return h('div', { key: `${metric.label}-${idx}`, className: 'heron-quota-metric' },
            h('span', { className: 'heron-quota-metric-label', title: metric.label }, metric.label),
            h('div', { className: 'heron-quota-bar-track' },
              h('div', {
                className: 'heron-quota-bar-fill',
                style: { width: `${Math.max(info.fillPct, info.fillPct > 0 ? 3 : 0)}%`, background: info.color },
              })),
            h('span', { className: 'heron-quota-metric-val' }, info.text))
        })),

        item.state === 'ready' && metrics.length === 0 && h('p', { className: 'heron-aq-note' },
          item.summary || (item.unlimited ? '无限额度' : item.note || '暂无可展示用量')),
        item.warning && h('p', { className: 'heron-aq-note is-error' }, '⚠ ', item.warning),
        item.state !== 'ready' && item.note && h('p', {
          className: 'heron-aq-note' + (item.state === 'error' ? ' is-error' : ''),
        }, item.note),

        credits && h('div', { className: 'heron-aq-divider' },
          h('div', { className: 'heron-aq-credit-row' },
            h('span', null, `可重置速率限制 ${credits.availableCount} 次`, expires && h('span', null, ' · ', expires)),
            credits.canRedeem && h(Button, {
              variant: 'outline', size: 'sm', disabled: resetPending || refreshing, onClick: redeem,
            }, resetPending ? '重置中…' : '立即重置')),
          feedback && h('p', {
            role: 'status', className: 'heron-aq-note' + (feedback.error ? ' is-error' : ''), style: { marginTop: 6 },
          }, feedback.text)),

        children,

        item.id === 'agy' && item.config && h('div', { className: 'heron-aq-divider' },
          h(Button, {
            variant: 'ghost', size: 'sm',
            icon: h(showManagement ? IconChevronUpOutlineRegular : IconChevronDownOutlineRegular, { size: 14 }),
            'aria-expanded': showManagement,
            onClick: () => setShowManagement(value => !value),
          }, '管理账户')),

        item.hasConfig && item.config && (item.id !== 'agy' || showManagement) && h('div', { className: 'heron-aq-config' },
          item.config.title && h('div', { className: 'heron-aq-config-title' }, item.config.title),
          item.config.description && h('p', { className: 'heron-aq-note' }, item.config.description),
          item.config.links?.length > 0 && h('div', { className: 'heron-quota-links' },
            item.config.links.map(link => h('a', {
              key: link.url, href: link.url, target: '_blank', rel: 'noreferrer', className: 'heron-quota-link',
            }, link.label))),
          !item.configured && item.config.steps?.length > 0 && h('ol', { className: 'heron-quota-steps' },
            item.config.steps.map((step, i) => h('li', { key: i }, step))),
          item.config.fields.map(field => h('div', { key: field.key, className: 'heron-aq-field' },
            h('label', { htmlFor: `${fieldId}-${field.key}` }, field.label),
            h(Input, {
              id: `${fieldId}-${field.key}`,
              type: field.type === 'secret' ? 'password' : 'text',
              autoComplete: 'off',
              placeholder: item.configured && field.type === 'secret' ? '已保存（粘贴新值可覆盖）' : field.placeholder,
              value: values[field.key] ?? '',
              disabled: saving,
              onChange: e => setValues(prev => ({ ...prev, [field.key]: e.target.value })),
            }),
            field.hint && h('small', null, field.hint))),
          item.config.fields.length > 0 && h('div', { className: 'heron-aq-form-actions' },
            item.configured && item.config.canClear && h(Button, {
              variant: 'outline', size: 'sm', disabled: saving, onClick: () => handleAction('clear'),
            }, '清除'),
            h(Button, {
              variant: 'primary', size: 'sm', disabled: saving, onClick: () => handleAction('save'),
            }, saving ? '保存中…' : '保存并刷新')),
          !credits && feedback && h('p', {
            role: 'status', className: 'heron-aq-note' + (feedback.error ? ' is-error' : ''),
          }, feedback.text)))
    }

    function AgentQuota({ agents, headerAction, renderControls, showUsage = true }) {
      const { providers, loading, error, fetchAll, refreshOne, saveConfig } = useQuotaData()
      const [prefs, setPrefs] = useState(loadPrefs)
      useEffect(() => {
        if (!showUsage) return
        let active = true
        void fetchAll(false, { fast: true }).then(refreshing => {
          if (active && refreshing) void fetchAll()
        })
        return () => { active = false }
      }, [fetchAll, showUsage])
      return h('section', { className: 'heron-aq-section' },
        h('div', { className: 'heron-aq-head' },
          h('h2', { className: 'heron-aq-title' }, '本机 Agent'),
          h('div', { className: 'heron-aq-head-actions' },
            showUsage && h(Button, {
              variant: 'outline', size: 'sm',
              icon: h(IconChevronsUpDownOutlineRegular, { size: 14 }),
              onClick: () => setPrefs(value => ({ ...value, mode: value.mode === 'used' ? 'remaining' : 'used' })),
              title: '切换「已用」与「剩余」显示',
            }, prefs.mode === 'used' ? '已用' : '剩余'),
            headerAction)),
        error && h('div', { className: 'heron-aq-head' },
          h('p', { role: 'alert', className: 'heron-aq-note is-error' }, error),
          !providers.length && h(Button, {
            variant: 'outline', size: 'sm', disabled: loading, onClick: () => void fetchAll(true),
          }, '重新读取额度')),
        h('div', { className: 'heron-aq-list' },
          ...agents.map(agent => {
            const item = !showUsage ? agent : providers.find(provider => provider.id === agent.id) ??
              { id: agent.id, name: agent.name, note: loading ? '正在读取额度…' : '暂无额度数据' }
            return h(AgentCard, {
              key: agent.id, item, icon: agent.icon, mode: prefs.mode, refreshing: loading,
              onRefreshOne: showUsage ? refreshOne : undefined, onSaveConfig: saveConfig,
            }, renderControls(agent.id))
          })))
    }

    function QuotaFooterAction({ wide, renderSlot }) {
      const [open, setOpen] = useState(false)
      const [prefs, setPrefs] = useState(loadPrefs)
      const [showMore, setShowMore] = useState(false)
      const [selectedId, setSelectedId] = useState(null)
      const [anchor, setAnchor] = useState({ left: 12, bottom: 56 })
      const triggerRef = useRef(null)
      const popoverRef = useRef(null)
      const popoverId = useId()
      const { loading, providers, error, mountedRef, fetchAll, refreshOne, saveConfig } = useQuotaData()

      // Initial non-blocking fetch and five-minute updates
      // so the sidebar summary pill & warning dot stay fresh without blocking first paint.
      useEffect(() => {
        let followUpTimer = null
        const initialTimer = setTimeout(() => {
          void fetchAll(false, { fast: true }).then(refreshing => {
            if (refreshing && mountedRef.current) {
              followUpTimer = setTimeout(() => { void fetchAll(false) }, 5000)
            }
          })
        }, 1200)
        const syncTimer = setInterval(() => { void fetchAll(false) }, 5 * 60 * 1000)
        return () => {
          clearTimeout(initialTimer)
          if (followUpTimer) clearTimeout(followUpTimer)
          clearInterval(syncTimer)
        }
      }, [fetchAll])

      useEffect(() => {
        if (!open) return undefined
        void fetchAll(false, { fast: true }).then(refreshing => {
          if (refreshing && mountedRef.current) void fetchAll()
        })
        const onPointerDown = event => {
          if (popoverRef.current?.contains(event.target) || triggerRef.current?.contains(event.target)) return
          setOpen(false)
        }
        const onKeyDown = event => {
          if (event.key === 'Escape') setOpen(false)
        }
        document.addEventListener('pointerdown', onPointerDown)
        document.addEventListener('keydown', onKeyDown)
        return () => {
          document.removeEventListener('pointerdown', onPointerDown)
          document.removeEventListener('keydown', onKeyDown)
        }
      }, [open, fetchAll])

      function updatePrefs(patch) {
        setPrefs(prev => {
          const next = { ...prev, ...patch }
          savePrefs(next)
          return next
        })
      }

      function toggleOpen() {
        if (!open && triggerRef.current) {
          const rect = triggerRef.current.getBoundingClientRect()
          const left = Math.max(12, Math.min(rect.left, window.innerWidth - 404))
          const bottom = Math.max(12, window.innerHeight - rect.top + 8)
          setAnchor({ left, bottom })
          setSelectedId(null)
        }
        setOpen(prev => !prev)
      }

      const activeProviders = useMemo(
        () => providers.filter(p => p.state === 'ready' || p.state === 'error'),
        [providers],
      )
      const inactiveProviders = useMemo(
        () => providers.filter(p => p.state === 'unavailable' || p.state === 'unconfigured'),
        [providers],
      )
      const selectedProvider = useMemo(
        () => (selectedId ? providers.find(p => p.id === selectedId) ?? null : null),
        [providers, selectedId],
      )
      const hasWarning = useMemo(() => activeProviders.some(p => Boolean(p.warning)), [activeProviders])
      const triggerSummary = useMemo(() => {
        const withSummary = activeProviders.find(p => p.summary)
        if (withSummary) return withSummary.summary
        const firstMetric = activeProviders.find(p => p.metrics?.length > 0)?.metrics[0]
        if (firstMetric) return metricBarInfo(firstMetric, prefs.mode).text
        return ''
      }, [activeProviders, prefs.mode])

      if (!providers.length && !error) return null
      const footerExtra = renderSlot ? renderSlot('quota.footer', {
        providers,
        refresh: () => fetchAll(true),
      }) : null

      return h(React.Fragment, null,
        h('button', {
          ref: triggerRef,
          type: 'button',
          className: 'heron-quota-trigger' + (wide ? '' : ' is-rail'),
          'aria-expanded': open,
          'aria-controls': popoverId,
          title: wide ? '查看各渠道使用量与额度' : (triggerSummary ? `额度 · ${triggerSummary}` : '查看各渠道使用量与额度'),
          onClick: toggleOpen,
        },
        h(ProviderIcon, { size: wide ? 16 : 18 }),
        wide && h('span', { className: 'heron-quota-trigger-label' }, '额度'),
        wide && triggerSummary && h('span', {
          className: 'heron-quota-trigger-pill' + (hasWarning ? ' is-warn' : ''),
        }, triggerSummary),
        !wide && hasWarning && h('span', { className: 'heron-quota-rail-dot' })),

        open && h('section', {
          id: popoverId,
          ref: popoverRef,
          className: 'heron-quota-popover',
          role: 'dialog',
          'aria-label': '使用量与额度',
          style: { left: anchor.left, bottom: anchor.bottom },
        },
        selectedProvider
          ? h(ProviderDetail, {
            item: selectedProvider,
            mode: prefs.mode,
            refreshing: loading,
            onBack: () => setSelectedId(null),
            onRefreshOne: refreshOne,
            onSaveConfig: saveConfig,
            onToggleMode: () => updatePrefs({ mode: prefs.mode === 'used' ? 'remaining' : 'used' }),
            renderSlot,
          })
          : h(React.Fragment, null,
            h('div', { className: 'heron-quota-header' },
              h('div', { className: 'heron-quota-title-group' },
                h('span', { className: 'heron-quota-title' }, '使用量'),
                h('span', { className: 'heron-quota-subtitle' }, '· 所有渠道'),
                h('button', {
                  type: 'button', className: 'heron-quota-icon-btn', disabled: loading,
                  onClick: () => fetchAll(true), title: '刷新所有渠道额度',
                }, h(RefreshIcon, { spinning: loading }))),
              h('button', {
                type: 'button', className: 'heron-quota-icon-btn',
                onClick: () => updatePrefs({ mode: prefs.mode === 'used' ? 'remaining' : 'used' }),
                title: '切换「已用」与「剩余」显示',
              }, prefs.mode === 'used' ? '已用' : '剩余', h(IconChevronsUpDownOutlineRegular, { size: 13 }))),

            h('div', { className: 'heron-quota-seg-wrap' },
              h('div', { className: 'heron-quota-seg', role: 'group', 'aria-label': '显示模式' },
                h('button', {
                  type: 'button', 'aria-pressed': prefs.density === 'detailed',
                  onClick: () => updatePrefs({ density: 'detailed' }),
                }, '详细'),
                h('button', {
                  type: 'button', 'aria-pressed': prefs.density === 'compact',
                  onClick: () => updatePrefs({ density: 'compact' }),
                }, '精简'))),

            h('div', { className: 'heron-quota-body' },
              error
                ? h('div', { className: 'heron-quota-empty', style: { color: '#ef4444' } }, error)
                : loading && providers.length === 0
                  ? h('div', { className: 'heron-quota-empty' }, '正在读取各渠道额度…')
                  : activeProviders.length === 0
                    ? h('div', { className: 'heron-quota-empty' },
                      '当前暂无已接入的额度渠道。',
                      inactiveProviders.length > 0 && '可展开下方「更多可接入渠道」查看接入方式。')
                    : activeProviders.map(item => h(ProviderRow, {
                      key: item.id, item, density: prefs.density, mode: prefs.mode, onOpen: setSelectedId,
                    })),

              inactiveProviders.length > 0 && h(React.Fragment, null,
                h('button', {
                  type: 'button', className: 'heron-quota-more-toggle',
                  'aria-expanded': showMore,
                  onClick: () => setShowMore(prev => !prev),
                },
                h('span', null, `更多可接入渠道 (${inactiveProviders.length})`),
                h(showMore ? IconChevronUpOutlineRegular : IconChevronDownOutlineRegular, { size: 14 })),
                showMore && h('div', { className: 'heron-quota-more-list' },
                  inactiveProviders.map(item => h(ProviderRow, {
                    key: item.id, item, density: 'compact', mode: prefs.mode, onOpen: setSelectedId,
                  }))))),

            footerExtra && h('div', { className: 'heron-quota-footer' }, footerExtra))))
    }

    return {
      AgentQuota,
      refreshAgentQuota,
      ProviderHeading,
      inject: ['slots', 'managedHost'],
      apply(ctx) {
        if (ctx.managedHost.info.gatewayOnly) return
        api = ctx.managedHost.api
        ctx.effect(() => {
          const style = document.createElement('style')
          style.textContent = CSS
          document.head.append(style)
          return () => style.remove()
        })

        // The desktop shell owns the quota footer and its refresh cycle.
        if (ctx.managedHost.info.localPicker && window.chrome?.webview) return
        ctx.slots.inject('sidebar.footer.action', () => ctx.slots.register({
          name: 'sidebar.footer.action',
          id: 'heron-ai-quota',
          order: 20,
          children: {
            'quota.provider.detail': { kind: 'list', scope: 'root' },
            'quota.footer': { kind: 'list', scope: 'root' },
          },
        }, QuotaFooterAction))
      },
    }
  },
})

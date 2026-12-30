/**
 * Shared entity list tables and empty / connectivity chrome.
 *
 * Column contracts (list surfaces — keep stable across pages):
 * - Endpoints: Route | Domain | Req | PRPS | Pipeline | OC hit | DC hit | FA run | FAFC | FAD | DC stale | EFTS | …
 * - Domains:   Domain | Req | PRPS | Inv | Pipeline | OC hit | DC hit | FA run | FAFC | FAD | DC stale | EFTS | … | Ops
 * - Instances: Id | Status | URL | Req | Uptime | Latency | Error | Hints
 * Layer rates (e.g. DC miss rate) stay on detail views only.
 */

import { instanceStatus } from "./api.js";
import {
  currentValueHtml,
  esc,
  fafcHtml,
  formatLatencyMs,
  formatUptime,
  factoryShareOf,
  fmtDurationMs,
  fmtRequestRate,
  impactBandLabel,
  METRIC_TITLES,
  noDataHtml,
  num,
  pct,
  pipelineBar,
  staleShareHtml,
  thMetric,
} from "./format.js";
import { hintBadges, severityStack } from "./hints.js";
import { navigate } from "./router.js";

// —— Endpoint table ——

export function endpointRowHtml(e) {
  const domainCell = e.configuredDomain
    ? currentValueHtml(`<a href="#/domains?name=${encodeURIComponent(e.configuredDomain)}">${esc(e.configuredDomain)}</a>`)
    : "—";
  const rate = e.peakRequestRate != null
    ? fmtRequestRate(e.peakRequestRate)
    : "—";
  return `<tr class="clickable entity-row" data-entity="endpoint" data-route="${esc(e.route)}">
    <td class="col-name"><code>${esc(e.route)}</code></td>
    <td class="col-domain">${domainCell}</td>
    <td class="col-num">${num(e.requests)}</td>
    <td class="col-num col-rate">${rate}</td>
    <td class="col-pipe">${pipelineBar(e.pipeline, false, { title: false, segmentTips: false })}</td>
    <td class="col-metric">${pct(e.outputCache?.hitShare, e.outputCache?.lowRequestSample, "request")}</td>
    <td class="col-metric">${pct(e.dataCache?.hitShare, e.dataCache?.lowRequestSample, "request")}</td>
    <td class="col-metric">${pct(factoryShareOf(e.dataCache), e.dataCache?.lowRequestSample, "request")}</td>
    ${fafcHtml(e.dataCache)}
    <td class="col-metric">${fadCell(e.impact)}</td>
    ${staleShareHtml(e.dataCache)}
    <td class="col-metric">${fmtDurationMs(e.impact?.estFactoryTimeSavedMs)}</td>
    <td class="col-metric">${impactBandLabel(e.impact?.benefit, { html: true })}</td>
    <td class="col-metric">${impactBandLabel(e.impact?.candidate, { html: true })}</td>
    <td class="col-hints">${hintBadges(e.hints)}</td>
  </tr>`;
}

export function endpointTableHtml(list, emptyCtx = {}) {
  if (!list || !list.length) {
    return emptyStateHtml(emptyCtx.kind || "endpoints", emptyCtx);
  }
  return `
    <table class="dense entity-table endpoints-table">
      <thead>
        <tr>
          ${thMetric("Route", "route", { fromKey: true })}
          ${thMetric("Domain", "domain", { fromKey: true })}
          ${thMetric("Req", "req", { fromKey: true })}
          ${thMetric("PRPS", "peakRequestRate", { fromKey: true, className: "col-rate" })}
          ${thMetric("Pipeline", "pipeline", { fromKey: true })}
          ${thMetric("OC hit %", "outputCacheHitShare", { fromKey: true })}
          ${thMetric("DC hit %", "dataCacheHitShare", { fromKey: true })}
          ${thMetric("FA run %", "factoryShare", { fromKey: true })}
          ${thMetric("FAFC", "factoryFailures", { fromKey: true, className: "col-num" })}
          ${thMetric("FAD", "avgFactoryDuration", { fromKey: true })}
          ${thMetric("DC stale %", "staleShare", { fromKey: true })}
          ${thMetric("EFTS", "estTimeSaved", { fromKey: true })}
          ${thMetric("Benefit", "cacheBenefit", { fromKey: true })}
          ${thMetric("Candidate", "cacheCandidate", { fromKey: true })}
          ${thMetric("Hints", "hints", { fromKey: true })}
        </tr>
      </thead>
      <tbody>${list.map(endpointRowHtml).join("")}</tbody>
    </table>`;
}

// —— Domain table ——

export function domainRowHtml(d) {
  const rate = d.peakRequestRate != null
    ? fmtRequestRate(d.peakRequestRate)
    : "—";
  return `<tr class="clickable entity-row" data-entity="domain" data-name="${esc(d.name)}">
    <td class="col-name"><code>${esc(d.name)}</code>${d.versionIsRuntimeOverride ? ' <span class="badge">rt</span>' : ""}
      ${d.versionDrift ? `<div class="status-Down">Version mismatch · ${esc(d.versionDrift)}</div>`
        : d.version ? `<div class="small muted">${esc(d.version)}</div>` : ""}
      ${d.settingsDrift ? `<div class="status-Down">Settings differ · ${esc(d.settingsDrift)}</div>` : ""}</td>
    <td class="col-num">${num(d.requests)}</td>
    <td class="col-num col-rate">${rate}</td>
    <td class="col-num">${num(d.invalidations)}</td>
    <td class="col-pipe">${pipelineBar(d.pipeline, false, { title: false, segmentTips: false })}</td>
    <td class="col-metric">${pct(d.outputCache?.hitShare, d.outputCache?.lowRequestSample, "request")}</td>
    <td class="col-metric">${pct(d.dataCache?.hitShare, d.dataCache?.lowRequestSample, "request")}</td>
    <td class="col-metric">${pct(factoryShareOf(d.dataCache), d.dataCache?.lowRequestSample, "request")}</td>
    ${fafcHtml(d.dataCache)}
    <td class="col-metric">${fadCell(d.impact)}</td>
    ${staleShareHtml(d.dataCache)}
    <td class="col-metric">${fmtDurationMs(d.impact?.estFactoryTimeSavedMs)}</td>
    <td class="col-metric">${impactBandLabel(d.impact?.benefit, { html: true })}</td>
    <td class="col-metric">${impactBandLabel(d.impact?.candidate, { html: true })}</td>
    <td class="col-hints">${hintBadges(d.hints)}</td>
    <td class="col-ops"><a href="#/operations?domain=${encodeURIComponent(d.name)}" onclick="event.stopPropagation()">Ops</a></td>
  </tr>`;
}

export function domainTableHtml(list, emptyCtx = {}) {
  if (!list || !list.length) {
    return emptyStateHtml(emptyCtx.kind || "domains", emptyCtx);
  }
  return `
    <table class="dense entity-table domains-table">
      <thead>
        <tr>
          ${thMetric("Domain", "domain", { fromKey: true })}
          ${thMetric("Req", "req", { fromKey: true })}
          ${thMetric("PRPS", "peakRequestRate", { fromKey: true, className: "col-rate" })}
          ${thMetric("Inv", "inv", { fromKey: true })}
          ${thMetric("Pipeline", "pipeline", { fromKey: true })}
          ${thMetric("OC hit %", "outputCacheHitShare", { fromKey: true })}
          ${thMetric("DC hit %", "dataCacheHitShare", { fromKey: true })}
          ${thMetric("FA run %", "factoryShare", { fromKey: true })}
          ${thMetric("FAFC", "factoryFailures", { fromKey: true, className: "col-num" })}
          ${thMetric("FAD", "avgFactoryDuration", { fromKey: true })}
          ${thMetric("DC stale %", "staleShare", { fromKey: true })}
          ${thMetric("EFTS", "estTimeSaved", { fromKey: true })}
          ${thMetric("Benefit", "cacheBenefit", { fromKey: true })}
          ${thMetric("Candidate", "cacheCandidate", { fromKey: true })}
          ${thMetric("Hints", "hints", { fromKey: true })}
          <th></th>
        </tr>
      </thead>
      <tbody>${list.map(domainRowHtml).join("")}</tbody>
    </table>`;
}

// —— Instance table ——

export function instanceRowHtml(i) {
  const started = i.startedAtUtc
    ? new Date(i.startedAtUtc).toISOString().replace("T", " ").replace(/\.\d+Z$/, "Z")
    : "";
  const up = formatUptime(i.uptimeSeconds);
  const st = instanceStatus(i.status);
  const reqCell = i.requests == null
    ? noDataHtml(i.metricsAmbiguous ? "Ambiguous metrics label" : "Connect metrics to see request counts")
    : i.metricsAmbiguous
      ? `<span title="Additional traffic has an ambiguous metrics label">${num(i.requests)} (partial)</span>`
      : num(i.requests);
  // URL / error keep ellipsis overflow tips (full value), not metric definitions.
  return `<tr class="clickable entity-row" data-entity="instance" data-id="${esc(i.id)}" data-started="${esc(started)}">
    <td class="col-name"><code>${esc(i.id)}</code></td>
    <td class="status-${esc(st)}">${esc(st)}</td>
    <td><code class="cell-ellipsis" title="${esc(i.url)}">${esc(i.url)}</code></td>
    <td class="col-num">${reqCell}</td>
    <td class="col-uptime">${esc(up)}</td>
    <td>${formatLatencyMs(i.latencyMs)}</td>
    <td class="muted"><span class="cell-ellipsis" title="${esc(i.error || "")}">${esc(i.error || "—")}</span></td>
    <td class="col-hints">${severityStack(i.hintSummary)}</td>
  </tr>`;
}

export function instanceTableHtml(list, emptyCtx = {}) {
  if (!list || !list.length) {
    return emptyStateHtml(emptyCtx.kind || "config", {
      title: "No instances configured",
      detail: "Add targets under AdminConsole:Instances, then refresh.",
      ...emptyCtx,
    });
  }
  return `
    <table class="dense entity-table instances-table">
      <thead>
        <tr>
          ${thMetric("Id", "instance", { fromKey: true })}
          ${thMetric("Status", "status", { fromKey: true })}
          ${thMetric("URL", "url", { fromKey: true })}
          ${thMetric("Req", "req", { fromKey: true })}
          ${thMetric("Uptime", "uptime", { fromKey: true, className: "col-uptime" })}
          ${thMetric("Latency", "latency", { fromKey: true })}
          ${thMetric("Error", "error", { fromKey: true })}
          ${thMetric("Hints", "hints", { fromKey: true })}
        </tr>
      </thead>
      <tbody>${list.map(instanceRowHtml).join("")}</tbody>
    </table>`;
}

// —— Empty / offline ——

/** Shared empty / offline panels for list surfaces. */
export function emptyStateHtml(kind, ctx = {}) {
  const map = {
    config: {
      cls: "config",
      icon: "◎",
      title: ctx.title || "Nothing configured",
      detail: ctx.detail || "Add targets under AdminConsole:Instances and enable Admin on each app.",
    },
    offline: {
      cls: "offline",
      icon: "⏻",
      title: ctx.title || "Target apps unreachable",
      detail: ctx.detail
        || "All configured instances are down or timed out. At least one healthy instance is required.",
    },
    endpoints: {
      cls: "filter",
      icon: "◫",
      title: ctx.title || "No endpoints",
      detail: ctx.detail
        || "No endpoints match the current filters, or there is no traffic yet.",
    },
    domains: {
      cls: "filter",
      icon: "◫",
      title: ctx.title || "No domains",
      detail: ctx.detail
        || "No domains to show for the current filters or connectivity state.",
    },
    filter: {
      cls: "filter",
      icon: "⊘",
      title: ctx.title || "No matches",
      detail: ctx.detail || "Adjust filters or choose All.",
    },
    error: {
      cls: "offline",
      icon: "!",
      title: ctx.title || "Failed to load",
      detail: ctx.detail || "Request failed. Check connectivity and instance URLs.",
    },
    "metrics-config": {
      cls: "config",
      icon: "◎",
      title: ctx.title || "Metrics not configured",
      detail: ctx.detail
        || "Set AdminConsole:Metrics (Enabled, Provider, BaseUrl) to enable statistics.",
    },
    "metrics-offline": {
      cls: "offline",
      icon: "⏻",
      title: ctx.title || "Metrics not connected",
      detail: ctx.detail || "Could not reach the metrics backend. Check URL, network, and credentials.",
    },
    "metrics-empty": {
      cls: "filter",
      icon: "◫",
      title: ctx.title || "No samples",
      detail: ctx.detail
        || "Connected, but no data in this time range yet.",
    },
  };
  const m = map[kind] || map.filter;
  const actions = ctx.actions || [
    { label: "Refresh", onclick: "window.__adminRefresh && window.__adminRefresh()" },
    { label: "Instances", href: "#/instances" },
  ];
  return `
    <div class="empty-state ${esc(m.cls)}">
      <div class="es-icon">${m.icon}</div>
      <h3>${esc(m.title)}</h3>
      <p>${esc(m.detail)}</p>
      <div class="es-actions">
        ${actions.map((a) => a.href
          ? `<a class="btn-secondary" href="${esc(a.href)}">${esc(a.label)}</a>`
          : `<button type="button" class="secondary" data-es-action="${esc(a.label)}">${esc(a.label)}</button>`
        ).join("")}
      </div>
    </div>`;
}

/** Banner above lists when instances are missing / partial / all-down. */
export function connectivityBanner(instances) {
  const list = instances || [];
  if (!list.length) {
    return `<div class="banner warn">
      <span>No instances in <code>AdminConsole:Instances</code>.</span>
      <span class="banner-actions"><button type="button" class="secondary" data-es-refresh>Refresh</button></span>
    </div>`;
  }
  const up = list.filter((i) => instanceStatus(i.status) === "Healthy").length;
  const down = list.filter((i) => instanceStatus(i.status) === "Down").length;
  const deg = list.filter((i) => instanceStatus(i.status) === "Degraded").length;
  if (down === list.length) {
    return `<div class="banner err">
      <span><strong>All instances down</strong> — data cannot be loaded.
        ${list.map((i) => `<code>${esc(i.id)}</code>`).join(", ")}</span>
      <span class="banner-actions"><button type="button" class="secondary" data-es-refresh>Retry</button></span>
    </div>`;
  }
  if (down > 0 || deg > 0) {
    return `<div class="banner warn">
      <span>Partial connectivity: <strong>${up}</strong> healthy
        ${down ? `· <strong>${down}</strong> down` : ""}
        ${deg ? `· <strong>${deg}</strong> degraded` : ""}
      </span>
      <span class="banner-actions"><a href="#/instances">View instances</a></span>
    </div>`;
  }
  return "";
}

export function bindEmptyStateActions(root) {
  root.querySelectorAll("[data-es-refresh], [data-es-action=Refresh], [data-es-action=Retry]").forEach((btn) => {
    btn.addEventListener("click", () => window.__adminRefresh?.());
  });
}

export function allInstancesDown(instances) {
  const list = instances || [];
  return list.length > 0 && list.every((i) => instanceStatus(i.status) === "Down");
}

export function noInstancesConfigured(instances) {
  return !instances || instances.length === 0;
}

/**
 * Truncated dense-table cells: native title with the full text, only when clipped.
 * Bound once on the document (or a long-lived root).
 */
export function bindTableOverflowTips(root = document) {
  if (!root || root._tableOverflowTips) return;
  root._tableOverflowTips = true;
  root.addEventListener("pointerover", (ev) => {
    const td = ev.target?.closest?.("table.dense td, table.data td");
    if (!td || td.dataset.overflowReady) return;
    td.dataset.overflowReady = "1";
    if (td.querySelector(".pipe")) return;
    const clipped = td.scrollWidth > td.clientWidth + 1
      || [...td.querySelectorAll("code, .cell-ellipsis")].some((el) => el.scrollWidth > el.clientWidth + 1);
    if (!clipped || td.hasAttribute("title")) return;
    const text = td.innerText.replace(/\s+/g, " ").trim();
    if (text && text !== "—") td.title = text;
  }, true);
}

/** Row click → detail hash routes. */
export function bindEntityTableClicks(root) {
  bindTableOverflowTips(root);
  root.querySelectorAll("tr.entity-row[data-entity=endpoint]").forEach((tr) => {
    tr.addEventListener("click", (ev) => {
      if (ev.target.closest("a")) return;
      navigate("endpoints", { route: tr.dataset.route });
    });
  });
  root.querySelectorAll("tr.entity-row[data-entity=domain]").forEach((tr) => {
    tr.addEventListener("click", (ev) => {
      if (ev.target.closest("a")) return;
      navigate("domains", { name: tr.dataset.name });
    });
  });
  root.querySelectorAll("tr.entity-row[data-entity=instance]").forEach((tr) => {
    tr.addEventListener("click", () => navigate("instances", { id: tr.dataset.id }));
  });
}

// —— Detail layer blocks ——

export function layerDetailOc(oc) {
  if (!oc) return "";
  return `
    <div class="detail-block">
      <h3>Output Cache</h3>
      <div class="kv">
        <span title="${esc(METRIC_TITLES.outputCacheHits)}">Hits</span><span>${num(oc.hits)}</span>
        <span title="${esc(METRIC_TITLES.outputCacheMisses)}">Misses</span><span>${num(oc.misses)}</span>
        <span title="${esc(METRIC_TITLES.outputCacheBypass)}">Bypass</span><span>${num(oc.bypass)}</span>
        <span title="${esc(METRIC_TITLES.outputCacheOff)}">Off</span><span>${num(oc.off)}</span>
        <span title="${esc(METRIC_TITLES.ocLayerN)}">Layer n</span><span>${num(oc.layerSampleSize)}</span>
        <span title="${esc(METRIC_TITLES.outputCacheHitShare)}">OC hit %</span><span>${pct(oc.hitShare, oc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.ocMissShare)}">OC miss %</span><span>${pct(oc.missShare, oc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.outputCacheBypassShare)}">OC bypass %</span><span>${pct(oc.bypassShare, oc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.outputCacheOffShare)}">OC off %</span><span>${pct(oc.offShare, oc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.outputCacheHitRate)}">OC hit rate</span><span>${pct(oc.hitRate, oc.lowSample, "layer")}</span>
        <span title="${esc(METRIC_TITLES.ocMissRate)}">OC miss rate</span><span>${pct(oc.missRate, oc.lowSample, "layer")}</span>
      </div>
    </div>`;
}

export function layerDetailFc(fc) {
  if (!fc) return "";
  return `
    <div class="detail-block">
      <h3>data cache</h3>
      <div class="kv">
        <span title="${esc(METRIC_TITLES.dataCacheHits)}">Hits</span><span>${num(fc.hits)}</span>
        <span title="${esc(METRIC_TITLES.dataCacheMisses)}">Misses</span><span>${num(fc.misses)}</span>
        <span title="${esc(METRIC_TITLES.stale)}">Stale</span><span>${num(fc.stale)}</span>
        <span title="${esc(METRIC_TITLES.dataCacheBypass)}">Bypass</span><span>${num(fc.bypass)}</span>
        <span title="${esc(METRIC_TITLES.factory)}">Factory runs</span><span>${num(fc.factoryRuns)}</span>
        <span title="${esc(METRIC_TITLES.factoryFailures)}">FAFC</span><span>${num(fc.factoryFailures)}</span>
        <span title="${esc(METRIC_TITLES.dcLayerN)}">Layer n</span><span>${num(fc.layerSampleSize)}</span>
        <span title="${esc(METRIC_TITLES.dataCacheHitShare)}">DC hit %</span><span>${pct(fc.hitShare, fc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.dcMissShare)}">DC miss %</span><span>${pct(fc.missShare, fc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.factoryShare)}">FA run %</span><span>${pct(factoryShareOf(fc), fc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.staleShare)}">DC stale %</span><span>${pct(fc.staleShare, fc.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.dataCacheHitRate)}">DC hit rate</span><span>${pct(fc.hitRate, fc.lowSample, "layer")}</span>
        <span title="${esc(METRIC_TITLES.dcMissRate)}">DC miss rate</span><span>${pct(fc.missRate, fc.lowSample, "layer")}</span>
        <span title="${esc(METRIC_TITLES.staleRate)}">Stale rate</span><span>${pct(fc.staleRate, fc.lowSample, "layer")}</span>
      </div>
    </div>`;
}

const TIP_TRACK_LATENCY =
  "N/A — no factory duration samples. Enable Cache:Admin:TrackLatency on the app instance (and generate factory runs).";
const TIP_TRACK_SIZE =
  "N/A — no result-size samples. Enable Cache:Admin:TrackResultSize (cheap types only: string, bytes, seekable stream).";

/** N/A with tooltip when a tracking channel has no samples. */
function naTracking(tip) {
  return `<span class="na-tracking" title="${esc(tip)}">N/A</span>`;
}

/** FAD cell (avg factory duration ms). No title — header carries the tip. */
export function fadCell(impact) {
  const hasDuration = (impact?.factoryDurationCount || 0) > 0;
  if (!hasDuration || impact?.avgFactoryDurationMs == null) return "—";
  const ms = Number(impact.avgFactoryDurationMs);
  if (!Number.isFinite(ms)) return "—";
  return `${esc(String(Math.round(ms * 10) / 10))} ms`;
}

/** Cache impact KPIs (Console-derived from raw v2 + factory duration/size). */
export function impactDetailHtml(impact, windowLabel) {
  if (!impact) {
    return `
    <div class="detail-block">
      <h3>Cache impact</h3>
      <p class="muted">No impact data yet for this time range.</p>
    </div>`;
  }
  const win = windowLabel ? ` · ${esc(windowLabel)}` : "";
  const hasDuration = (impact.factoryDurationCount || 0) > 0;
  const hasSize = (impact.factoryResultSizeCount || 0) > 0;
  const avgDur = hasDuration && impact.avgFactoryDurationMs != null
    ? `${esc(String(Math.round(impact.avgFactoryDurationMs * 10) / 10))} ms`
    : naTracking(TIP_TRACK_LATENCY);
  const timeSaved = hasDuration && impact.estFactoryTimeSavedMs != null
    ? fmtDurationMs(impact.estFactoryTimeSavedMs)
    : naTracking(TIP_TRACK_LATENCY);
  const tsr = hasDuration && impact.timeSavedRatio != null
    ? pct(impact.timeSavedRatio)
    : naTracking(TIP_TRACK_LATENCY);
  const avgSize = hasSize && impact.avgFactoryResultSizeBytes != null
    ? fmtBytes(impact.avgFactoryResultSizeBytes)
    : naTracking(TIP_TRACK_SIZE);
  const offload = hasSize && impact.estPayloadOffloadBytes != null
    ? fmtBytes(impact.estPayloadOffloadBytes)
    : naTracking(TIP_TRACK_SIZE);

  return `
    <div class="detail-block">
      <h3>Cache impact${win ? `<span class="badge">${win.replace(/^ · /, "")}</span>` : ""}</h3>
      <div class="kv">
        <span title="${esc(METRIC_TITLES.factoryAvoidance)}">Factory avoidance</span><span>${pct(impact.factoryAvoidance, impact.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.factoryShare)}">FA run %</span><span>${pct(impact.factoryShare, impact.lowRequestSample, "request")}</span>
        <span title="${esc(METRIC_TITLES.avgFactoryDuration)}">FAD</span><span>${avgDur}</span>
        <span title="${esc(METRIC_TITLES.estTimeSaved)}">EFTS</span><span>${timeSaved}</span>
        <span title="${esc(METRIC_TITLES.timeSavedRatio)}">Time-saved ratio</span><span>${tsr}</span>
        <span title="${esc(METRIC_TITLES.avgResultSize)}">Avg result size</span><span>${avgSize}</span>
        <span title="${esc(METRIC_TITLES.payloadOffload)}">Est. payload offload</span><span>${offload}</span>
        <span title="${esc(METRIC_TITLES.cacheBenefit)}">Benefit</span><span>${impactBandLabel(impact.benefit, { html: true })}</span>
        <span title="${esc(METRIC_TITLES.cacheCandidate)}">Candidate</span><span>${impactBandLabel(impact.candidate, { html: true })}</span>
        <span title="${esc(METRIC_TITLES.durationSamples)}">Duration samples</span><span>${num(impact.factoryDurationCount)}</span>
        <span title="${esc(METRIC_TITLES.sizeSamples)}">Size samples</span><span>${num(impact.factoryResultSizeCount)}</span>
      </div>
    </div>`;
}

function fmtBytes(n) {
  if (n == null || Number.isNaN(n)) return "—";
  const v = Number(n);
  if (v < 1024) return `${Math.round(v)} B`;
  if (v < 1024 * 1024) return `${(v / 1024).toFixed(1)} KB`;
  return `${(v / (1024 * 1024)).toFixed(2)} MB`;
}

/**
 * Detail / Overview KPI strip: FAFC + FAD + EFTS (+ Benefit/Candidate on detail).
 * @param {object|null|undefined} impact
 * @param {{ factoryFailures?: number|null }|null|undefined} [fc]
 * @param {{ includeBands?: boolean }} [opts] default true (domain/endpoint detail)
 */
export function impactKpiRowHtml(impact, fc = null, opts = {}) {
  const includeBands = opts.includeBands !== false;
  const hasDuration = (impact?.factoryDurationCount || 0) > 0;
  const timeSaved = impact && hasDuration && impact.estFactoryTimeSavedMs != null
    ? fmtDurationMs(impact.estFactoryTimeSavedMs)
    : (impact ? naTracking(TIP_TRACK_LATENCY) : "—");
  const fad = impact ? fadCell(impact) : "—";
  const fadDisplay = fad === "—" && impact
    ? naTracking(TIP_TRACK_LATENCY)
    : fad;
  const fafc = num(fc?.factoryFailures ?? 0);
  const bands = includeBands && impact
    ? `
        <div class="kpi"${tipAttrSafe("cacheBenefit")}><div class="label">Benefit</div><div class="value" style="font-size:1rem">${impactBandLabel(impact.benefit, { html: true })}</div></div>
        <div class="kpi"${tipAttrSafe("cacheCandidate")}><div class="label">Candidate</div><div class="value" style="font-size:1rem">${impactBandLabel(impact.candidate, { html: true })}</div></div>`
    : "";
  return `
        <div class="kpi"${tipAttrSafe("factoryFailures")}><div class="label">FAFC</div><div class="value">${fafc}</div></div>
        <div class="kpi"${tipAttrSafe("avgFactoryDuration")}><div class="label">FAD</div><div class="value" style="font-size:1rem">${fadDisplay}</div></div>
        <div class="kpi"${tipAttrSafe("estTimeSaved")}><div class="label">EFTS</div><div class="value" style="font-size:1rem">${timeSaved}</div></div>${bands}`;
}

function tipAttrSafe(key) {
  const t = METRIC_TITLES[key];
  return t ? ` title="${esc(t)}"` : "";
}


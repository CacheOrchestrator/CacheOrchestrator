/**
 * Shared helpers used by multiple Admin SPA page modules.
 */

import { api } from "./api.js";
import { navigate } from "./router.js";
import { emptyStateHtml } from "./tables.js";
import {
  appendMetricsRangeParams,
  setMetricsCapability,
} from "./time-range.js";

// Only show a single version when every responding instance agrees. The first answer supplies the
// settings shown as effective, so differences in the main settings are reported next to it.
export function domainVersions(fan) {
  const snapshots = (fan.results || []).filter(r => r.succeeded && r.domainVersions);
  const versions = new Map();
  for (const domain of fan.data || []) {
    const rows = snapshots.map(r => [r.instanceId, Object.hasOwn(r.domainVersions, domain.name)
      ? r.domainVersions[domain.name] : null]);
    const drift = new Set(rows.map(([, version]) => version)).size > 1;
    const settings = snapshots
      .filter(r => r.domainSettings && Object.hasOwn(r.domainSettings, domain.name))
      .map(r => [r.instanceId, r.domainSettings[domain.name]]);
    const settingsDrift = new Set(settings.map(([, text]) => text)).size > 1
      ? settings.map(([id, text]) => id + ": " + text).join(" | ") : undefined;
    versions.set(domain.name, drift ? {
      version: "Version mismatch",
      versionDrift: rows.map(([id, version]) => id + " = " + (version || "missing")).join(", "),
      versionIsRuntimeOverride: false,
      settingsDrift,
    } : { version: domain.version, versionIsRuntimeOverride: domain.versionIsRuntimeOverride, settingsDrift });
  }
  return versions;
}

export function bindGotoHints(root) {
  (root || document).querySelectorAll("[data-goto-hints]").forEach((el) => {
    if (el.dataset.boundHints === "1") return;
    el.dataset.boundHints = "1";
    const go = (ev) => {
      ev.preventDefault();
      navigate("hints");
    };
    el.addEventListener("click", go);
    el.addEventListener("keydown", (ev) => {
      if (ev.key === "Enter" || ev.key === " ") go(ev);
    });
  });
}

/**
 * Prometheus window stats (only source of traffic counters).
 * Returns null when Metrics store is not usable.
 */
export async function fetchWindowStatsIfNeeded(domainsCsv) {
  try {
    const q = appendMetricsRangeParams(new URLSearchParams());
    if (domainsCsv) q.set("domains", domainsCsv);
    const w = await api("/api/stats/window?" + q.toString());
    if (w?.status === "Connected") {
      setMetricsCapability("connected");
      return w;
    }
    if (w?.status === "Disconnected") setMetricsCapability("disconnected");
    else if (w?.status === "NotConfigured") setMetricsCapability("not_configured");
    return w;
  } catch {
    setMetricsCapability("disconnected");
    return null;
  }
}

// Assign each observed scrape label once. An exclusive label can disambiguate a
// chain such as a -> b, b -> c, regardless of which naming scheme was scraped.
function assignMetricsLabels(instances, totals) {
  const owners = new Map();
  for (const target of instances) {
    for (const id of new Set([target.id, target.reportedInstanceId])) {
      if (!id || !totals.has(id)) continue;
      if (!owners.has(id)) owners.set(id, new Set());
      owners.get(id).add(target);
    }
  }

  const assigned = new Map();
  while (owners.size) {
    const exclusive = new Map();
    for (const [id, candidates] of owners) {
      if (candidates.size !== 1) continue;
      const [target] = candidates;
      exclusive.set(target, exclusive.has(target) ? null : id);
    }
    if (!exclusive.size) break;
    for (const [target, id] of exclusive) {
      assigned.set(target, id);
      for (const [label, candidates] of owners) {
        candidates.delete(target);
        if (!candidates.size) owners.delete(label);
      }
    }
  }
  for (const candidates of owners.values()) {
    for (const target of candidates) assigned.set(target, null);
  }

  const used = new Set(assigned.values());
  return instances.map((target) => {
    const metricsId = assigned.has(target) ? assigned.get(target) : target.id;
    const metricsAmbiguous = metricsId === null || [target.id, target.reportedInstanceId]
      .some(id => id && totals.has(id) && !used.has(id));
    const requests = metricsId === null ? null : (totals.get(metricsId) ?? 0);
    return { ...target, metricsId, metricsAmbiguous, requests };
  });
}

/**
 * Attach Prometheus window request totals to instance health rows.
 * Matches Console instance id or reportedInstanceId to scrape label instance_id.
 * @returns {Array} instances with requests set (number) or null when metrics offline
 */
export function withWindowInstanceTraffic(instances, windowStats) {
  const list = instances || [];
  const promOk = windowStats?.status === "Connected";
  if (!promOk) {
    return list.map((i) => ({ ...i, requests: null }));
  }
  if (Array.isArray(windowStats.instanceTotals)) {
    const totals = new Map(windowStats.instanceTotals.map((r) => [r.instanceId, r.requests]));
    return assignMetricsLabels(list, totals);
  }
  const map = new Map();
  /** @type {Set<string>} */
  const fromDomain = new Set();
  const add = (id, n) => {
    if (!id) return;
    map.set(id, (map.get(id) || 0) + (n || 0));
  };
  for (const d of windowStats.domains || []) {
    for (const bi of d.byInstance || []) {
      if (!bi.instanceId) continue;
      add(bi.instanceId, bi.requests);
      fromDomain.add(bi.instanceId);
    }
    if (d.instanceId) {
      add(d.instanceId, d.requests);
      fromDomain.add(d.instanceId);
    }
  }
  // Endpoints only for instances that had no domain by-instance rows (avoid double-count).
  for (const e of windowStats.endpoints || []) {
    for (const bi of e.byInstance || []) {
      if (bi.instanceId && !fromDomain.has(bi.instanceId)) {
        add(bi.instanceId, bi.requests);
      }
    }
  }
  return assignMetricsLabels(list, map);
}

/**
 * Rows for a single instance from window stats (domains / endpoints).
 * Matches Console id or reported scrape id against byInstance.instanceId.
 */
export function sliceWindowStatsForInstance(windowStats, instanceId, reportedId) {
  const totals = windowStats?.instanceTotals;
  const total = totals?.find((r) => r.instanceId === instanceId)
    ?? (reportedId && totals?.find((r) => r.instanceId === reportedId));
  const ids = new Set(total ? [total.instanceId] : [instanceId, reportedId].filter(Boolean));
  const match = (id) => id && ids.has(id);
  const domainsOnInst = [];
  const endpointsOnInst = [];
  if (windowStats?.status !== "Connected") {
    return { domains: domainsOnInst, endpoints: endpointsOnInst };
  }
  for (const d of windowStats.domains || []) {
    const bi = (d.byInstance || []).find((x) => match(x.instanceId));
    if (bi) domainsOnInst.push({ ...bi, name: d.name, version: bi.version || d.version });
    else if (match(d.instanceId)) domainsOnInst.push(d);
  }
  for (const e of windowStats.endpoints || []) {
    const bi = (e.byInstance || []).find((x) => match(x.instanceId));
    if (bi) {
      endpointsOnInst.push({
        ...bi,
        route: e.route || bi.route,
        configuredDomain: e.configuredDomain || bi.configuredDomain,
      });
    } else if (match(e.instanceId)) {
      endpointsOnInst.push(e);
    }
  }
  return {
    domains: domainsOnInst,
    endpoints: endpointsOnInst,
    requests: total?.requests,
    pipeline: total?.pipeline ?? aggregatePipelineFromStatsRows(domainsOnInst),
  };
}

/**
 * Combine classified request shares, weighted by each row's request count.
 * Operation totals can exceed the number of HTTP requests.
 */
export function aggregatePipelineFromStatsRows(rows) {
  const sums = { outputCacheHitShare: 0, dataCacheHitShare: 0, staleShare: 0, factoryShare: 0, otherShare: 0 };
  let requests = 0;
  for (const row of rows || []) {
    const n = Number(row.requests) || 0;
    if (!row.pipeline || n <= 0) continue;
    requests += n;
    for (const key of Object.keys(sums)) sums[key] += n * (row.pipeline[key] ?? 0);
  }
  if (!requests) return null;
  for (const key of Object.keys(sums)) sums[key] /= requests;
  return sums;
}

export function metricsRequiredEmpty(detail) {
  return emptyStateHtml("metrics-config", {
    title: "Metrics not connected",
    detail: detail
      || "Set AdminConsole:Metrics (Enabled, Provider, BaseUrl) to enable statistics.",
    actions: [
      { label: "Refresh", onclick: "window.__adminRefresh && window.__adminRefresh()" },
      { label: "Instances", href: "#/instances" },
    ],
  });
}

/** KPI color: green only when every configured instance is healthy. */
export function instancesUpClass(o) {
  const total = (o.instances || []).length
    || ((o.healthyCount || 0) + (o.degradedCount || 0) + (o.downCount || 0));
  const up = o.healthyCount ?? 0;
  const down = o.downCount ?? 0;
  const deg = o.degradedCount ?? 0;
  if (total === 0 || down > 0 || up < total) return "status-Down";
  if (deg > 0) return "status-Degraded";
  return "status-Healthy";
}

/** Truncate long probe errors (e.g. accidental HTML bodies) for the Operations table. */
export function shortError(msg) {
  const s = String(msg || "").replace(/\s+/g, " ").trim();
  if (s.length <= 120) return s;
  return s.slice(0, 117) + "…";
}

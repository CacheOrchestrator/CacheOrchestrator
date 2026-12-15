// node --experimental-vm-modules --test tests/CacheOrchestrator.AdminConsole.UnitTests/navigation.test.mjs
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

async function setup(metricsPanel, instanceDetail = false) {
  const root = {};
  const writes = [];
  let rejectWrite;
  let submit;
  const elements = { "#opAction": { value: "invalidate", addEventListener() {} },
    "#opActionPanel": {}, "#opDomain": { value: "catalog" }, "#opModeUsed": {}, "#opResult": {},
    "#opForm button[type=submit]": {},
    "#opForm": { addEventListener(event, callback) { if (event === "submit") submit = callback; } } };
  const location = {};
  const context = vm.createContext({ location, URLSearchParams, console, queueMicrotask,
    document: { querySelectorAll: () => [], createElement: () => ({}) } });
  let release;
  const delayed = new Promise(resolve => { release = resolve; });
  let calls = 0;
  const mocks = {
    api(url, options) {
      if (url === "/api/metrics/status") return { status: "Connected" };
      if (url.startsWith("/api/metrics/series") && metricsPanel?.offline) throw new Error("Offline");
      if (url.startsWith("/api/metrics/series")) return { range: "1h", panels: [metricsPanel] };
      if (url === "/api/invalidate" || url === "/api/domains/catalog/version") {
        writes.push(JSON.parse(options.body));
        return new Promise((_, reject) => { rejectWrite = reject; });
      }
      return url === "/api/distribution" && ++calls === 1 ? delayed : Promise.resolve({});
    },
    main: () => root, $: key => elements[key], esc: String, shortError: String,
    appendMetricsRangeParams() {}, setMetricsCapability() {},
    setLiveChromeMode() {}, refreshHeader() {}, mainHasContent: () => true,
    bindEmptyStateActions() {}, emptyStateHtml: () => "error",
    renderOverview() { root.innerHTML = "overview"; },
    renderDomainsList() {}, renderDomainDetail() {}, renderEndpointsList() {}, renderEndpointDetail() {},
    renderHintsPage() {}, renderInstancesList() {}, renderInstanceDetail() {}, renderLive() {},
    bindChartExpand() {}, CARD_CHART_HEIGHT: 200, CARD_CHART_WIDTH: 640,
    lineChartHtml: () => "empty axes", refreshOpenChartModal() {}, updateChartInPlace() {},
    seriesHasSamples: series => !!series?.length, beginPageLoad() {}, paintPage() {},
    applyButtonHtml() {}, bindMultiSelects() {}, csvParamFromSelection() {}, multiSelectHtml() {},
    parseCsvParam() {}, readMultiSelect() {}, METRIC_TITLES: {}, num: String, pct: String,
    currentNavigation: () => () => true, navigate() {}, setBreadcrumb() {}, setNavActive() {},
    chartWindow: () => ({ range: "1h" }), getMetricsQueryArgs: () => ({}), getPromRange() {}, setFromSelectValue() {},
    renderMetrics() {}, renderSettingsPage() {},
    formatLatencyMs: String, formatUptime: String, noDataHtml: () => "", pipelinePanelHtml: () => "",
    tipAttr: () => "", severityStack: () => "", DOMAIN_SORT_OPTS: [], EP_SORT_OPTS: [], INST_SORT_OPTS: [],
    filterInstancesBySearch() {}, inlineSortSelectHtml() {}, sortDomains() {}, sortEndpoints() {}, sortInstances() {},
    sortSelectHtml() {}, bindEntityTableClicks() {}, connectivityBanner() {}, domainTableHtml() {},
    endpointTableHtml() {}, instanceTableHtml() {}, formatMetricsProvider() {}, mountDetailMetrics() {}
  };
  const fake = new vm.SyntheticModule(Object.keys(mocks), function () {
    for (const [key, value] of Object.entries(mocks)) this.setExport(key, value);
  }, { context });
  const modules = new Map();
  function load(name) {
    if (!["./views.js", "./views-operations.js", "./router.js", "./views-shared.js"].includes(name)) return fake;
    if (!modules.has(name)) {
      const file = new URL("../../src/CacheOrchestrator.AdminConsole/wwwroot/js/" + name, import.meta.url);
      modules.set(name, new vm.SourceTextModule(readFileSync(file, "utf8"), { context }));
    }
    return modules.get(name);
  }
  if (metricsPanel || instanceDetail) {
    const moduleName = instanceDetail ? "views-instances.js" : "views-metrics.js";
    const file = new URL("../../src/CacheOrchestrator.AdminConsole/wwwroot/js/" + moduleName, import.meta.url);
    const view = new vm.SourceTextModule(readFileSync(file, "utf8"), { context });
    await view.link(name => instanceDetail && name === "./views-shared.js" ? load(name) : fake);
    await view.evaluate();
    return view.namespace;
  }
  const views = load("./views.js");
  await views.link(name => name === "./views-shared.js" ? fake : load(name));
  await views.evaluate();
  function visit(path, soft = false) {
    location.hash = "#/" + path;
    return views.namespace.route({ soft });
  }
  const shared = load("./views-shared.js");
  await shared.link(load);
  await shared.evaluate();
  return { root, release, visit, shared: shared.namespace, elements, writes,
    get submit() { return submit; }, failWrite(error = new Error("late write")) { rejectWrite(error); } };
}

for (const next of ["operations?domain=products", "overview"]) {
  for (const error of [false, true]) {
    test("late operations " + (error ? "error" : "success") + " after " + next, async () => {
      const { root, visit, release } = await setup();
      const pending = visit("operations?domain=catalog");
      await visit(next);
      if (next === "overview") assert.equal(root.innerHTML, "overview");
      else {
        assert.match(root.innerHTML, /value="products" selected/);
        root.innerHTML += "edited";
        await visit(next, true);
      }
      const current = root.innerHTML;
      release(error ? { get recommendedMode() { throw new Error("late"); } } : {});
      await pending;
      assert.equal(root.innerHTML, current);
    });
  }
}

test("a soft refresh preserves an in-flight operations render", async () => {
  const { root, visit, release } = await setup();
  const first = visit("operations?domain=catalog");
  await visit("operations?domain=catalog", true);
  release({});
  await first;
  assert.match(root.innerHTML, /value="catalog" selected/);
  await visit("operations?domain=products");
  assert.match(root.innerHTML, /value="products" selected/);
});

test("Run accepts a single pending operation and unlocks after failure", async () => {
  const ui = await setup();
  ui.release({});
  await ui.visit("operations?domain=catalog");
  const pending = ui.submit({ preventDefault() {} });
  assert.equal(ui.elements["#opForm button[type=submit]"].disabled, true);
  await ui.submit({ preventDefault() {} });
  assert.equal(ui.writes.length, 1);
  ui.failWrite();
  await pending;
  assert.equal(ui.elements["#opForm button[type=submit]"].disabled, false);
});

test("a partial version change shows the applied stamp and pending recovery", async () => {
  const ui = await setup();
  ui.release({});
  await ui.visit("operations?domain=catalog");
  ui.elements["#opAction"].value = "version";
  ui.elements["#opVersion"] = { value: "" };
  ui.elements["#opWriteAlert"] = {};
  const pending = ui.submit({ preventDefault() {} });
  ui.failWrite({ status: 409, body: {
    outcome: "partialFailure", data: { effective: { version: "rt-123" } },
    warning: "Invalidate the domain", results: [{ instanceId: "a", succeeded: false, error: "Observer timed out" }]
  } });
  await pending;
  assert.deepEqual(ui.writes, [{ version: null }]);
  assert.match(ui.elements["#opModeUsed"].innerHTML, /Applied version <code>rt-123/);
  assert.match(ui.elements["#opWriteAlert"].innerHTML, /Invalidate the domain/);
  assert.match(ui.elements["#opWriteAlert"].innerHTML, /Observer timed out/);
});

test("a late failed operation and an old form cannot affect a new target", async () => {
  const ui = await setup();
  ui.release({});
  await ui.visit("operations?domain=catalog");
  const oldSubmit = ui.submit;
  const event = { preventDefault() {} };
  const pendingWrite = oldSubmit(event);
  await ui.visit("operations?domain=products");
  ui.elements["#opDomain"].value = "products";
  ui.elements["#opModeUsed"].textContent = "edited";
  await oldSubmit(event);
  ui.failWrite();
  await pendingWrite;
  assert.deepEqual(ui.writes, [{ scope: "domain", domain: "catalog" }]);
  assert.equal(ui.elements["#opModeUsed"].textContent, "edited");
});

test("instance diagnostics distinguish disabled, enabled and unreported settings without metrics", async () => {
  const view = await setup(null, true);
  for (const [inst, expected] of [
    [{ emitDiagnosticsHeaders: false }, "Not emitted"],
    [{ emitDiagnosticsHeaders: true }, "Enabled"],
    [{}, "Unknown"],
    [{ emitDiagnosticsHeaders: null }, "Unknown"],
  ]) {
    const html = view.instanceDetailHeadHtml("a", inst, {}, "Healthy", "");
    assert.match(html, /X-CacheOrchestrator/);
    assert.ok(html.includes(">" + expected + "</div>"));
    assert.match(html, />Healthy<\/div>/);
  }
});

test("instance pipeline weights requests independently of reads and factory runs", async () => {
  const { shared } = await setup();
  const pipeline = shared.aggregatePipelineFromStatsRows([
    { requests: 1, dataCache: { hits: 1, factoryRuns: 2 }, pipeline: { factoryShare: 1 } },
    { requests: 3, dataCache: { hits: 6 }, pipeline: { dataCacheHitShare: 1 } }
  ]);
  assert.equal(pipeline.factoryShare, 0.25);
  assert.equal(pipeline.dataCacheHitShare, 0.75);
  assert.equal(pipeline.otherShare, 0);
});

test("instance totals include unresolved traffic with a different reported id", async () => {
  const { shared } = await setup();
  const data = {
    status: "Connected",
    domains: [{ name: "pages", byInstance: [{ instanceId: "a", requests: 1, pipeline: { outputCacheHitShare: 1 } }] }],
    instanceTotals: [{ instanceId: "a", requests: 2, pipeline: { outputCacheHitShare: 0.5 } }]
  };
  const rows = shared.withWindowInstanceTraffic([{ id: "local", reportedInstanceId: "a" }], data);
  assert.equal(rows[0].requests, 2);
  const detail = shared.sliceWindowStatsForInstance(data, "local", "a");
  assert.equal(detail.requests, 2);
  assert.equal(detail.pipeline.outputCacheHitShare, 0.5);
  assert.equal(detail.domains.length, 1);
});

test("overlapping configured and reported ids cannot reuse a series", async () => {
  const { shared } = await setup();
  const targets = [{ id: "a", reportedInstanceId: "b" }, { id: "b", reportedInstanceId: "c" }];
  for (const labels of [["a", "b"], ["b", "c"]]) {
    const data = {
      status: "Connected",
      instanceTotals: labels.map((instanceId, i) => ({ instanceId, requests: i ? 5 : 2 }))
    };
    for (const list of [targets, [...targets].reverse()]) {
      const rows = shared.withWindowInstanceTraffic(list, data);
      assert.equal(rows.reduce((n, r) => n + r.requests, 0), 7);
      targets.forEach((target, i) => {
        const row = rows.find((x) => x.id === target.id);
        assert.equal(row.metricsId, labels[i]);
        const detail = shared.sliceWindowStatsForInstance(data, row.metricsId);
        assert.equal(detail.requests, row.requests);
      });
    }
  }
});

test("a shared label without identifying evidence stays ambiguous", async () => {
  const { shared } = await setup();
  const targets = [{ id: "a", reportedInstanceId: "b" }, { id: "b", reportedInstanceId: "c" }];
  const data = { status: "Connected", instanceTotals: [{ instanceId: "b", requests: 5 }] };
  for (const row of shared.withWindowInstanceTraffic(targets, data)) {
    assert.equal(row.metricsAmbiguous, true);
    assert.equal(row.requests, null);
    assert.equal(row.metricsId, null);
  }
});

test("domain overlay detects different or missing versions", async () => {
  const { shared } = await setup();
  const fan = { data: [{ name: "catalog", version: "a" }], results: [
    { instanceId: "one", succeeded: true, domainVersions: { catalog: "a" } },
    { instanceId: "two", succeeded: true, domainVersions: { catalog: "b" } },
  ] };
  const current = () => shared.domainVersions(fan).get("catalog");
  assert.match(current().versionDrift, /one = a, two = b/);
  delete fan.results[1].domainVersions.catalog;
  assert.match(current().versionDrift, /two = missing/);
  fan.results[1].domainVersions.catalog = "a";
  assert.equal(current().version, "a");
});

test("overview labels failed requests and keeps previous charts during a refresh", async () => {
  const metrics = await setup({ offline: true });
  assert.match(await metrics.metricsOverviewSectionHtml(), /Charts unavailable.*Offline/);
  const warning = {};
  const mountEl = { querySelector: key => key === ".metrics-grid" ? {} : warning };
  assert.equal(await metrics.metricsOverviewSectionHtml({ soft: true, mountEl }), null);
  assert.match(warning.textContent, /previous data.*Offline/);
});

test("chart distinguishes an empty series from a failed query on first paint", async () => {
  const panel = { id: "request_rate", series: [], title: "Requests", unit: "rate" };
  const metrics = await setup(panel);
  const empty = await metrics.metricsOverviewSectionHtml();
  assert.match(empty, /empty axes/);
  panel.warning = "Invalid Prometheus sample or timestamp.";
  panel.queryFailed = true;
  const failed = await metrics.metricsOverviewSectionHtml();
  assert.ok(failed.includes(panel.warning));
  assert.doesNotMatch(failed, /empty axes/);
  assert.doesNotMatch(empty, /chart-warn/);
});

test("chart refresh shows a failed query and clears the warning on recovery", async () => {
  const panel = { id: "request_rate", series: [], title: "Requests", unit: "rate", warning: "partial response" };
  const metrics = await setup(panel);
  let warning;
  panel.queryFailed = true;
  const host = { hasChildNodes: () => false };
  const card = {
    querySelector: key => key === ".chart-warn" ? warning : host,
    appendChild(node) { warning = node; node.remove = () => { warning = null; }; }
  };
  const grid = { querySelector: () => card };
  const mountEl = { querySelector: key => key === ".metrics-grid" ? grid : { dataset: { metricsWindow: "rel:1h" } } };
  const refresh = () => metrics.metricsOverviewSectionHtml({ soft: true, mountEl });
  assert.equal(await refresh(), null);
  assert.equal(warning?.textContent, "partial response");
  assert.equal(host.hidden, true);
  panel.queryFailed = false;
  panel.warning = null;
  await refresh();
  assert.equal(warning, null);
  assert.equal(host.hidden, false);
});

// Exercise the real chart modal and detail loader together.
async function detailCharts() {
  let click, mount, backdrop, respond;
  const host = { querySelector: () => null };
  const stats = {};
  const root = { addEventListener(_, callback) { click = callback; } };
  const document = {
    body: { appendChild(node) { backdrop = node; }, classList: { add() {} } },
    createElement: () => ({
      addEventListener() {},
      querySelector: key => key === "[data-modal-chart]" ? host : key === "[data-chart-series-stats]" ? stats : null
    }),
    getElementById: key => key === "chartModalBackdrop" ? backdrop : mount,
    addEventListener() {}
  };
  const context = vm.createContext({ document, URLSearchParams, console });
  const mocks = {
    api: url => url.endsWith("/status") ? { status: "Connected" } : respond(),
    main: () => root, $() {}, esc: String, appendMetricsRangeParams: q => q,
    beginPageLoad() {}, mainHasContent() {}, paintPage() {}, applyButtonHtml() {}, bindMultiSelects() {},
    csvParamFromSelection() {}, multiSelectHtml() {}, parseCsvParam() {}, readMultiSelect() {},
    METRIC_TITLES: {}, num: String, pct: String, currentNavigation: () => () => true,
    navigate() {}, setBreadcrumb() {}, setNavActive() {}, bindEmptyStateActions() {}, emptyStateHtml() {},
    chartWindow: () => ({ range: "1h", tMin: 0, tMax: 3600 }), getMetricsQueryArgs: () => ({}),
    getPromRange() {}, setFromSelectValue() {}, setMetricsCapability() {}
  };
  const fake = new vm.SyntheticModule(Object.keys(mocks), function () {
    for (const [key, value] of Object.entries(mocks)) this.setExport(key, value);
  }, { context });
  const load = name => new vm.SourceTextModule(readFileSync(
    new URL("../../src/CacheOrchestrator.AdminConsole/wwwroot/js/" + name, import.meta.url), "utf8"), { context });
  const charts = load("charts.js");
  const metrics = load("views-metrics.js");
  await metrics.link(name => name === "./charts.js" ? charts : fake);
  await metrics.evaluate();
  return {
    host, stats, refresh: charts.namespace.refreshOpenChartModal,
    open() { click({ target: { closest: () => ({ getAttribute: () => "request_rate" }) } }); },
    load(domain, wait, failure = false, existingMount) {
      mount = existingMount || { dataset: {}, querySelector: () => null };
      respond = async () => {
        await wait;
        return { status: "Connected", range: "1h", panels: [{
          id: "request_rate", title: "Requests", unit: "rate",
          series: failure ? [] : [{ name: domain, points: [{ t: 10, v: 1 }, { t: 15, v: 2 }] }],
          queryFailed: failure, warning: failure ? "Metrics unavailable" : null
        }] };
      };
      return metrics.namespace.mountDetailMetrics("detail", { scope: "domain", domain });
    }
  };
}

test("a failed panel keeps its previous chart until recovery and never invents initial data", async () => {
  const ui = await detailCharts();
  const chart = { dataset: {}, innerHTML: "", querySelector: () => null, hasChildNodes() { return !!this.innerHTML; } };
  const expand = {};
  let warning;
  const card = {
    querySelector: key => key === "[data-chart-host]" ? chart : key === "[data-chart-expand]" ? expand : warning,
    appendChild(node) {
      warning = node;
      node.remove = () => { warning = null; };
    }
  };
  const grid = { querySelector: () => card };
  const mount = {
    dataset: { metricsReady: "1", metricsWindow: "rel:1h" },
    querySelector: key => key === ".metrics-grid" ? grid : null
  };
  const refresh = failure => ui.load("beta", null, failure, mount);
  await refresh(true);
  assert.equal(chart.hidden, true);
  assert.equal(warning.textContent, "Metrics unavailable");
  await refresh(false);
  const previous = chart.innerHTML;
  assert.match(previous, /chart-wrap/);
  for (let i = 0; i < 2; i++) {
    await refresh(true);
    assert.equal(chart.hidden, false);
    assert.equal(chart.innerHTML, previous);
    assert.equal(expand.hidden, true);
    assert.equal(warning.textContent, "Showing previous data. Metrics unavailable");
  }
  await refresh(false);
  assert.equal(expand.hidden, false);
  assert.equal(warning, null);
});

test("open chart shows failure instead of empty traffic and recovers", async () => {
  const ui = await detailCharts();
  await ui.load("beta");
  ui.open();
  await ui.load("beta", null, true);
  assert.match(ui.host.innerHTML, /Metrics unavailable/);
  assert.doesNotMatch(ui.stats.innerHTML, /No series|beta/);
  await ui.load("beta");
  assert.doesNotMatch(ui.host.innerHTML, /Metrics unavailable/);
  assert.match(ui.stats.innerHTML, /beta/);
});

test("late detail response cannot replace the active domain in an enlarged chart", async () => {
  const ui = await detailCharts();
  let release;
  const old = ui.load("alpha", new Promise(resolve => { release = resolve; }));
  await Promise.resolve();
  await ui.load("beta");
  ui.open();
  release();
  await old;
  ui.refresh();
  assert.match(ui.stats.innerHTML, /beta/);
  assert.doesNotMatch(ui.stats.innerHTML, /alpha/);
});

test("mixed scrape schemes keep exclusive rows and flag the unassigned shared label", async () => {
  const { shared } = await setup();
  const targets = [{ id: "a", reportedInstanceId: "b" }, { id: "b", reportedInstanceId: "c" }];
  const instanceTotals = ["a", "b", "c"].map((instanceId, i) => ({ instanceId, requests: [120, 300, 180][i] }));
  for (const list of [targets, [...targets].reverse()]) {
    const rows = shared.withWindowInstanceTraffic(list, { status: "Connected", instanceTotals });
    assert.equal(rows.find(r => r.id === "a").requests, 120);
    assert.equal(rows.find(r => r.id === "b").requests, 180);
    assert.ok(rows.every(r => r.metricsAmbiguous));
  }
});

// ─── DOM refs ───────────────────────────────────────────────────────────────
const editorOverlay   = document.getElementById('editorOverlay');
const editorMount     = document.getElementById('editorMount');
const editorErrorEl   = document.getElementById('editorError');
const logHintEl       = document.getElementById('logHint');
const responseTitleEl = document.getElementById('responseTitle');
const panelGettingStarted = document.getElementById('panelGettingStarted');
const panelVary       = document.getElementById('panelVary');
const panelPost       = document.getElementById('panelPost');

const PROMOTIONS_URL = '/api/promotions';
const PROMOTIONS_DOMAIN = 'promotions';
const CRUD_URL = '/api/products/42';
const VARY_URL = '/api/vary-demo';
const VARY_DOMAIN = 'vary-demo';
const POST_SEARCH_URL = '/api/demo/search';
const POST_CREATE_URL = '/api/demo/products';
const DEMO_REQUEST_ID_HEADER = 'X-Demo-Request-Id';

const responseLogs = {
    'getting-started': document.getElementById('logGettingStarted'),
    vary: document.getElementById('logVary'),
    post: document.getElementById('logPost'),
};
const responseTitles = {
    'getting-started': 'Getting started responses',
    vary: 'Vary responses',
    post: 'POST identity responses',
};
let activePanelName = 'getting-started';

// ─── Settings editor ────────────────────────────────────────────────────────
const EDITOR_LOAD_TIMEOUT_MS = 5000;
let getEditorContent = () => '';

/** CodeMirror comes from a CDN. Without a connection the settings open in a plain text field. */
async function initEditor(content) {
    let modules = null;
    try {
        modules = await Promise.race([
            Promise.all([
                import('codemirror'),
                import('@codemirror/lang-json'),
                import('@codemirror/theme-one-dark'),
            ]),
            new Promise((_, reject) => setTimeout(() => reject(new Error('timeout')), EDITOR_LOAD_TIMEOUT_MS)),
        ]);
    } catch (err) {
        console.warn('CodeMirror is not available, using a plain text field.', err);
    }

    editorMount.innerHTML = '';
    if (modules) {
        const [{ EditorView, basicSetup }, { json }, { oneDark }] = modules;
        const editor = new EditorView({
            doc: content,
            extensions: [basicSetup, json(), oneDark],
            parent: editorMount,
        });
        getEditorContent = () => editor.state.doc.toString();
        return;
    }

    const plain = document.createElement('textarea');
    plain.className = 'editor-plain';
    plain.spellcheck = false;
    plain.setAttribute('aria-label', 'appsettings.json');
    plain.value = content;
    editorMount.append(plain);
    getEditorContent = () => plain.value;
}

// ─── Layer labels and hints (from the effective settings) ───────────────────
/** @param {{ outputCache, dataCache, edge }} cache */
function layersText({ outputCache, dataCache, edge }) {
    // Providers matter only when a lab moves a layer out of process.
    const showProviders = [outputCache, dataCache].some(layer => layer && layer.provider !== 'InMemory');
    const layer = (name, settings) => {
        if (!settings) return `${name} not used`;
        if (settings.ttlSeconds <= 0) return `${name} off`;
        return `${name} ${settings.ttlSeconds} s` + (showProviders ? ` (${settings.provider})` : '');
    };
    const parts = [layer('Output Cache', outputCache), layer('Data Cache', dataCache)];
    if (edge) parts.unshift(`Edge ${edge.ttlSeconds} s`);
    return parts.join(' · ');
}

function tryText({ outputCache, dataCache, edge }) {
    if (edge) {
        return 'Try: fetch twice. The second is EDGE-HIT. '
            + `Wait ${edge.ttlSeconds + edge.staleSeconds} s and fetch again: the Edge asks the application.`;
    }

    const oc = outputCache.ttlSeconds;
    const dc = dataCache?.ttlSeconds ?? 0;
    const work = dataCache ? 'the database is read again' : 'the endpoint runs again';
    if (oc <= 0) {
        return dc > 0
            ? `Try: fetch twice. The second is DC-HIT. Wait ${dc} s and fetch again: ${work}.`
            : `Every fetch does the work again, because no server cache is on.`;
    }

    const start = 'Try: fetch twice. The second is OC-HIT. ';
    return dc > oc
        ? start + `Wait ${oc} s and fetch again: OC-MISS, but DC-HIT. The database is not read until ${dc} s have passed.`
        : start + `Wait ${oc} s and fetch again: ${work}.`;
}

async function loadEndpoints() {
    const all = await (await fetch('/api/demo/endpoints', { cache: 'no-store' })).json();
    const find = (url) => all.find(e => e.url === url)?.cache;
    const promotions = find(PROMOTIONS_URL);
    const product = find('/api/products/{id:int}');

    document.getElementById('promotionsLayers').textContent = layersText(promotions);
    document.getElementById('promotionsTry').textContent = tryText(promotions);
    document.getElementById('crudLayers').textContent = layersText(product);
    document.getElementById('crudTry').textContent = tryText(product);
    document.getElementById('varyLayers').textContent = layersText(find(VARY_URL));
    document.getElementById('postLayers').textContent = layersText(find(POST_SEARCH_URL));
    document.getElementById('legendEdge').hidden = !promotions.edge;
}

// ─── Panel switch ────────────────────────────────────────────────────────────
function setPanel(name) {
    const panels = [
        { el: panelGettingStarted, key: 'getting-started' },
        { el: panelVary, key: 'vary' },
        { el: panelPost, key: 'post' },
    ];
    for (const p of panels) {
        const on = p.key === name;
        p.el?.classList.toggle('hidden', !on);
        if (p.el) p.el.hidden = !on;
    }

    document.querySelectorAll('.panel-tab').forEach((tab) => {
        const on = tab.dataset.panel === name;
        tab.classList.toggle('active', on);
        tab.setAttribute('aria-selected', on ? 'true' : 'false');
    });

    activePanelName = name;
    for (const [key, log] of Object.entries(responseLogs)) {
        const on = key === name;
        log?.classList.toggle('hidden', !on);
        if (log) {
            log.hidden = !on;
            log.setAttribute('aria-hidden', on ? 'false' : 'true');
        }
    }
    responseTitleEl.textContent = responseTitles[name] || 'Responses';
    updateLogHint();
}

document.querySelectorAll('.panel-tab').forEach((tab) => {
    tab.addEventListener('click', () => setPanel(tab.dataset.panel));
});

// ─── Fetch helpers ───────────────────────────────────────────────────────────
function buildVaryUrl() {
    let url = VARY_URL;
    const extra = document.getElementById('extraQuery').value.trim();
    if (extra) url += (url.includes('?') ? '&' : '?') + extra.replace(/^\?/, '');
    return url;
}

/**
 * Fetch options for playground requests.
 * Default cache: 'no-store' (server OC/DC visible). Checkbox uses cache: 'default' for client max-age demos.
 *
 * @param {'GET'|'PUT'|'POST'} [method]
 * @param {{ disableBrowserCache?: boolean, accept?: string, price?: number, jsonBody?: object }} [opts]
 */
function buildFetchInit(method = 'GET', { disableBrowserCache = true, accept = 'application/json', price, jsonBody } = {}) {
    /** @type {RequestInit} */
    const init = {
        method,
        // Browser fetch cache mode only; server OC/DC still run normally.
        cache: disableBrowserCache ? 'no-store' : 'default',
        headers: {
            Accept: accept,
            [DEMO_REQUEST_ID_HEADER]: crypto.randomUUID(),
        },
    };
    if (method === 'PUT') {
        init.headers = { 'Content-Type': 'application/json', ...init.headers };
        init.body = JSON.stringify({
            name: 'Demo Widget',
            price: Number(price),
        });
    }
    if (method === 'POST' && jsonBody !== undefined) {
        init.headers = { 'Content-Type': 'application/json', ...init.headers };
        init.body = JSON.stringify(jsonBody);
    }
    return init;
}

function readPostSearchBody() {
    const q = document.getElementById('postSearchQ')?.value?.trim() ?? '';
    const sort = document.getElementById('postSearchSort')?.value || 'relevance';
    const pageRaw = Number(document.getElementById('postSearchPage')?.value);
    const page = Number.isFinite(pageRaw) && pageRaw >= 1 ? Math.floor(pageRaw) : 1;
    const pageEl = document.getElementById('postSearchPage');
    if (pageEl) pageEl.value = String(page);
    const uiHint = document.getElementById('postSearchUiHint')?.value ?? '';
    return { q, sort, page, uiHint };
}

/** @returns {number|null} */
function readProductPrice() {
    const el = document.getElementById('productPrice');
    const raw = el?.value?.trim() ?? '';
    const n = Number(raw);
    if (!Number.isFinite(n) || n < 0) {
        alert('Enter a valid non-negative price (e.g. 12.50).');
        el?.focus();
        return null;
    }
    // Keep two-decimal display consistent with typical currency demos.
    el.value = n.toFixed(2);
    return Number(n.toFixed(2));
}

function phaseTag(phase) {
    if (!phase || phase === 'n/a') return '';
    const cls = phase === 'calm' ? 'phase-calm'
              : phase === 'approaching' ? 'phase-apr'
              : phase === 'hold' ? 'phase-hold'
              : '';
    return `<span class="tag ${cls}">${phase}</span>`;
}

function cacheOrchestratorHeaderToken(cacheOrchestratorHeader, name) {
    const m = cacheOrchestratorHeader.match(new RegExp('(?:^|[;\\s])' + name + '=([^;\\s]+)', 'i'));
    return m ? m[1].trim().toLowerCase() : '';
}

function cacheTag(cacheOrchestratorHeader) {
    if (!cacheOrchestratorHeader) return '';

    const oc = cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'oc') || cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'output');
    const dc = cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'dc') || cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'data') || cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'fc');
    const faRun = cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'fa') === 'run'
        || (!!dc && dc !== 'hit');

    if (oc === 'hit') return `<span class="tag hit">OC-HIT</span>`;

    let html = '';
    if (oc === 'miss') {
        html = `<span class="tag miss">OC-MISS</span>`;
    } else if (oc === 'off') {
        html = `<span class="tag off">OC-OFF</span>`;
    } else if (oc === 'bypass') {
        html = `<span class="tag phase-apr">OC-BYPASS</span>`;
    }

    if (dc === 'hit') {
        html += `<span class="tag hit" style="margin-left:4px">DC-HIT</span>`;
    } else if (dc === 'stale') {
        html += `<span class="tag phase-hold" style="margin-left:4px">DC-STALE</span>`;
    } else if (dc === 'off') {
        html += `<span class="tag off" style="margin-left:4px">DC-OFF</span>`;
    } else if (dc === 'bypass') {
        html += `<span class="tag phase-apr" style="margin-left:4px">DC-BYPASS</span>`;
    } else if (dc === 'unresolved') {
        html += `<span class="tag miss" style="margin-left:4px">DC-UNRESOLVED</span>`;
    } else if (dc === 'miss') {
        html += `<span class="tag miss" style="margin-left:4px">DC-MISS</span>`;
    }

    if (faRun) {
        html += `<span class="tag factory" style="margin-left:4px" title="Application/origin work ran">FACTORY</span>`;
    }
    return html;
}

function detectEdgeCache(headers) {
    const cloudflareStatus = (headers.get('cf-cache-status') || '').trim().toUpperCase();
    if (cloudflareStatus) {
        const state = cloudflareStatus === 'HIT'
            ? 'hit'
            : ['STALE', 'UPDATING', 'REVALIDATED'].includes(cloudflareStatus)
                ? 'refresh'
                : 'miss';
        return {
            provider: 'Cloudflare',
            status: cloudflareStatus,
            state,
            isCachedResponse: state !== 'miss',
        };
    }

    const cacheStatus = headers.get('cache-status') || '';
    for (const member of cacheStatus.split(',')) {
        const parts = member.split(';').map(part => part.trim()).filter(Boolean);
        if (parts.length < 2) continue;

        const provider = parts[0].replace(/^"|"$/g, '') || 'Edge';
        const isHit = parts.slice(1).some(part => /^hit(?:=\?1)?$/i.test(part));
        const forwarded = parts.slice(1).find(part => /^fwd=/i.test(part));
        const isRefresh = parts.slice(1).some(part =>
            /^(?:detail=)?"?(?:stale|updating|revalidated)"?$/i.test(part))
            || /^fwd=stale$/i.test(forwarded || '');
        const state = isRefresh ? 'refresh' : (isHit ? 'hit' : 'miss');
        return {
            provider,
            status: parts.slice(1).join('; ').toUpperCase() || 'MISS',
            state,
            isCachedResponse: state !== 'miss',
        };
    }

    return null;
}

function edgeTag(edgeCache) {
    if (!edgeCache) return '';

    const cssClass = edgeCache.state === 'hit'
        ? 'hit'
        : edgeCache.state === 'refresh'
            ? 'refresh'
            : 'miss';
    const label = edgeCache.state === 'hit'
        ? 'EDGE-HIT'
        : edgeCache.state === 'refresh'
            ? 'EDGE-REFRESH'
            : 'EDGE-MISS';
    return `<span class="tag ${cssClass}" title="${escHtml(`${edgeCache.provider} ${edgeCache.status}`)}">${label}</span>`;
}

function escHtml(s) {
    return String(s ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
}

/** One sentence that says which layer answered. Empty when the response does not tell. */
function explainResponse({ isBrowserCache, edgeCache, cacheOrchestratorHeader, url, status, body }) {
    if (url === `PUT ${CRUD_URL}`) {
        if (status === 204) return 'Price saved. Cached product 42 was cleared, so the next fetch reads the new price.';
        return status === 503 && body.includes('"saved":true')
            ? 'Price saved, but clearing the caches did not finish. Old values can remain until they expire.'
            : '';
    }
    if (url === `POST ${POST_CREATE_URL}` && status === 200) {
        return 'This POST has no cache identity, so the endpoint runs every time and nothing is cached.';
    }
    if (isBrowserCache) return 'The browser reused its own copy. The server was not contacted.';
    if (edgeCache?.state === 'hit') return 'The Edge returned its copy. The application was not contacted.';
    if (edgeCache?.state === 'refresh') return 'The copy in the Edge had expired. The Edge returned it and refreshes it from the application.';
    if (status !== 200 || !cacheOrchestratorHeader) return '';

    const oc = cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'oc');
    const dc = cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'dc');
    const source = url.includes('/api/products/') ? 'database' : 'source';
    if (oc === 'hit') return 'Output Cache returned the stored response. The endpoint did not run.';

    const output = oc === 'miss' ? 'Output Cache had no fresh response.' : 'Output Cache was not used for this request.';
    if (dc === 'hit') return `${output} Data Cache supplied the data, so the ${source} was not read.`;
    if (dc === 'stale') return `${output} The ${source} did not answer in time, so Data Cache supplied an older value.`;
    if (dc === 'miss') return `${output} Data Cache had no fresh data either, so the ${source} was read.`;
    if (dc === 'off' || dc === 'bypass') return `${output} Data Cache was not used either, so the ${source} was read.`;
    return cacheOrchestratorHeaderToken(cacheOrchestratorHeader, 'fa') === 'run'
        ? `${output} The endpoint ran. It does not use Data Cache.`
        : '';
}

/**
 * @param {string} url
 * @param {RequestInit} init
 * @param {'getting-started'|'vary'|'post'} responsePanel
 */
async function runRequest(url, init, responsePanel) {
    const method = (init.method || 'GET').toUpperCase();
    const requestId = new Headers(init.headers).get(DEMO_REQUEST_ID_HEADER) || '';
    const started = performance.now();

    let res;
    try {
        res = await fetch(url, init);
    } catch (err) {
        appendLog({ error: String(err), url: `${method} ${url}` }, responsePanel);
        return;
    }

    const ms = Math.round(performance.now() - started);
    const body = await res.text();

    const echoedRequestId = res.headers.get(DEMO_REQUEST_ID_HEADER) || '';
    const edgeCache = detectEdgeCache(res.headers);
    let isBrowserCache = false;

    // Keep Resource Timing as a fallback for environments that strip the demo
    // echo header. It is useful supporting evidence, but not reliable enough
    // to be the primary browser-cache signal on its own.
    await new Promise(r => requestAnimationFrame(() => r()));
    const pEntries = performance.getEntriesByName(res.url);
    if (pEntries.length > 0) {
        const lastEntry = pEntries[pEntries.length - 1];
        if (lastEntry.transferSize === 0 && lastEntry.decodedBodySize > 0) {
            isBrowserCache = true;
        }
    }

    // An edge hit also returns the request ID stored with the cached origin
    // response. Treat that mismatch as browser cache only when no edge cache
    // reports a hit; Resource Timing above takes precedence for a browser-cached
    // copy of an earlier edge hit.
    if (!isBrowserCache
        && requestId !== ''
        && echoedRequestId !== requestId
        && !edgeCache?.isCachedResponse) {
        isBrowserCache = true;
    }

    const cacheOrchestratorHeader = res.headers.get('x-cacheorchestrator') || '';
    const phaseMatch = cacheOrchestratorHeader.match(/phase=([^;]+)/i);
    const phase = phaseMatch ? phaseMatch[1].trim() : '';

    appendLog({
        isBrowserCache,
        edgeCache,
        edgeCacheApplicable: method === 'GET' || method === 'HEAD',
        cacheOrchestratorHeader,
        cc: res.headers.get('cache-control') || '',
        etag: res.headers.get('etag') || '',
        demoMs: res.headers.get('x-demo-elapsed-ms') || '',
        ms,
        url: `${method} ${url}`,
        body,
        phase,
        status: res.status,
    }, responsePanel);
}

/** Header checkbox — default true: bypass browser HTTP cache; server OC/DC unchanged. */
function isBrowserCacheDisabled() {
    const el = document.getElementById('disableBrowserCache');
    // If the control is missing, prefer server-visible fetches.
    return el ? !!el.checked : true;
}

async function fetchVaryOnce() {
    await runRequest(buildVaryUrl(), buildFetchInit('GET', {
        accept: document.getElementById('acceptHeader').value,
        disableBrowserCache: isBrowserCacheDisabled(),
    }), 'vary');
}

async function fetchPromotionsOnce() {
    await runRequest(PROMOTIONS_URL, buildFetchInit('GET', {
        disableBrowserCache: isBrowserCacheDisabled(),
    }), 'getting-started');
}

async function fetchCrudOnce() {
    await runRequest(CRUD_URL, buildFetchInit('GET', {
        disableBrowserCache: isBrowserCacheDisabled(),
    }), 'getting-started');
}

async function invalidateDomain(domain, responsePanel) {
    const res = await fetch(`/api/demo/invalidate/${encodeURIComponent(domain)}`, {
        method: 'POST',
        cache: 'no-store',
    });
    logInvalidateResult(domain, res, await res.text(), responsePanel);
}

function logInvalidateResult(domain, res, body, responsePanel) {
    const log = responseLogs[responsePanel];
    const entry = document.createElement('div');
    entry.className = 'entry';
    entry.innerHTML = `<div class="meta"><span class="tag phase-hold">INVALIDATE DOMAIN</span> <span class="url">${escHtml(domain)}</span></div>
${res.ok
        ? `<p class="explain">Cached entries of ${escHtml(domain)} were cleared. Fetch again to see a miss.</p>`
        : `<div class="headers">${res.status} ${escHtml(body.slice(0, 600))}</div>`}`;
    log.prepend(entry);
    updateLogHint();
}

function appendLog({ isBrowserCache, edgeCache, edgeCacheApplicable, cacheOrchestratorHeader, cc, etag, demoMs, ms, url, body, phase, status, error }, responsePanel) {
    const log = responseLogs[responsePanel];
    const entry = document.createElement('div');
    entry.className = 'entry';

    if (error) {
        entry.innerHTML = `<div class="meta"><span class="tag miss">ERROR</span> ${escHtml(url)}</div>
<div class="headers">${escHtml(error)}</div>`;
    } else {
        const originTags = cacheTag(cacheOrchestratorHeader);
        const applicableEdgeCache = edgeCacheApplicable ? edgeCache : null;
        const edgeTags = edgeTag(applicableEdgeCache);
        const sourceTags = isBrowserCache
            ? `<span class="tag browser">BROWSER-CACHE</span>`
            : applicableEdgeCache && applicableEdgeCache.state !== 'miss'
                ? edgeTags
                : edgeTags + originTags;
        const displayedCacheOrchestratorHeader = isBrowserCache
            ? '— (browser cache; server was not contacted)'
            : (cacheOrchestratorHeader || 'Not emitted');
        const displayedServerMs = isBrowserCache ? '' : demoMs;

        const explanation = explainResponse({
            isBrowserCache, edgeCache: applicableEdgeCache, cacheOrchestratorHeader, url, status, body,
        });
        // A successful write has no cache headers and no body to show.
        const details = status === 204 ? '' : `
<div class="headers">cache-control: ${escHtml(cc || '—')}
etag: ${escHtml(etag || '—')}
x-cacheorchestrator: ${escHtml(displayedCacheOrchestratorHeader)}

body: ${escHtml((body || '').slice(0, 600))}</div>`;

        entry.innerHTML = `
<div class="meta">
  ${sourceTags}
  ${phaseTag(isBrowserCache ? '' : phase)}
  ${status !== 200 ? `<strong>${status}</strong> ` : ''}<span class="url">${escHtml(url)}</span>
  · ${ms} ms client${displayedServerMs ? ` · ${displayedServerMs} ms server` : ''}
</div>
${explanation ? `<p class="explain">${escHtml(explanation)}</p>` : ''}${details}`;
    }

    log.prepend(entry);
    updateLogHint();
    return entry;
}

function updateLogHint() {
    const count = responseLogs[activePanelName]?.children.length || 0;
    logHintEl.textContent = count > 0 ? `${count} request(s)` : '';
}

function clearLog(responsePanel) {
    responseLogs[responsePanel].innerHTML = '';
    updateLogHint();
}

// ─── JSON editor modal ───────────────────────────────────────────────────────
async function openEditor() {
    editorErrorEl.classList.add('hidden');
    editorErrorEl.textContent = '';
    try {
        const res = await fetch('/api/demo/appsettings', { cache: 'no-store' });
        const content = await res.text();
        await initEditor(content);
        editorOverlay.classList.remove('hidden');
        document.body.classList.add('modal-open');
    } catch (err) {
        alert('Could not load appsettings.json: ' + err);
    }
}

function closeEditor() {
    editorOverlay.classList.add('hidden');
    document.body.classList.remove('modal-open');
}

async function saveSettings() {
    const responsePanel = activePanelName;
    const content = getEditorContent();

    try {
        JSON.parse(content);
    } catch (ex) {
        editorErrorEl.textContent = '⚠ Invalid JSON: ' + ex.message;
        editorErrorEl.classList.remove('hidden');
        return;
    }

    editorErrorEl.classList.add('hidden');

    const res = await fetch('/api/demo/appsettings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: content,
        cache: 'no-store',
    });

    if (res.ok) {
        closeEditor();
        await loadEndpoints();
        const entry = appendLog({
            error: null, edgeCache: null, cacheOrchestratorHeader: '', cc: '', etag: '', demoMs: '', ms: 0,
            url: 'appsettings.json', body: '', phase: '', status: 200,
            isBrowserCache: false,
        }, responsePanel);
        entry.querySelector('.meta').innerHTML =
            `<span class="tag phase-calm">SAVED</span> appsettings.json — config reloaded (no invalidation)`;
    } else {
        let msg = 'Save failed.';
        try {
            const err = await res.json();
            msg = `${err.title}: ${err.detail}`;
        } catch { /* raw response */ }
        editorErrorEl.textContent = '⚠ ' + msg;
        editorErrorEl.classList.remove('hidden');
    }
}

// ─── Event listeners ─────────────────────────────────────────────────────────
document.getElementById('btnPromotionsFetch').onclick = () => fetchPromotionsOnce();
document.getElementById('btnPromotionsFetchTwice').onclick = async () => {
    await fetchPromotionsOnce();
    await fetchPromotionsOnce();
};

document.getElementById('btnCrudFetch').onclick = () => fetchCrudOnce();
document.getElementById('btnCrudFetchTwice').onclick = async () => {
    await fetchCrudOnce();
    await fetchCrudOnce();
};
document.getElementById('btnPutProduct').onclick = async () => {
    const price = readProductPrice();
    if (price == null) return;
    // Writes always go to the network.
    await runRequest(CRUD_URL, buildFetchInit('PUT', { disableBrowserCache: true, price }), 'getting-started');
};
document.getElementById('btnGettingStartedClear').onclick = () => clearLog('getting-started');
document.getElementById('btnVaryOnce').onclick = () => fetchVaryOnce();
document.getElementById('btnVaryTwice').onclick = async () => {
    await fetchVaryOnce();
    await fetchVaryOnce();
};
document.getElementById('btnVaryClear').onclick = () => clearLog('vary');
document.getElementById('btnPostClear').onclick = () => clearLog('post');

async function fetchPostSearchOnce() {
    const disableBrowserCache = document.getElementById('disableBrowserCache')?.checked ?? true;
    const body = readPostSearchBody();
    await runRequest(POST_SEARCH_URL, buildFetchInit('POST', { disableBrowserCache, jsonBody: body }), 'post');
}

document.getElementById('btnPostSearchOnce').onclick = () => fetchPostSearchOnce();
document.getElementById('btnPostSearchTwice').onclick = async () => {
    await fetchPostSearchOnce();
    await fetchPostSearchOnce();
};
document.getElementById('btnPostCreate').onclick = async () => {
    const disableBrowserCache = document.getElementById('disableBrowserCache')?.checked ?? true;
    await runRequest(POST_CREATE_URL, buildFetchInit('POST', {
        disableBrowserCache,
        jsonBody: { name: 'New item' },
    }), 'post');
};

document.getElementById('btnVaryInvalidate').onclick = () => invalidateDomain(VARY_DOMAIN, 'vary');
document.getElementById('btnPromotionsInvalidate').onclick = () => invalidateDomain(PROMOTIONS_DOMAIN, 'getting-started');

document.getElementById('btnEditSettings').onclick = openEditor;
document.getElementById('btnCloseEditor').onclick  = closeEditor;
document.getElementById('btnCancelEditor').onclick = closeEditor;
document.getElementById('btnSaveSettings').onclick = saveSettings;

editorOverlay.addEventListener('click', (e) => {
    if (e.target === editorOverlay) closeEditor();
});

document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && !editorOverlay.classList.contains('hidden')) closeEditor();
});

// ─── Init ────────────────────────────────────────────────────────────────────
setPanel('getting-started');
loadEndpoints();

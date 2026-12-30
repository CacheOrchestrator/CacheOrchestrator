"""EF Core sample and the six Compose labs. Expectations follow the README of each stage."""
import re
import time

from lib import App, Browser, REPO, Site, check, docker, equal, note, parallel, wait_until
from solo import load

WORK = None  # set by run.py
LABS = REPO / "samples/CacheOrchestrator.Sample/labs/compose"
KEY = {"X-CacheOrchestrator-Admin-Key": "local-lab-only"}
PRODUCT, CRUD, VARY = "/api/products/42", "/api/crud/products/42", "/api/vary-demo?lang=en"
JSON = {"Accept": "application/json"}


class Compose:
    """A Compose project that is removed afterwards. It refuses to start over an existing one."""

    def __init__(self, file):
        self.file = file
        self.project = re.search(r"^name:\s*(\S+)", file.read_text("utf-8"), re.M).group(1)

    def __call__(self, *arguments, **options):
        return docker("compose", "-f", str(self.file), *arguments, **options)

    def __enter__(self):
        mine = f"label=com.docker.compose.project={self.project}"
        if docker("ps", "-aq", "--filter", mine).strip() or docker("volume", "ls", "-q", "--filter", mine).strip():
            raise RuntimeError(f"{self.project} already exists. Stop it first with: docker compose -f {self.file} down -v")
        try:
            self("up", "--build", "-d")
        except Exception:
            self.__exit__()
            raise
        return self

    def __exit__(self, *_):
        self("down", "-v", "-t", "2", check_exit=False)


class Lab(Compose):
    def __init__(self, number, instances, console_targets=None):
        super().__init__(next(LABS.glob(f"{number}-*.yml")))
        self.instances = instances
        # Lab 04 gives the Console one target; it reaches the other instance through the bus.
        self.console_targets = console_targets or instances
        self.a, self.b = Site("http://127.0.0.1:5289"), Site("http://127.0.0.1:5290")
        self.console = Site("http://127.0.0.1:5188")

    def __enter__(self):
        super().__enter__()
        try:
            if self.ready() is None:
                raise RuntimeError("The lab did not become ready:\n" + self("logs", "--tail", "15"))
        except Exception:
            self.__exit__()
            raise
        return self

    def ready(self, seconds=90):
        def healthy():
            shown = self.console.get("/api/instances").json
            sites = [self.a, self.b][:self.instances if self.instances > 1 else 1]
            return (len(shown) == self.console_targets and all(i["status"] == "Healthy" for i in shown)
                    and all(s.get("/api/crud/products").status == 200 for s in sites))
        return wait_until(healthy, seconds, 0.5)

    def invalidate(self, **body):
        return self.console.post("/api/invalidate", {"scope": "domain", **body})


def price(site, path=PRODUCT):
    return site.get(path).json["price"]


def put(site, value, path=PRODUCT, incomplete=False):
    """Write a price. During an outage the Playground answers 503 with saved=true."""
    r = site.put(path, {"name": "Demo Widget", "price": value})
    if r.status >= 300 and not (incomplete and r.status == 503 and r.json.get("saved")):
        raise AssertionError(r)
    return r


def console_statistics(lab, sites):
    """The Console must show exactly the requests that were sent."""
    expected = {}
    for site in sites:
        for path, route, domain in (("/api/promotions", "GET /api/promotions", "promotions"),
                                    (CRUD, "GET /api/crud/products/{id}", "product-crud")):
            for _ in range(12):
                r = site.get(path)
                if route:
                    total = expected.setdefault(domain, {"requests": 0, "hits": 0, "route": route})
                    total["requests"] += 1
                    total["hits"] += r.path == "oc-hit"

    def shown():
        w = lab.console.get("/api/stats/window?range=15m").json
        return {d["name"]: d for d in w["domains"]}
    complete = wait_until(lambda: all(shown().get(d, {}).get("requests", 0) >= e["requests"] for d, e in expected.items()), 40, 1)
    actual = shown()
    for domain, e in expected.items():
        d = actual.get(domain, {})
        equal(f"Console statistics for {domain}",
              (d.get("requests"), d.get("outputCache", {}).get("hits"), [x["route"] for x in d.get("endpoints", [])]),
              (e["requests"], e["hits"], [e["route"]]))
    note("statistics complete after", f"{complete:.0f} s" if complete is not None else "never")


def console_pages(lab, count):
    c = lab.console
    for path in ("/", "/api/overview", "/api/live", "/api/about", "/api/domains", "/api/domain-settings/catalog",
                 "/api/metrics/catalog", "/api/metrics/summary?range=15m", "/api/metrics/series?range=15m",
                 "/api/hints/rules", "/api/distribution"):
        equal(f"Console {path}", c.get(path).status, 200)
    equal("Prometheus is connected", c.get("/api/metrics/status").json["status"], "Connected")
    t = wait_until(lambda: c.get("/api/overview").json["healthyCount"] == count, 30)
    check("the Console shows every instance as healthy", t is not None, c.get("/api/instances").text)
    note("healthy after", f"{t:.1f} s" if t is not None else "never")
    equal("Console page works", "<html" in c.get("/").text.lower(), True)


# --- EF Core ---------------------------------------------------------------------------------------------------------

def efcore():
    with Compose(REPO / "samples/CacheOrchestrator.EfCore/compose.yml") as db:
        wait_until(lambda: "healthy" in db("ps"), 60)
        sql = lambda text: db("exec", "-T", "postgres", "psql", "-U", "shop", "-d", "shop", "-qtc", text)
        with App(WORK, "EfCore", tag="efcore") as app:
            s = app.site
            equal("list: factory, then Output Cache", [s.get("/products").path for _ in range(2)], ["factory", "oc-hit"])
            equal("detail", [s.get("/products/-1").path for _ in range(2)], ["factory", "oc-hit"])
            s.get("/products/-2")
            sql('UPDATE "Products" SET "Price" = 99 WHERE "Id" = -1')
            equal("reads come from the cache", s.get("/products/-1").json["price"], 4.5)
            created = s.post("/products", {"name": "Cocoa", "price": 3})
            url = created["Location"]
            equal("created product is in the list", "Cocoa" in s.get("/products").text, True)
            equal("a new product does not reload other details", s.get("/products/-2").path, "oc-hit")
            browser = Browser(s)
            browser.get(url), browser.get(url)
            equal("the client confirms its copy with 304", browser.source, "304")
            s.put(url, {"name": "Cocoa", "price": 4})
            equal("a saved change reaches detail, list and client",
                  (s.get(url).json["price"], [p["price"] for p in s.get("/products").json if p["name"] == "Cocoa"],
                   browser.get(url).json["price"]), (4, [4], 4))
            s.get("/products"), s.get("/products")
            s.put(url, {"name": "Cocoa", "price": 4})
            note("saving equal values", f"list then came from {s.get('/products').path}")
            equal("invalid write changes nothing", (s.put("/products/12345", {"name": "x", "price": 1}).status), 404)
            equal("delete", (s.delete(url).status, s.get(url).status, "Cocoa" in s.get("/products").text), (204, 404, False))
            check("404 is not stored by clients", "no-store" in s.get(url).cache_control, s.get(url))
            following = f"/products/{created.json['id'] + 1}"
            missing = s.get(following).status
            equal("a row created by the application replaces the cached 404",
                  (missing, s.post("/products", {"name": "Next", "price": 1})["Location"], s.get(following).status),
                  (404, following, 200))
            last, count, old, errors = load(s, "/products/-2", lambda p: s.put("/products/-2", {"name": "Coffee", "price": p}), 6)
            check("every request succeeds under load", not errors, errors[:2])
            note("reads / reads older than a finished write", f"{count} / {len(old)}")
            equal("the last write wins", s.get("/products/-2").json["price"], last)
            equal("the list has the last write", [p["price"] for p in s.get("/products").json if p["id"] == -2], [last])
            db("stop", "-t", "1", "postgres")
            equal("cached product during a database outage", s.get("/products/-2").status, 200)
            check("a write reports the outage", s.put("/products/-2", {"name": "Coffee", "price": 1}).status >= 500)
            equal("the failed write clears nothing", s.get("/products/-2").json["price"], last)
            db("start", "postgres")
            back = wait_until(lambda: s.put("/products/-2", {"name": "Coffee", "price": 2}).status == 200, 40)
            equal("writes work after the outage", (back is not None, s.get("/products/-2").json["price"]), (True, 2))


# --- Labs ------------------------------------------------------------------------------------------------------------

def lab01():
    with Lab("01", 1) as lab:
        console_pages(lab, 1)
        console_statistics(lab, [lab.a])
        s, c = lab.a, lab.console
        document = s.get("/api/demo/appsettings").json
        document["Cache"]["Domains"]["promotions"]["OutputCache"]["TtlSeconds"] = 2
        equal("the settings editor saves", s.put("/api/demo/appsettings", document).status < 300, True)
        lab.invalidate(domain="promotions")
        first = s.get("/api/promotions")
        time.sleep(2.5)
        equal("a shortened TTL applies", (s.get("/api/promotions").path, first.path), ("factory", "factory"))
        # Every write of the Console.
        shapes = [{"scope": "domain", "domain": "product-crud"},
                  {"scope": "entity", "domain": "product-crud", "entityKind": "products", "entityId": "42"},
                  {"scope": "entityKind", "domain": "product-crud", "entityKind": "products"},
                  {"scope": "tags", "tags": ["entity:product-crud:products:42"]}]
        for shape in shapes:
            loaded = s.get(CRUD).json["loadedAt"]
            r = c.post("/api/invalidate", shape)
            equal(f"Console invalidates {shape['scope']}", (r.status, s.get(CRUD).json["loadedAt"] != loaded), (200, True))
        r = c.post("/api/domains/product-crud/version", {"version": "v9"})
        equal("Console changes Version", (r.status, s.get(CRUD).diagnostics["version"]), (200, "v9"))
        r = c.patch("/api/domains/product-crud/settings", {"settings": {"clientCache.ttlSeconds": 11}})
        equal("Console changes a setting", (r.status, s.get(CRUD).max_age), (200, 11))
        r = c.patch("/api/domains/product-crud/settings", {"settings": {"clientCache.ttlSeconds": "x"}})
        check("Console reports a refused setting", r.status >= 400 and s.get(CRUD).max_age == 11, r)
        rule = c.get("/api/hints/rules").json["rules"][0]
        for enabled in (False, True):
            c.put(f"/api/hints/rules/{rule['code']}/enabled", {"enabled": enabled})
            state = next(x["enabled"] for x in c.get("/api/hints/rules").json["rules"] if x["code"] == rule["code"])
            equal(f"hint rule enabled={enabled}", state, enabled)
        equal("hints reload", c.post("/api/hints/reload").status, 200)
        equal("the Admin API of the instance needs the key",
              [s.get("/cache-admin/local/health", h).status for h in ({}, KEY)], [401, 200])
        lab("stop", "-t", "1", "prometheus")
        equal("the Console works without Prometheus",
              (c.get("/api/overview").status, lab.invalidate(domain="catalog").status), (200, 200))
        t = wait_until(lambda: c.get("/api/metrics/status").json["status"] != "Connected", 60, 1)
        check("the Console shows that Prometheus is gone", t is not None)
        note("Prometheus outage shown after", f"{t:.0f} s" if t is not None else "never")
        lab("stop", "-t", "1", "playground")
        r = lab.invalidate(domain="catalog")
        check("a write without a reachable instance is not a success", r.status >= 400, r)
        equal("the Console shows the instance as down", c.get("/api/overview").json["downCount"], 1)


def lab02():
    with Lab("02", 1) as lab:
        s = lab.a
        before = [s.get(CRUD) for _ in range(2)][1]
        lab("restart", "-t", "2", "playground")
        wait_until(lambda: s.get("/api/crud/products").status == 200, 40)
        after = s.get(CRUD)
        equal("after a restart Redis answers without a factory",
              (after.path, after.json["loadedAt"]), ("dc-hit", before.json["loadedAt"]))
        put(s, 21, CRUD)
        equal("a write clears Redis too", price(s, CRUD), 21)
        lab("restart", "-t", "2", "playground")
        wait_until(lambda: s.get("/api/crud/products").status == 200, 40)
        equal("the cleared value does not return after a restart", price(s, CRUD), 21)
        redis_outage(lab, ["redis"], [s])


def redis_outage(lab, services, sites):
    s = sites[0]
    [x.get(p) for x in sites for p in (PRODUCT, CRUD) * 2]
    lab("stop", "-t", "1", *services)
    try:
        # The first write meets a connection that FusionCache still trusts.
        r = put(s, 500, CRUD, incomplete=True)
        seen = s.get(CRUD, timeout=60)
        check("the first write without Redis is visible on the same instance", seen.json["price"] == 500,
              f"write: {r.status} after {r.elapsed:.1f} s; read: {seen}")
        reads = [sites[i % len(sites)].get("/api/products/7", timeout=60) for i in range(5)]
        equal("reads work without Redis", {r.status for r in reads}, {200})
        note("five reads without Redis", ", ".join(f"{r.elapsed:.1f} s {r.path}" for r in reads))
        check("Redis outage delays only some reads", sorted(r.elapsed for r in reads)[2] < 1,
              "the median read took %.1f s" % sorted(r.elapsed for r in reads)[2])
        r = put(s, 501, incomplete=True)
        note("later write without Redis", f"{r.status} after {r.elapsed:.1f} s {r.text if r.status == 503 else ''}")
        seen = s.get(PRODUCT, timeout=60)
        check("a later write without Redis is visible on the same instance", seen.json["price"] == 501, seen)
    finally:
        lab("start", *services)
    time.sleep(1)
    r = put(s, 502, incomplete=True)
    note("write 1 s after the return", f"{r.status} after {r.elapsed:.1f} s")
    equal("a write right after the return is visible on the same instance", price(s), 502)
    for name, x in zip("AB", sites):
        t = wait_until(lambda: price(x) == 502, 60)
        check(f"instance {name} shows the last write", t is not None, price(x))
        note(f"instance {name} correct after the return of Redis", f"{t:.1f} s" if t is not None else "never")
    time.sleep(16)
    put(s, 503)
    prices = [wait_until(lambda: price(x) == 503, 60) for x in sites]
    check("writes reach all instances again", None not in prices, prices)
    note("propagation after recovery", [round(p, 1) if p is not None else None for p in prices])


def shared_layers(lab):
    """Steps that hold for every lab with two instances."""
    first = lab.a.get(VARY, JSON)
    second = lab.b.get(VARY, JSON)
    equal("B uses the value that A generated", first.json["generatedAt"], second.json["generatedAt"])
    put(lab.a, 61)
    equal("a write on A, then B", price(lab.b), 61)
    first = parallel(20, lambda i: (lab.a, lab.b)[i % 2].get("/api/crud/products/7"))
    note("loads for 20 simultaneous first visitors on two instances", len({r.json["loadedAt"] for r in first}))
    return second


def settings_reach_both(lab):
    document = lab.a.get("/api/demo/appsettings").json
    document["Cache"]["Domains"]["catalog"]["ClientCache"]["TtlSeconds"] = 13
    lab.a.put("/api/demo/appsettings", document)
    t = wait_until(lambda: lab.b.get(PRODUCT).max_age == 13, 10)
    if not check("a saved settings file reaches B", t is not None, lab.b.get(PRODUCT)):
        # /app/appsettings.json is a link to the shared file. Change the time of the link itself.
        lab("exec", "-T", "playground-b", "touch", "-h", "/app/appsettings.json")
        t = wait_until(lambda: lab.b.get(PRODUCT).max_age == 13, 10)
        note("B reloads when the link, not its target, changes", t is not None)


def lab03():
    with Lab("03", 2) as lab:
        a, b = lab.a, lab.b
        equal("B: Output Cache miss, data from Redis", shared_layers(lab).path, "dc-hit")
        [x.get(CRUD) for x in (a, b, a, b)]
        before = price(b, CRUD)
        put(a, 71, CRUD)
        check("without the bus, a warm B keeps its response or is current", price(b, CRUD) in (before, 71), price(b, CRUD))
        t = wait_until(lambda: price(b, CRUD) == 71, 60)
        check("B is correct within its Output Cache TTL (45 s)", t is not None and t <= 47, t)
        note("warm B correct after", f"{t:.0f} s" if t is not None else "never")
        settings_reach_both(lab)
        console_pages(lab, 2)
        [x.get(CRUD) for x in (a, b)]
        loaded = b.get(CRUD).json["loadedAt"]
        r = lab.invalidate(domain="product-crud")
        equal("the Console reaches both instances directly",
              (r.status, all(x.get(CRUD).json["loadedAt"] != loaded for x in (a, b))), (200, True))
        redis_outage(lab, ["redis"], [a, b])


def bus_commands(lab):
    a, b, c = lab.a, lab.b, lab.console
    for name, site in (("A", a), ("B", b)):
        [x.get(CRUD) for x in (a, b, a, b)]
        put(site, 80 if name == "A" else 81, CRUD)
        equal(f"a write on {name} is visible on both at once", [price(x, CRUD) for x in (a, b)], [80 if name == "A" else 81] * 2)
    d = c.get("/api/distribution").json
    if lab.console_targets == 1:
        equal("the Console has one target and writes through the bus",
              (d["recommendedMode"], d["preferredBusOriginId"]), ("bus-distribute", "playground-a"))
    else:
        equal("the Console sees the bus and contacts both targets directly",
              (d["recommendedMode"], [i["busEnabled"] for i in d["instances"]]), ("fan-out", [True, True]))
    loaded = b.get(CRUD).json["loadedAt"]
    equal("Console invalidation", (lab.invalidate(domain="product-crud").status,
          all(x.get(CRUD).json["loadedAt"] != loaded for x in (a, b))), (200, True))
    c.post("/api/domains/product-crud/version", {"version": "bus-2"})
    equal("Version on both", [x.get(CRUD).diagnostics["version"] for x in (a, b)], ["bus-2"] * 2)
    c.patch("/api/domains/product-crud/settings", {"settings": {"clientCache.ttlSeconds": 12}})
    equal("setting on both", [x.get(CRUD).max_age for x in (a, b)], [12] * 2)


def instance_outage(lab):
    a, b = lab.a, lab.b
    [x.get(PRODUCT) for x in (a, b)]
    lab("stop", "-t", "1", "playground-b")
    r = put(a, 91, incomplete=True)
    note("write while B is down", f"{r.status} after {r.elapsed:.1f} s")
    check("the response says that B was not reached", r.status == 503, r)
    equal("A works while B is down", price(a), 91)
    r = lab.invalidate(domain="promotions")
    equal("the Console reports the missing instance",
          (r.status, "playground-b" in str(r.json.get("failedInstanceIds"))), (409, True))
    v = lab.console.post("/api/domains/product-crud/version", {"version": "while-down"})
    equal("so does a Version change", v.status, 409)
    lab("start", "playground-b")
    wait_until(lambda: b.get("/api/crud/products").status == 200, 40)
    equal("B returns with current data", price(b), 91)
    versions = [x.get(CRUD).diagnostics["version"] for x in (a, b)]
    note("Version on A and B after B missed a change", versions)
    # A temporary freeze is worse than a stop: B keeps its old responses.
    [x.get(PRODUCT) for x in (a, b, a, b)]
    lab("pause", "playground-b")
    try:
        r = put(a, 92, incomplete=True)
        note("write while B is frozen", f"{r.status} after {r.elapsed:.1f} s")
    finally:
        lab("unpause", "playground-b")
    t = wait_until(lambda: price(b) == 92, 60)
    check("a frozen B is correct within its Output Cache TTL (45 s)", t is not None and t <= 47, t)
    note("frozen B correct after", f"{t:.1f} s" if t is not None else "never")


def load_on_two(lab):
    a, b = lab.a, lab.b
    last, count, old, errors = load(b, PRODUCT, lambda p: put(a, p), 8)
    check("every request succeeds under load", not errors, errors[:2])
    note("writes on A: reads on B / older than a finished write", f"{count} / {len(old)}")
    time.sleep(0.5)
    check("after the load both show the last write", [price(x) for x in (a, b)] == [last] * 2,
          f"wrote {last}, got {[a.get(PRODUCT), b.get(PRODUCT)]}")


def lab04():
    with Lab("04", 2, console_targets=1) as lab:
        equal("B: Output Cache miss, data from Redis", shared_layers(lab).path, "dc-hit")
        bus_commands(lab)
        settings_reach_both(lab)
        load_on_two(lab)
        instance_outage(lab)
        console_pages(lab, 1)
        redis_outage(lab, ["redis"], [lab.a, lab.b])


def lab05():
    with Lab("05", 2) as lab:
        console_statistics(lab, [lab.a, lab.b])
        equal("B: Output Cache hit from A", shared_layers(lab).path, "oc-hit")
        r = lab.a.get(PRODUCT)
        equal("304 from the other instance", lab.b.get(PRODUCT, {"If-None-Match": r["ETag"]}).status, 304)
        bus_commands(lab)
        load_on_two(lab)
        instance_outage(lab)
        redis_outage(lab, ["redis-oc"], [lab.a, lab.b])
        redis_outage(lab, ["redis-oc", "redis-fc"], [lab.a, lab.b])


def lab06():
    with Lab("06", 1) as lab:
        s, promo = lab.a, "/api/promotions"
        edge = lambda path=promo, h=None: s.get(path, h)
        first, second = edge(), edge()
        check("first request misses the edge", "uri-miss" in first["Cache-Status"], first)
        check("second request hits the edge", "hit" in second["Cache-Status"], second)
        equal("the hit has the same body", second.body, first.body)
        hidden = [h for h in second.headers if h == "xkey" or h.startswith("x-cacheorchestrator-edge")]
        equal("edge headers stay hidden", hidden, [])
        lab.invalidate(domain="promotions")
        t = wait_until(lambda: edge().json != first.json, 10, 0.1)
        check("invalidation reaches the edge in about a second", t is not None and t < 2.5, t)
        check("then the edge caches again", "hit" in edge()["Cache-Status"], edge())
        edge(PRODUCT), edge(PRODUCT)
        put(s, 31)
        t = wait_until(lambda: price(s) == 31, 10, 0.1)
        check("a product update removes the edge object", t is not None and t < 2.5, t)
        note("edge shows a write after", f"{t:.2f} s" if t is not None else "never")
        posts = [s.post("/api/demo/search", {"q": "w", "sort": "relevance", "page": 1}) for _ in range(2)]
        check("POST is never an edge hit", all("fwd=method" in r["Cache-Status"] for r in posts), posts)
        equal("PURGE without the key", s.send("PURGE", "/cache-orchestrator/purge", {"xkey-purge": "x"}).status, 403)
        # Different users and representations behind the edge.
        x = [edge(VARY, {"Accept": a}).headers["content-type"].split(";")[0] for a in ("application/xml", "application/json") * 2]
        equal("XML and JSON stay separate", x, ["application/xml", "application/json"] * 2)
        token = edge(PRODUCT, {"Authorization": "Bearer a"})
        check("a request with Authorization is not an edge hit", "hit" not in token["Cache-Status"], token)
        no_store = [edge("/api/revisioned-products/42") for _ in range(2)][1]
        check("NoStore is never an edge hit", "hit" not in no_store["Cache-Status"], no_store)
        etag = edge(PRODUCT)["ETag"] or edge(PRODUCT)["ETag"]
        equal("304 through the edge", s.get(PRODUCT, {"If-None-Match": etag}).status, 304)
        put(s, 999)
        t = wait_until(lambda: s.get(PRODUCT, {"If-None-Match": etag}).status == 200, 10, 0.1)
        check("an old ETag is refused after a change", t is not None and t < 2.5, t)
        last, count, old, errors = load(s, PRODUCT, lambda p: put(s, p), 8)
        check("every request succeeds under load", not errors, errors[:2])
        note("reads / older than a finished write (the purge is queued)",
             f"{count} / {len(old)}, at most {max((o[4] for o in old), default=0):.1f} s old")
        check("the edge is at most 3 s behind during constant writes", max((o[4] for o in old), default=0) < 3)
        t = wait_until(lambda: price(s) == last, 40, 0.1)
        check("after the load the edge shows the last write", t is not None and t < 2.5, (t, last, edge(PRODUCT)))
        lab("stop", "-t", "1", "origin")
        r = edge(PRODUCT)
        note("origin down, object still fresh", f"{r.status} {r['Cache-Status']}")
        lab("start", "origin")
        check("the site returns", wait_until(lambda: s.get("/api/crud/products").status == 200, 40) is not None)


SCENARIOS = [efcore, lab01, lab02, lab03, lab04, lab05, lab06]

"""Samples without Docker: Minimal and the Playground in many configurations."""
from datetime import datetime, timedelta, timezone
import sqlite3
import threading
import time

from lib import App, Browser, check, equal, note, parallel, wait_until

ADMIN = {"X-CacheOrchestrator-Admin-Key": "dev-admin-key"}
API = "/cache-admin/local"
WORK = None  # set by run.py


def playground(tag, settings=None, **options):
    return App(WORK, "Sample", settings, tag=tag, **options)


def set_price_behind_the_cache(app, id, price):
    """Another program changes the row. A cached read must not see it, a factory run must."""
    with sqlite3.connect(app.database, timeout=10) as db:
        db.execute("UPDATE Products SET Price = ? WHERE Id = ?", (str(price), str(id)))
    db.close()


# --- Minimal ---------------------------------------------------------------------------------------------------------

def minimal_readme():
    with App(WORK, "Minimal", tag="minimal") as app:
        first, second = app.site.get("/hello"), app.site.get("/hello")
        equal("first /hello runs the factory", first.path, "factory")
        check("first /hello takes about 200 ms", first.elapsed >= 0.19, first.elapsed)
        equal("second /hello is an Output Cache hit", second.path, "oc-hit")
        equal("the hit returns the same body", second.body, first.body)
        check("the hit is fast", second.elapsed < 0.15, second.elapsed)
        equal("client lifetime from the domain", (second.max_age, "public" in second.cache_control), (30, True))
        check("each stored response has an ETag", first["ETag"] or second["ETag"], second)
        a1, a2, b = (app.site.send("POST", "/echo", body=x) for x in ("A", "A", "B"))
        equal("equal POST bodies share a response", a2.body, a1.body)
        equal("the second A is an Output Cache hit", a2.path, "oc-hit")
        equal("B has its own entry", (b.json["echo"], b.path), ("B", "factory"))
        equal("a body-bound response is not stored by clients", "no-store" in a2.cache_control, True)
        equal("a body-bound response has no ETag", a2["ETag"], "")
        large = "x" * 70_000
        big = [app.site.send("POST", "/echo", body=large) for _ in range(2)]
        equal("a body over the limit reaches the handler", [len(r.json["echo"]) for r in big], [70_000] * 2)
        check("a body over the limit is not cached", big[1].path != "oc-hit", big[1])
        equal("Admin API without a key", app.site.get(API + "/health").status, 401)
        equal("Admin API with the demo key", app.site.get(API + "/health", ADMIN).json["instanceId"], "local-minimal")


def minimal_production_profile():
    with App(WORK, "Minimal", environment="Production", tag="minimal-production") as app:
        responses = parallel(40, lambda _: app.site.get("/hello"))
        equal("40 first visitors receive one generated value", len({r.body for r in responses}), 1)
        equal("base configuration maps no Admin API", app.site.get(API + "/health", ADMIN).status, 404)


# --- Playground, default configuration -------------------------------------------------------------------------------

def getting_started():
    with playground("getting-started") as app:
        s = app.site
        p = [s.get("/api/promotions") for _ in range(2)]
        equal("promotions: factory, then Output Cache", [r.path for r in p], ["factory", "oc-hit"])
        r = [s.get("/api/products/42") for _ in range(2)]
        equal("product: factory, then Output Cache", [x.path for x in r], ["factory", "oc-hit"])
        set_price_behind_the_cache(app, 42, 99)
        equal("a cached read does not ask the database", s.get("/api/products/42").json["price"], 10)
        equal("PUT succeeds", s.put("/api/products/42", {"name": "Demo Widget", "price": 12.5}).status, 204)
        after = s.get("/api/products/42")
        equal("the next GET returns the new price", (after.json["price"], after.path), (12.5, "factory"))
        # 404 must not hide a product that is created later.
        equal("missing product", [s.get("/api/products/900").status for _ in range(2)], [404, 404])
        s.put("/api/products/900", {"name": "New", "price": 1})
        created = s.get("/api/products/900")
        equal("a created product replaces the earlier 404", (created.status, created.text[:200] and
              created.json.get("price")), (200, 1))
        # Both views of the same row follow both writes.
        s.get("/api/crud/products/42")
        s.put("/api/products/42", {"name": "Demo Widget", "price": 13})
        equal("CRUD view after an integer write", s.get("/api/crud/products/42").json["price"], 13)
        s.put("/api/crud/products/42", {"name": "Demo Widget", "price": 14})
        equal("integer view after a CRUD write", s.get("/api/products/42").json["price"], 14)
        equal("the other product stays cached",
              [s.get("/api/products/7").path, s.put("/api/products/42", {"name": "x", "price": 15}).status,
               s.get("/api/products/7").path], ["factory", 204, "oc-hit"])
        report = [s.get("/api/reports/summary") for _ in range(2)]
        equal("MVC controller: factory, then Output Cache", [x.path for x in report], ["factory", "oc-hit"])
        equal("static files work", (s.get("/").status, "CacheOrchestrator" in s.get("/").text), (200, True))
        head = s.send("HEAD", "/api/revisioned-products/42")
        note("HEAD /api/revisioned-products/42", f"{head.status} {head['Content-Type']} {head['X-CacheOrchestrator']}")


def crud_identity():
    with playground("crud") as app:
        s, u = app.site, "/api/crud/products/"
        s.put(u + "AbC", {"name": "Text id", "price": 1})
        equal("IDs that SQLite treats as equal share an entry",
              [s.get(u + "abc").path, s.get(u + "abc").path], ["factory", "oc-hit"])
        s.put(u + "ABC", {"name": "Text id", "price": 2})
        equal("a write through another spelling is visible", s.get(u + "abc").json["price"], 2)
        s.put(u + "042", {"name": "Leading zero", "price": 5})
        equal("042 and 42 are different rows", (s.get(u + "042").json["name"], s.get(u + "42").json["name"]),
              ("Leading zero", "Demo Widget"))
        s.get(u + "042")
        s.put(u + "42", {"name": "Demo Widget", "price": 8})
        equal("a write to 42 keeps 042 cached", s.get(u + "042").path, "oc-hit")
        for id in ("%C4%8Daj", "a%20b", "3f2504e0-4f89-41d3-9a0c-0305e82c3301"):
            s.put(u + id, {"name": "first", "price": 1})
            s.get(u + id)
            s.put(u + id, {"name": "second", "price": 2})
            equal(f"unusual ID {id} is invalidated", s.get(u + id).json["name"], "second")
        s.get(u + "7")
        loaded = s.get(u + "7").json["loadedAt"]
        s.post("/api/demo/invalidate-entity/product-crud/products/42")
        equal("invalidating one entity keeps another", s.get(u + "7").json["loadedAt"], loaded)
        s.post("/api/demo/invalidate/product-crud")
        check("invalidating the domain reloads all", s.get(u + "7").json["loadedAt"] != loaded)
        equal("the uncached list shows every row", len(s.get("/api/crud/products").json) >= 7, True)


def vary_and_post_identity():
    with playground("vary") as app:
        s, u, js, xml = app.site, "/api/vary-demo", {"Accept": "application/json"}, {"Accept": "application/xml"}
        equal("same language twice", [s.get(u + "?lang=en", js).path for _ in range(2)], ["factory", "oc-hit"])
        de = s.get(u + "?lang=de", js)
        equal("another language is another entry", (de.path, de.json["lang"]), ("factory", "de"))
        x = s.get(u + "?lang=de", xml)
        equal("XML is another entry", (x.path, x["Content-Type"].split(";")[0], 'lang="de"' in x.text),
              ("factory", "application/xml", True))
        equal("JSON stays JSON", s.get(u + "?lang=de", js)["Content-Type"].split(";")[0], "application/json")
        equal("XML hit stays XML", (s.get(u + "?lang=de", xml).path, "<varyDemo" in s.get(u + "?lang=de", xml).text),
              ("oc-hit", True))
        equal("tracking and unknown parameters share the entry",
              [s.get(u + f"?lang=de&{q}", js).path for q in ("utm_source=x", "gclid=1", "foo=bar")], ["oc-hit"] * 3)
        check("Vary names Accept", "accept" in x["Vary"].lower(), x["Vary"])
        search = lambda **b: s.post("/api/demo/search", {"q": "widgets", "sort": "relevance", "page": 1, **b})
        a, b = search(uiHint="a"), search(uiHint="b")
        equal("search ignores uiHint", ([a.path, b.path], a.body == b.body), (["factory", "oc-hit"], True))
        equal("search normalizes q", search(q="  WIDGETS ").path, "oc-hit")
        for change in ({"q": "other"}, {"page": 2}, {"sort": "price"}):
            r = search(**change)
            key, value = next(iter(change.items()))
            equal(f"search with another {key}", (r.path, r.json[key]), ("factory", value))
        empty = [search(q="") for _ in range(2)]
        check("empty q skips the cache", all(r.path != "oc-hit" for r in empty), empty)
        ids = [s.post("/api/demo/products", {"name": "n"}).json["id"] for _ in range(3)]
        equal("a POST without identity always runs", ids, [1, 2, 3])


def revisioned():
    with playground("revisioned") as app:
        s, u = app.site, "/api/revisioned-products/42"
        equal("revisioned read twice", [s.get(u).path for _ in range(2)], ["factory", "oc-hit"])
        set_price_behind_the_cache(app, 42, 77)
        equal("a change by another program is visible at once", s.get(u).json["price"], 77)
        s.put("/api/products/42", {"name": "Demo Widget", "price": 78})
        equal("a normal write is visible at once", s.get(u).json["price"], 78)
        equal("clients do not store it", ("no-store" in s.get(u).cache_control, s.get(u)["ETag"]), (True, ""))


# --- What a client receives ------------------------------------------------------------------------------------------

def browser_cache():
    with playground("browser", {"Domains:catalog:ClientCache:TtlSeconds": 2,
                                "Domains:catalog:ClientCache:TtlMinSeconds": 1}) as app:
        b, u = Browser(app.site), "/api/products/42"
        b.get(u), b.get(u)
        equal("a fresh copy does not contact the server", b.source, "memory")
        time.sleep(2.1)
        equal("an expired copy is confirmed with 304", (b.get(u).json["price"], b.source), (10, "304"))
        check("304 renews the lifetime", b.last.max_age == 2, b.last)
        b.get(u)
        equal("after 304 the copy is fresh again", b.source, "memory")
        app.site.put(u, {"name": "Demo Widget", "price": 20})
        time.sleep(2.1)
        equal("a changed product is sent in full", (b.get(u).json["price"], b.source), (20, "network"))
        time.sleep(2.1)
        equal("the next check is 304 again", (b.get(u).json["price"], b.source), (20, "304"))
        stale_etag = b.store[u]["response"]["ETag"]
        app.site.put(u, {"name": "Demo Widget", "price": 21})
        app.site.get(u)
        r = [app.site.get(u, {"If-None-Match": stale_etag}) for _ in range(2)]
        equal("an old ETag never confirms new content", [(x.status, x.json["price"]) for x in r], [(200, 21)] * 2)
        current = app.site.get(u)
        equal("a list of ETags matches", app.site.get(u, {"If-None-Match": f'"zz", {current["ETag"]}'}).status, 304)


def client_receives_no_more_than_allowed():
    """A browser reads for 14 s while the price changes every 1.7 s."""
    with playground("staleness", {"Domains:catalog:ClientCache:TtlSeconds": 1,
                                  "Domains:catalog:ClientCache:TtlMinSeconds": 1}) as app:
        u, b, writes, worst, sources = "/api/products/42", Browser(app.site), [], 0.0, []
        end, price, next_write = time.monotonic() + 14, 100, 0
        while time.monotonic() < end:
            if time.monotonic() >= next_write:
                price += 1
                app.site.put(u, {"name": "w", "price": price})
                writes.append((time.monotonic(), price))
                next_write = time.monotonic() + 1.7
            started = time.monotonic()
            seen = b.get(u).json["price"]
            sources.append(b.source)
            newer = [t for t, p in writes if p > seen]
            if newer:
                worst = max(worst, started - newer[0])
            time.sleep(0.05)
        check("the client is never older than its max-age", worst <= 1.05, f"{worst:.2f} s")
        check("the browser used its cache", sources.count("memory") > 50, sources.count("memory"))


def encoding_and_hosts():
    with playground("hosts") as app:
        s, u = app.site, "/api/products/42"
        s.get(u)
        other = s.get(u, {"Host": "shop.example.com"})
        equal("another host shares the data, not the response", (other.path, other.status), ("dc-hit", 200))
        s.get(u, {"Accept": "application/json"})
        equal("Accept shares the data", s.get(u, {"Accept": "text/html,*/*;q=0.8"}).path, "dc-hit")
        for encoding in ("gzip", "br", "gzip, deflate, br"):
            equal(f"readable with Accept-Encoding {encoding}", s.get(u, {"Accept-Encoding": encoding}).status, 200)
        s.get("/api/products/7?ref=1")
        equal("the ID, not the URL, identifies the data", s.get("/api/products/7?ref=2").path, "dc-hit")


def request_directives_and_auth():
    with playground("auth") as app:
        s, u = app.site, "/api/products/42"
        s.get(u)
        set_price_behind_the_cache(app, 42, 30)
        r = s.get(u, {"Cache-Control": "no-store"})
        equal("request no-store reads the source", (r.json["price"], "no-store" in r.cache_control), (30, True))
        equal("it does not replace the shared entry", s.get(u).json["price"], 10)
        token = s.get(u, {"Authorization": "Bearer alice"})
        equal("an authenticated request skips both caches", (token.path, token.json["price"]), ("factory", 30))
        check("its response is not public", "public" not in token.cache_control, token)
        equal("anonymous users keep the shared entry", s.get(u).path, "oc-hit")
        v = s.get("/api/vary-demo?lang=en", {"Accept": "application/json", "Authorization": "Bearer x"})
        w = s.get("/api/vary-demo?lang=en", {"Accept": "application/json"})
        equal("AuthBypassMode Never shares the server entry", (v.json["generatedAt"] == w.json["generatedAt"]), True)
        check("but the response for Authorization is private", "private" in v.cache_control, v)


def authenticated_partitions():
    with playground("partitions", {"Domains:catalog:AuthBypassMode": "Never"}) as app:
        s, u = app.site, "/api/products/42"
        alice, bob = {"Authorization": "Bearer alice"}, {"Authorization": "Bearer bob"}
        equal("Alice: factory, then hit", [s.get(u, alice).path for _ in range(2)], ["factory", "oc-hit"])
        equal("Bob does not receive Alice's entry", s.get(u, bob).path, "factory")
        equal("anonymous does not receive it either", s.get(u).path, "factory")
        check("responses with Authorization are private", "private" in s.get(u, alice).cache_control, s.get(u, alice))
        s.put(u, {"name": "w", "price": 55})
        equal("one invalidation covers all users", [s.get(u, h).json["price"] for h in (alice, bob, {})], [55] * 3)


# --- Domain settings -------------------------------------------------------------------------------------------------

def server_ttls():
    with playground("ttl", {"Domains:catalog:OutputCache:TtlSeconds": 2, "Domains:catalog:DataCache:TtlSeconds": 6,
                            "Domains:catalog:FusionCache:JitterSeconds": 0}) as app:
        s, u = app.site, "/api/products/42"
        s.get(u)
        started = time.monotonic()
        set_price_behind_the_cache(app, 42, 50)
        time.sleep(2.3)
        equal("after the Output Cache TTL the Data Cache answers", (s.get(u).path, s.get(u).json["price"]),
              ("dc-hit", 10))
        seen = wait_until(lambda: s.get(u).json["price"] == 50, 12)
        total = time.monotonic() - started
        check("the new value appears after data TTL plus at most one output TTL", seen is not None and total < 8.6,
              f"{total:.1f} s")


def zero_ttls_and_disabled_layers():
    off = {"Domains:promotions:OutputCache:TtlSeconds": 0, "Domains:catalog:DataCache:TtlSeconds": 0,
           "Domains:catalog:OutputCache:TtlSeconds": 0, "Domains:product-crud:OutputCache:Enabled": "false",
           "Domains:vary-demo:DataCache:Enabled": "false"}
    with playground("off", off) as app:
        s = app.site
        p = [s.get("/api/promotions") for _ in range(2)]
        check("output TTL 0 generates every response", p[0].body != p[1].body, p)
        equal("diagnostics say off", p[1].diagnostics.get("oc"), "off")
        s.get("/api/products/42")
        set_price_behind_the_cache(app, 42, 61)
        r = s.get("/api/products/42")
        equal("TTL 0 in both layers reads the source", (r.json["price"], r.diagnostics.get("dc")), (61, "off"))
        equal("no ETag without Output Cache", r["ETag"], "")
        c = [s.get("/api/crud/products/42") for _ in range(2)]
        equal("only Data Cache", ([x.path for x in c], c[1].diagnostics["oc"]), (["factory", "dc-hit"], "off"))
        v = [s.get("/api/vary-demo?lang=en", {"Accept": "application/json"}) for _ in range(2)]
        equal("only Output Cache", [x.path for x in v], ["factory", "oc-hit"])


def short_ttl_without_explicit_jitter():
    with playground("short", {"Domains:catalog:OutputCache:Enabled": "false",
                              "Domains:catalog:DataCache:TtlSeconds": 2}) as app:
        s = app.site
        for i in range(20):
            s.put(f"/api/products/{100 + i}", {"name": "n", "price": 1})
        parallel(20, lambda i: s.get(f"/api/products/{100 + i}"))
        for i in range(20):
            set_price_behind_the_cache(app, 100 + i, 2)
        time.sleep(2.6)
        prices = [r.json["price"] for r in parallel(20, lambda i: s.get(f"/api/products/{100 + i}"))]
        equal("a TTL of 2 s holds for every key", prices, [2] * 20)


def etag_modes():
    modes = {"Domains:promotions:OutputCache:ETagMode": "Version", "Domains:catalog:OutputCache:ETagMode": "Resource",
             "Domains:product-crud:OutputCache:ETagMode": "None"}
    with playground("etag", modes) as app:
        s = app.site
        first = s.get("/api/promotions")["ETag"] or s.get("/api/promotions")["ETag"]
        s.post("/api/demo/invalidate/promotions")
        s.get("/api/promotions")
        equal("Version keeps its ETag after an invalidation", s.get("/api/promotions")["ETag"], first)
        a, b = (s.get(f"/api/products/{i}")["ETag"] or s.get(f"/api/products/{i}")["ETag"] for i in (42, 7))
        check("Resource gives each product its own ETag", a and b and a != b, (a, b))
        equal("None sends no ETag", [s.get("/api/crud/products/42")["ETag"] for _ in range(2)], ["", ""])
        app.edit_settings(lambda c: c["Domains"]["promotions"].update(Version="2"))
        check("a new Version changes the ETag", wait_until(lambda: s.get("/api/promotions")["ETag"] not in ("", first), 5) is not None)


def client_policies():
    settings = {"Domains:promotions:ClientCache:Cacheability": "Private", "Domains:catalog:ClientCache:Cacheability": "NoStore",
                "Domains:product-crud:ClientCache:TtlSeconds": 0, "Domains:product-crud:ClientCache:TtlMinSeconds": 0}
    with playground("client", settings) as app:
        s = app.site
        p = [s.get("/api/promotions") for _ in range(2)][1]
        equal("Private: header, server still caches", ("private" in p.cache_control, p.path), (True, "oc-hit"))
        c = [s.get("/api/products/42") for _ in range(2)][1]
        equal("NoStore: header, server still caches", ("no-store" in c.cache_control, c.path), (True, "oc-hit"))
        z = [s.get("/api/crud/products/42") for _ in range(2)][1]
        equal("client TTL 0", z.max_age, 0)
        b = Browser(s)
        b.get("/api/crud/products/42"), b.get("/api/crud/products/42")
        equal("client TTL 0 revalidates every time", b.source, "304")


def schedule():
    iso = lambda seconds: (datetime.now(timezone.utc) + timedelta(seconds=seconds)).strftime("%Y-%m-%dT%H:%M:%SZ")
    with playground("schedule") as app:
        s, u = app.site, "/api/products/42"

        def at(seconds, **more):
            app.edit_settings(lambda c: c["Domains"]["catalog"]["ClientCache"].update(
                {"TtlSeconds": 20, "TtlMinSeconds": 2, "ScheduledUpdateUtc": iso(seconds), **more}))
            return s.get(u)
        calm = at(3600)
        equal("calm uses the full TTL", (calm.max_age, calm.diagnostics["phase"]), (20, "calm"))
        near = at(12)
        check("approaching follows the time left", near.diagnostics["phase"] == "approaching" and 9 <= near.max_age <= 13, near)
        time.sleep(4)
        later = s.get(u)
        check("the ramp also works on Output Cache hits", 3 <= near.max_age - later.max_age <= 5, (near, later))
        time.sleep(9)
        hold = s.get(u)
        equal("after the cutover the floor remains", (hold.max_age, hold.diagnostics["phase"]), (2, "hold"))
        must = at(-5, MustRevalidateNearUpdate=True)
        check("must-revalidate at the floor", wait_until(lambda: "must-revalidate" in s.get(u).cache_control, 14) is not None, must)


def edited_settings():
    with playground("edit") as app:
        s, u = app.site, "/api/products/42"
        s.get(u)
        set_price_behind_the_cache(app, 42, 70)
        app.edit_settings(lambda c: c["Domains"]["catalog"]["ClientCache"].update(TtlSeconds=9))
        r = s.get(u)
        equal("saving settings does not purge", (r.json["price"], r.path), (10, "oc-hit"))
        equal("the new client TTL applies to the next request", r.max_age, 9)
        app.edit_settings(lambda c: c["Domains"]["catalog"].update(Version="2"))
        r = s.get(u)
        equal("a new Version loads new data", (r.json["price"], r.diagnostics["version"]), (70, "2"))
        equal("invalid JSON is refused", s.put("/api/demo/appsettings", "{ broken").status, 400)
        app.edit_settings(lambda c: c["Domains"]["catalog"]["DataCache"].update(TtlSeconds=-5))
        r = s.get(u)
        equal("an invalid setting of one domain keeps the others running", s.get("/api/promotions").status, 200)
        equal("the domain itself keeps its last valid settings", r.status, 200)
        app.edit_settings(lambda c: c["Domains"]["catalog"].update(Version="3", DataCache={"TtlSeconds": 45}))
        equal("a corrected file applies again", s.get(u).diagnostics.get("version"), "3")


def http_output_store(provider="FusionCache"):
    with playground("fusion-output", {"OutputCache:Provider": provider}) as app:
        s, u = app.site, "/api/products/42"
        equal("FusionCache as the response store", [s.get(u).path for _ in range(2)], ["factory", "oc-hit"])
        s.put(u, {"name": "w", "price": 33})
        equal("an entity write clears it", (s.get(u).json["price"], s.get(u).path), (33, "oc-hit"))
        old = s.get(u)["ETag"]
        equal("304 works", s.get(u, {"If-None-Match": old}).status, 304)
        s.put(u, {"name": "w", "price": 34})
        s.get(u)
        equal("an old ETag is refused", s.get(u, {"If-None-Match": old}).status, 200)


def fail_safe():
    with playground("failsafe", {"Domains:catalog:OutputCache:Enabled": "false", "Domains:catalog:DataCache:TtlSeconds": 1,
                                 "Domains:catalog:FusionCache:JitterSeconds": 0}) as app:
        s, u = app.site, "/api/products/42"
        s.get(u)
        db = sqlite3.connect(app.database, timeout=10)
        db.execute("ALTER TABLE Products RENAME TO Broken")
        db.commit()
        time.sleep(1.3)
        r = s.get(u)
        equal("a failing database is covered by the expired value",
              (r.status, r.path, r.status == 200 and r.json["price"]), (200, "dc-stale", 10))
        check("a product without a cached value reports the failure", s.get("/api/products/7").status == 500)
        db.execute("ALTER TABLE Broken RENAME TO Products")
        db.execute("UPDATE Products SET Price='11' WHERE Id='42'")
        db.commit(), db.close()
        check("the value recovers", wait_until(lambda: s.get(u).json["price"] == 11, 40) is not None, s.get(u))


# --- Admin API of one instance ---------------------------------------------------------------------------------------

def admin_api():
    with playground("admin") as app:
        s = app.site
        a = lambda method, path, body=None: s.send(method, API + path, ADMIN, body)
        equal("a wrong key is refused", s.get(API + "/domains", {"X-CacheOrchestrator-Admin-Key": "x"}).status, 401)
        for path in ("/health", "/stats", "/endpoints", "/domains", "/domains/catalog", "/domain-settings/catalog", "/cluster/info"):
            equal(f"GET {path}", a("GET", path).status, 200)
        typo = [a("GET", "/domains/catalgo"), a("POST", "/invalidate", {"scope": "domain", "domain": "catalgo"}),
                a("POST", "/domains/catalgo/version", {"version": "2"}),
                a("PATCH", "/domains/catalgo/settings", {"settings": {"clientCache.ttlSeconds": 5}})]
        equal("a misspelled domain is refused", [r.status for r in typo], [404] * 4)
        u = "/api/products/42"
        shapes = [{"scope": "domain", "domain": "catalog"},
                  {"scope": "entity", "domain": "catalog", "entityKind": "products", "entityId": "42"},
                  {"scope": "entityKind", "domain": "catalog", "entityKind": "products"},
                  {"scope": "tags", "tags": ["entity:catalog:products:42"]}]
        for i, shape in enumerate(shapes):
            s.get(u)
            set_price_behind_the_cache(app, 42, 200 + i)
            r = a("POST", "/invalidate", shape)
            equal(f"invalidate {shape['scope']}", (r.status, s.get(u).json["price"]), (200, 200 + i))
        equal("invalid scope", a("POST", "/invalidate", {"scope": "wrong"}).status, 400)
        set_price_behind_the_cache(app, 42, 300)
        v = a("POST", "/domains/catalog/version", {"version": "r2"})
        r = s.get(u)
        equal("Version change", (v.status, r.json["price"], r.diagnostics["version"]), (200, 300, "r2"))
        g = a("POST", "/domains/catalog/version", {})
        check("generated Version", g.status == 200 and s.get(u).diagnostics["version"].startswith("rt-"), g)
        bad = a("PATCH", "/domains/catalog/settings", {"settings": {"clientCache.ttlSeconds": 7, "outputCache.ttlSeconds": "soon"}})
        equal("an invalid patch changes nothing", (bad.status, s.get(u).max_age), (400, 15))
        ok = a("PATCH", "/domains/catalog/settings", {"settings": {"clientCache.ttlSeconds": 9, "varyByHeaders": ["X-Tenant"]}})
        equal("a valid patch applies", (ok.status, s.get(u).max_age), (200, 9))
        t = [s.get(u, {"X-Tenant": x}).path for x in ("a", "a", "b")]
        equal("a header added at run time separates entries", (t[1], t[2] != "oc-hit"), ("oc-hit", True))
        s.get(u)
        set_price_behind_the_cache(app, 42, 301)
        a("PATCH", "/domains/catalog/settings", {"settings": {"outputCache.ttlSeconds": 5}})
        kept = s.get(u).json["price"]
        a("PATCH", "/domains/catalog/settings", {"settings": {"outputCache.ttlSeconds": 4, "dataCache.ttlSeconds": 20}, "applyImmediately": True})
        equal("a shorter TTL purges only with applyImmediately", (kept, s.get(u).json["price"]), (300, 301))
        check("metrics are never cached", s.get("/metrics").body != b"" and s.get("/metrics")["X-CacheOrchestrator"] == "")


# --- Load ------------------------------------------------------------------------------------------------------------

def load(site, path, write, seconds=8, readers=12):
    """Readers run while one writer changes the price. Returns reads that were older than a finished write."""
    stop, finished, old, count, errors = time.monotonic() + seconds, [0], [], [0], []
    replaced = {}  # price -> time when the next write finished
    lock = threading.Lock()

    def reader(_):
        while time.monotonic() < stop:
            started, minimum = time.monotonic(), finished[0]
            r = site.get(path, reuse=True)
            with lock:
                count[0] += 1
                if r.status != 200:
                    errors.append(r)
                elif r.json["price"] < minimum:
                    price = r.json["price"]
                    old.append((started, minimum, price, r.path, started - replaced.get(price, replaced[0])))

    def writer(_):
        price = 1000
        while time.monotonic() < stop:
            price += 1
            r = write(price)
            if r.status >= 300:
                errors.append(r)
            replaced[price - 1 if price > 1001 else 0] = time.monotonic()
            finished[0] = price
            time.sleep(0.25)
    parallel(readers + 1, lambda i: writer(i) if i == 0 else reader(i))
    return finished[0], count[0], old, errors


def concurrent_reads_and_writes():
    with playground("load") as app:
        s = app.site
        for path, strict in (("/api/products/42", False), ("/api/revisioned-products/42", True)):
            last, count, old, errors = load(s, path, lambda p: s.put("/api/products/42", {"name": "w", "price": p}))
            check(f"{path}: every request succeeds", not errors, errors[:2])
            note(f"{path}: reads / reads older than a finished write", f"{count} / {len(old)}")
            if strict:
                check(f"{path}: no old read", not old, old[:5])
            time.sleep(0.3)
            r = s.get(path)
            check(f"{path}: the last write wins", r.json["price"] == last, f"wrote {last}, got {r}",
                  known=None if strict else "a read that started before the write may fill the cache after it")
        r = parallel(50, lambda _: s.get("/api/crud/products/7"))
        equal("50 first visitors cause one load", len({x.json["loadedAt"] for x in r}), 1)


SCENARIOS = [minimal_readme, minimal_production_profile, getting_started, crud_identity, vary_and_post_identity, revisioned,
             browser_cache, client_receives_no_more_than_allowed, encoding_and_hosts, request_directives_and_auth,
             authenticated_partitions, server_ttls, zero_ttls_and_disabled_layers, short_ttl_without_explicit_jitter,
             etag_modes, client_policies, schedule, edited_settings, http_output_store, fail_safe, admin_api]
ALONE = [concurrent_reads_and_writes]

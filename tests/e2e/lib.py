"""Shared parts of the user-level tests: HTTP clients, a browser cache, processes and results."""
import http.client
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import threading
import time
import traceback
from urllib.parse import urlsplit

REPO = Path(__file__).resolve().parents[2]
CONFIGURATION = os.environ.get("CONFIGURATION", "Release")


class Response:
    def __init__(self, status, headers, body, elapsed):
        self.status, self.body, self.elapsed = status, body, elapsed
        self.headers = {}
        for name, value in headers:
            name = name.lower()
            self.headers[name] = f"{self.headers[name]}, {value}" if name in self.headers else value
        self.text = body.decode("utf-8", "replace")

    @property
    def json(self):
        return json.loads(self.body)

    def __getitem__(self, name):
        return self.headers.get(name.lower(), "")

    @property
    def diagnostics(self):
        """X-CacheOrchestrator as a dictionary."""
        return dict(part.strip().split("=", 1) for part in self["X-CacheOrchestrator"].split(";") if "=" in part)

    @property
    def path(self):
        """Where the response came from: oc-hit, dc-hit, factory, ..."""
        d = self.diagnostics
        if d.get("oc") == "hit":
            return "oc-hit"
        if d.get("dc") == "hit":
            return "dc-hit"
        if d.get("dc") == "stale":
            return "dc-stale"
        return "factory" if d.get("fa") == "run" else "unknown"

    @property
    def cache_control(self):
        result = {}
        for part in filter(None, (p.strip() for p in self["Cache-Control"].split(","))):
            name, _, value = part.partition("=")
            result[name.lower()] = value
        return result

    @property
    def max_age(self):
        value = self.cache_control.get("max-age")
        return None if value is None else int(value)

    def __repr__(self):
        shown = {k: v for k, v in self.headers.items()
                 if k in ("x-cacheorchestrator", "cache-control", "etag", "vary", "cache-status", "age")}
        return f"{self.status} {shown} {self.text[:200]}"


_connections = threading.local()


def request(url, method="GET", headers=None, body=None, timeout=20, reuse=False):
    """One request. Nothing is cached or retried here. `reuse` keeps the connection for this thread, for load tests."""
    parts = urlsplit(url)
    headers = dict(headers or {})
    if body is not None and not isinstance(body, (bytes, str)):
        body = json.dumps(body)
        headers.setdefault("Content-Type", "application/json")
    if isinstance(body, str):
        body = body.encode()
    connection = getattr(_connections, "open", {}).get(parts.netloc) if reuse else None
    connection = connection or http.client.HTTPConnection(parts.hostname, parts.port or 80, timeout=timeout)
    if reuse:
        _connections.open = {**getattr(_connections, "open", {}), parts.netloc: connection}
    started = time.perf_counter()
    try:
        connection.request(method, (parts.path or "/") + (f"?{parts.query}" if parts.query else ""), body, headers)
        raw = connection.getresponse()
        return Response(raw.status, raw.getheaders(), raw.read(), time.perf_counter() - started)
    except (OSError, http.client.HTTPException):
        reuse = False
        connection.close()
        raise
    finally:
        if not reuse:
            connection.close()


class Site:
    """A base URL with short request methods."""

    def __init__(self, base, headers=None):
        self.base, self.headers = base.rstrip("/"), headers or {}

    def send(self, method, path, headers=None, body=None, **options):
        return request(self.base + path, method, {**self.headers, **(headers or {})}, body, **options)

    def get(self, path, headers=None, **options):
        return self.send("GET", path, headers, **options)

    def post(self, path, body=None, headers=None):
        return self.send("POST", path, headers, body if body is not None else b"")

    def put(self, path, body, headers=None):
        return self.send("PUT", path, headers, body)

    def patch(self, path, body, headers=None):
        return self.send("PATCH", path, headers, body)

    def delete(self, path):
        return self.send("DELETE", path)


class Browser:
    """A private HTTP cache with the RFC 9111 rules a browser applies to GET."""

    def __init__(self, site):
        self.site, self.store = site, {}
        self.source = None  # memory, 304 or network
        self.last = None    # last response that came over the network

    def get(self, path, headers=None, reload=False):
        headers = headers or {}
        entry = self.store.get(path)
        if entry and any(entry["request"].get(name) != headers.get(name) for name in entry["vary"]):
            entry = None
        if entry and not reload and time.monotonic() < entry["expires"]:
            self.source = "memory"
            return entry["response"]
        conditional = dict(headers)
        if entry and entry["response"]["ETag"]:
            conditional["If-None-Match"] = entry["response"]["ETag"]
        response = self.last = self.site.get(path, conditional)
        if response.status == 304:
            if not entry:
                raise AssertionError("304 without a stored response")
            entry["expires"] = self._expires(response)
            for name in ("cache-control", "etag", "x-cacheorchestrator"):
                if name in response.headers:
                    entry["response"].headers[name] = response.headers[name]
            self.source = "304"
            return entry["response"]
        self.source = "network"
        self.store.pop(path, None)
        vary = [v.strip() for v in response["Vary"].split(",") if v.strip()]
        if response.status == 200 and "no-store" not in response.cache_control and "*" not in vary:
            by_name = {k.lower(): k for k in headers}
            names = [by_name.get(v.lower(), v) for v in vary]
            self.store[path] = {"response": response, "vary": names, "request": headers,
                                "expires": self._expires(response)}
        return response

    @staticmethod
    def _expires(response):
        if "no-cache" in response.cache_control:
            return 0
        return time.monotonic() + (response.max_age or 0) - int(response["Age"] or 0)


class Results:
    def __init__(self):
        self.items, self._lock, self._local = [], threading.Lock(), threading.local()

    def scenario(self, name):
        self._local.name = name

    def check(self, what, condition, detail="", known=None):
        """Record one expectation. `known` marks documented behavior that is measured, not required."""
        state = "ok" if condition else ("note" if known else "FAIL")
        item = {"scenario": getattr(self._local, "name", ""), "check": what, "state": state,
                "detail": "" if condition else str(detail)[:600]}
        with self._lock:
            self.items.append(item)
            if state != "ok":
                print(f"  {state:4} {item['scenario']}: {what}\n         {item['detail']}", flush=True)
        return bool(condition)

    def equal(self, what, actual, expected):
        return self.check(what, actual == expected, f"expected {expected!r}, got {actual!r}")

    def note(self, what, detail):
        with self._lock:
            self.items.append({"scenario": getattr(self._local, "name", ""), "check": what, "state": "info",
                               "detail": str(detail)})
            print(f"  info {getattr(self._local, 'name', '')}: {what}: {detail}", flush=True)

    def run(self, name, function, *arguments):
        self.scenario(name)
        started = time.time()
        before = len(self.items)
        try:
            function(*arguments)
        except Exception:
            self.check("scenario completed", False, traceback.format_exc()[-600:])
        with self._lock:
            mine = [i for i in self.items if i["scenario"] == name]
            failed = sum(i["state"] == "FAIL" for i in mine)
            print(f"{'FAIL' if failed else 'ok  '} {name}: {sum(i['state'] == 'ok' for i in mine)} passed, "
                  f"{failed} failed ({time.time() - started:.0f} s)", flush=True)
        return len(self.items) - before


results = Results()
check, equal, note = results.check, results.equal, results.note


def wait_until(condition, seconds=30, interval=0.2):
    """Return the time until the condition held, or None."""
    started = time.monotonic()
    while time.monotonic() - started < seconds:
        try:
            if condition():
                return time.monotonic() - started
        except (OSError, http.client.HTTPException, ValueError):
            pass
        time.sleep(interval)
    return None


def parallel(count, function):
    """Start `count` calls at the same moment and return their results in order."""
    barrier, output = threading.Barrier(count), [None] * count

    def work(index):
        barrier.wait()
        try:
            output[index] = function(index)
        except Exception as error:  # surfaced through the result
            output[index] = error

    threads = [threading.Thread(target=work, args=(i,)) for i in range(count)]
    [t.start() for t in threads]
    [t.join() for t in threads]
    return output


class App:
    """A sample started from its build output with its own content root, port and settings."""

    _port, _lock = 5400, threading.Lock()

    def __init__(self, work, sample, settings=None, environment="Development", tag=""):
        with App._lock:
            App._port += 1
            port = App._port
        source = REPO / "samples" / f"CacheOrchestrator.{sample}"
        output = source / "bin" / CONFIGURATION / "net10.0" / f"CacheOrchestrator.{sample}.dll"
        if not output.exists():
            raise RuntimeError(f"Build the {CONFIGURATION} samples first: {output}")
        self.root = Path(work) / f"{sample}-{tag or port}"
        self.root.mkdir(parents=True)
        for file in source.glob("appsettings*.json"):
            shutil.copy(file, self.root)
        if (source / "wwwroot").exists():
            shutil.copytree(source / "wwwroot", self.root / "wwwroot")
        self.database = self.root / "playground.db"
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("CACHE__", "ASPNETCORE_", "DOTNET_ENV"))}
        env.update({"ASPNETCORE_ENVIRONMENT": environment, "Sample__SqlitePath": str(self.database)})
        env.update({"Cache__" + k.replace(":", "__"): str(v) for k, v in (settings or {}).items()
                    if not k.startswith("/")})
        env.update({k[1:].replace(":", "__"): str(v) for k, v in (settings or {}).items() if k.startswith("/")})
        self.command = ["dotnet", str(output), "--urls", f"http://127.0.0.1:{port}", "--contentRoot", str(self.root)]
        self.env, self.log_path = env, self.root / "app.log"
        self.site = Site(f"http://127.0.0.1:{port}")
        self.process = None

    def __enter__(self):
        self.start()
        return self

    def start(self, ready="/"):
        self.log = open(self.log_path, "ab")
        self.process = subprocess.Popen(self.command, env=self.env, cwd=self.root, stdout=self.log, stderr=self.log)
        if wait_until(lambda: self.process.poll() is not None or self.site.get(ready).status < 500, 40) is None \
                or self.process.poll() is not None:
            raise RuntimeError("The application did not start:\n" + self.output()[-1500:])

    def stop(self):
        if self.process:
            self.process.kill()
            self.process.wait()
            self.process = None
            self.log.close()

    def __exit__(self, *_):
        self.stop()

    def output(self):
        return self.log_path.read_text("utf-8", "replace")

    def edit_settings(self, change):
        """Change appsettings.json the way the Playground editor does."""
        document = self.site.get("/api/demo/appsettings").json
        change(document["Cache"])
        return self.site.put("/api/demo/appsettings", document)


def docker(*arguments, check_exit=True):
    done = subprocess.run(["docker", *arguments], capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check_exit and done.returncode:
        raise RuntimeError(f"docker {' '.join(arguments)}: {done.stderr[-800:]}")
    return done.stdout


ISO = re.compile(r"\d{4}-\d\d-\d\dT")

"""Exercise the deployed gateway with browser-style redirects, cookies and two OIDC users."""
import http.cookiejar
import json
import socket
import ssl
import time
from html.parser import HTMLParser
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import HTTPCookieProcessor, HTTPSHandler, Request, build_opener

SITE = "https://gateway:8443"
TLS = ssl.create_default_context(cafile="/cert.pem")


class LoginForm(HTMLParser):
    action = None

    def handle_starttag(self, tag, attrs):
        fields = dict(attrs)
        if tag == "form" and fields.get("id") == "kc-form-login":
            self.action = fields["action"]


def browser():
    client = build_opener(HTTPSHandler(context=TLS), HTTPCookieProcessor(http.cookiejar.CookieJar()))
    client.addheaders = [("Accept", "text/html,application/xhtml+xml,*/*;q=0.8"), ("User-Agent", "Mozilla/5.0 (OIDC smoke)")]
    return client


def send(client, request):
    try:
        return client.open(request, timeout=10)
    except HTTPError as error:
        return error


def login(user):
    client = browser()
    form = LoginForm()
    form.feed(client.open(SITE + "/", timeout=10).read().decode())
    assert form.action and form.action.startswith("https://issuer:8443/")
    credentials = urlencode(dict(username=user, password="smoke-only")).encode()
    result = send(client, Request(form.action, data=credentials))
    assert result.status == (200 if user == "operator" else 403), (user, result.status)
    return client


def write(client, origin):
    headers = {"Content-Type": "application/json"}
    if origin:
        headers["Origin"] = origin
    return send(client, Request(SITE + "/api/domains/hello/version", data=b'{"version":"verified-write"}', headers=headers))


for attempt in range(150):
    try:
        if browser().open("https://issuer:8443/realms/smoke/.well-known/openid-configuration", timeout=3).status == 200:
            break
    except (OSError, URLError) as error:
        if attempt % 20 == 0:
            print(f"Waiting for issuer: {error}", flush=True)
        time.sleep(1)
else:
    raise RuntimeError("OIDC issuer did not become ready")

try:
    socket.getaddrinfo("admin", 8080)
except socket.gaierror:
    pass
else:
    raise RuntimeError("Browser network can resolve the private backend")

operator = login("operator")
viewer = login("viewer")
anonymous = browser()
for path in ["/", "/styles.css", "/scalar", "/openapi/v1.json", "/api/instances", "/health"]:
    assert send(operator, SITE + path).status == 200, path
    assert send(viewer, SITE + path).status == 403, path
    assert send(anonymous, SITE + path).geturl().startswith("https://issuer:8443/"), path

# The Console must remain usable when the origin disables client diagnostics.
instances = json.load(operator.open(SITE + "/api/instances", timeout=10))
assert len(instances) == 1 and instances[0]["status"] == "Healthy"
assert instances[0]["emitDiagnosticsHeaders"] is False

# Read back the domain state across the real fan-out API before and after writes.
def version():
    rows = json.load(operator.open(SITE + "/api/domains", timeout=10))["data"]
    for row in rows:
        if row["name"] == "hello":
            return row["version"]
    raise AssertionError("Missing hello domain. Check the Minimal origin and its Admin API configuration.")


before = version()
assert before != "verified-write"
denied = write(anonymous, SITE)
assert denied.status in (401, 403) or denied.geturl().startswith("https://issuer:8443/")
assert write(viewer, SITE).status == 403
assert write(operator, None).status == 403
assert write(operator, "https://other.example").status == 403
assert version() == before
assert write(operator, SITE).status == 200
assert version() == "verified-write"
print("OIDC login, operator group, protected routes, denied writes and authorized fan-out passed.")

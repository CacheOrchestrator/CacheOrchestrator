"""Run from the repo after building the Release Minimal sample and the :verify Admin image."""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import uuid

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
DEPLOY = REPO / "deploy/admin"
OUTPUT = REPO / "samples/CacheOrchestrator.Minimal/bin/Release/net10.0"
if not (OUTPUT / "CacheOrchestrator.Minimal.dll").exists():
    raise RuntimeError("Build the Release Minimal sample first")

client_secret = secrets.token_hex(32)
realm = {
    "realm": "smoke", "enabled": True, "groups": [{"name": "operators"}],
    "clients": [{
        "clientId": "console", "secret": client_secret, "standardFlowEnabled": True,
        "redirectUris": ["https://gateway:8443/oidc/callback"],
        "protocolMappers": [{"name": "groups", "protocol": "openid-connect",
                             "protocolMapper": "oidc-group-membership-mapper",
                             "config": {"claim.name": "groups", "full.path": "false",
                                        "id.token.claim": "true", "userinfo.token.claim": "true"}}],
    }],
    "users": [{"username": user, "firstName": user, "lastName": "Test", "enabled": True,
               "email": user + "@example.test", "emailVerified": True,
               "groups": ["operators"] if user == "operator" else [],
               "credentials": [{"type": "password", "value": "smoke-only", "temporary": False}]}
              for user in ("operator", "viewer")],
}

with tempfile.TemporaryDirectory(prefix="co-oidc-") as directory:
    work = Path(directory)
    shutil.copytree(DEPLOY / "oidc", work / "oidc")
    shutil.copy(DEPLOY / "docker-compose.oidc.yml", work / "compose.yml")
    for file in ("compose.test.yml", "browser.py"):
        shutil.copy(HERE / file, work / file)
    (work / "realm.json").write_text(json.dumps(realm))
    api_key = secrets.token_hex(32)
    (work / "admin-appsettings.json").write_text(json.dumps({"AdminConsole": {
        "ApiKey": api_key, "Instances": [{"Id": "minimal", "Url": "http://origin:8080"}]}}))
    keys = work / "secrets"
    keys.mkdir()
    (keys / "oidc.conf").write_text(f'OIDCClientSecret "{client_secret}"\nOIDCCryptoPassphrase "{secrets.token_hex(32)}"\n')
    project = "co-oidc-" + uuid.uuid4().hex[:8]
    env = dict(os.environ, SMOKE_API_KEY=api_key, CONSOLE_HOST="gateway:8443", OIDC_METADATA_URL="https://issuer:8443/realms/smoke/.well-known/openid-configuration",
               OIDC_CLIENT_ID="console", OPERATOR_GROUP="operators", MINIMAL_OUTPUT=OUTPUT.as_posix(),
               ADMIN_IMAGE="cacheorchestrator-admin-console:verify")
    compose = ["docker", "compose", "-p", project, "-f", "compose.yml", "-f", "compose.test.yml"]

    def run(*args, **kwargs):
        return subprocess.run(args, cwd=work, env=env, check=True, **kwargs)

    try:
        run(*compose, "build", "gateway")
        run("docker", "run", "--rm", "-v", str(keys) + ":/keys", project + "-gateway",
            "sh", "-ec", "openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=gateway "
            "-addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,digitalSignature,keyCertSign,keyEncipherment -addext subjectAltName=DNS:gateway,DNS:issuer -keyout /keys/privkey.pem "
            "-out /keys/fullchain.pem && chmod 644 /keys/privkey.pem")
        run(*compose, "up", "-d", "gateway", "admin", "origin", "issuer")
        backend = run(*compose, "ps", "-q", "admin", capture_output=True, text=True).stdout.strip()
        assert not run("docker", "port", backend, capture_output=True, text=True).stdout.strip()
        run(*compose, "run", "--rm", "browser")
        logs = run(*compose, "logs", "gateway", capture_output=True, text=True).stdout
        assert "method=POST target=/api/domains/hello/version result=200" in logs
        assert "user=- method=POST target=/api/domains/hello/version result=200" not in logs
        assert client_secret not in logs and api_key not in logs
    except subprocess.CalledProcessError:
        # Log only error identifiers. OIDC diagnostics may include tokens or callback parameters.
        import re
        for service in ("gateway", "issuer"):
            output = run(*compose, "logs", service, capture_output=True, text=True).stdout
            for item in sorted(set(re.findall(r'(?:oidc_[a-z_]+:|error="[^"]+"|AH[0-9]{5})', output))):
                print(service, item, flush=True)
        raise
    finally:
        run(*compose, "down", "-v", "--remove-orphans", "--rmi", "local")

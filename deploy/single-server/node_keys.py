"""Gives each node (each hospital's Agent and the aggregator) its own P-256 login key and registers the public key.

Usage (the node-keys service in compose.json): node_keys.py <owner>=<key file> ...
Environment: ADMIN_PASSWORD (the operator orchestrator-admin) and ADMIN_CLIENT_SECRET (client Orchestrator-API).
With NODE_KEYS_MODE=export (an external orchestrator, ORCHESTRATOR=external) it registers nothing: it makes the keys and
writes each node's public key to NODE_KEYS_EXPORT, as JSON records {owner, kid, jwk, fingerprint}, for the orchestrator's
operator to register (POST /api/FederatedKeys/Register with owner, jwk and fingerprint). It needs no network.

Each private key is a PEM file in the node's own volume, made once and kept. The public key goes to Submission's key
registry (POST /api/FederatedKeys/Register) as orchestrator-admin, with its RFC 7638 fingerprint. Keycloak reads the
registry as each node's JWKS, so the node logs in with its key and has no client secret. Each node's settings name its
key "<owner>:1": the first key registered for it. Run again, it registers nothing new: each key is already there.
It prints each node's key name and fingerprint (public values), never a private key or a password.
"""
import base64
import hashlib
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

TOKEN_URL = "http://keycloak:8080/realms/Orchestrator/protocol/openid-connect/token"
REGISTRY = "http://submission-api:8080/api/FederatedKeys"


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def load_or_make(path: str) -> ec.EllipticCurvePrivateKey:
    if os.path.exists(path):
        with open(path, "rb") as f:
            return serialization.load_pem_private_key(f.read(), password=None)
    key = ec.generate_private_key(ec.SECP256R1())
    pem = key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption())
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "wb") as f:
        f.write(pem)
    return key


def public_jwk(key: ec.EllipticCurvePrivateKey) -> tuple[dict, str]:
    numbers = key.public_key().public_numbers()
    x, y = b64url(numbers.x.to_bytes(32, "big")), b64url(numbers.y.to_bytes(32, "big"))
    canonical = json.dumps({"crv": "P-256", "kty": "EC", "x": x, "y": y}, separators=(",", ":"))
    return {"kty": "EC", "crv": "P-256", "x": x, "y": y}, "SHA256:" + b64url(hashlib.sha256(canonical.encode()).digest())


def admin_token() -> str:
    form = urllib.parse.urlencode({
        "grant_type": "password", "client_id": "Orchestrator-API", "client_secret": os.environ["ADMIN_CLIENT_SECRET"],
        "username": "orchestrator-admin", "password": os.environ["ADMIN_PASSWORD"],
    }).encode()
    with urllib.request.urlopen(TOKEN_URL, form, timeout=10) as r:
        return json.load(r)["access_token"]


def call(method: str, path: str, token: str, body: dict | None = None):
    request = urllib.request.Request(REGISTRY + path, method=method, headers={"Authorization": f"Bearer {token}"})
    if body is not None:
        request.data = json.dumps(body).encode()
        request.add_header("Content-Type", "application/json")
    with urllib.request.urlopen(request, timeout=10) as r:
        return json.load(r)


def export(nodes: dict[str, str], path: str) -> int:
    """Makes (or reads) each node's key and writes the public halves to path. The kid is the one each node's settings name:
    the first key registered for its owner."""
    records = []
    for owner, key_path in nodes.items():
        jwk, fingerprint = public_jwk(load_or_make(key_path))
        records.append({"owner": owner, "kid": f"{owner}:1", "jwk": json.dumps(jwk), "fingerprint": fingerprint})
        print(f"{owner}: {fingerprint}", flush=True)
    with open(path, "w") as f:
        json.dump(records, f, indent=2)
        f.write("\n")
    print(f"public keys written to {path}: send it to the orchestrator's operator to register", flush=True)
    return 0


def main(args: list[str]) -> int:
    nodes = dict(arg.split("=", 1) for arg in args)
    if not nodes:
        print("usage: node_keys.py <owner>=<key file> ...", file=sys.stderr)
        return 2
    if os.environ.get("NODE_KEYS_MODE") == "export":
        return export(nodes, os.environ["NODE_KEYS_EXPORT"])
    for attempt in range(100):
        try:
            token = admin_token()
            call("GET", "/List", token)
            break
        except urllib.error.HTTPError as e:
            if e.code in (400, 401, 403):  # a wrong password or a missing role: waiting won't help
                print(f"orchestrator-admin can't use the key registry (HTTP {e.code})", file=sys.stderr)
                return 1
            print(f"waiting for Keycloak and Submission (HTTP {e.code})", flush=True)
            time.sleep(3)
        except (urllib.error.URLError, OSError) as e:
            print(f"waiting for Keycloak and Submission ({e})", flush=True)
            time.sleep(3)
    else:
        print("Keycloak or Submission did not answer", file=sys.stderr)
        return 1

    for owner, path in nodes.items():
        jwk, fingerprint = public_jwk(load_or_make(path))
        current = [k for k in call("GET", f"/List?owner={owner}", token) if k["removed_at"] is None]
        kid = next((k["kid"] for k in current if k["fingerprint"] == fingerprint), None)
        if kid is None and not current:
            kid = call("POST", "/Register", token, {"owner": owner, "jwk": json.dumps(jwk), "fingerprint": fingerprint})["kid"]
        if kid != f"{owner}:1":
            print(f"{owner}: the registry's keys don't match the key in its volume (found {kid}). See RUNBOOK.md, "
                  "\"Node keys\".", file=sys.stderr)
            return 1
        print(f"{owner}: {kid} {fingerprint}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

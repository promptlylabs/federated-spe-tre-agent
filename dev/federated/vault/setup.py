"""Sets up Vault (dev mode) for task signing on the dev stack, through Vault's HTTP API.

Turns on the audit log (to Vault's own output) and Transit at federated-transit, creates the ecdsa-p256 key task-signing (not
exportable), a policy that may only sign with it and read its public key, and the AppRole "orchestrator" with that policy,
usable only from Submission's address (ORCHESTRATOR_CIDR). Writes the AppRole's role_id and secret_id for Submission to
/orchestrator, and the key's public keys by version ({"task-signing:1": "<PEM>"}) for the Agent to /public.
Dev mode keeps everything in memory: each start makes a new key, and both sides read the new files when they start.
"""
import json
import os
import time
import urllib.error
import urllib.request

ADDR = os.environ["VAULT_ADDR"].rstrip("/")
TOKEN = os.environ["VAULT_TOKEN"]
ORCHESTRATOR_CIDR = os.environ["ORCHESTRATOR_CIDR"]


def call(method, path, body=None, ok_if=()):
    request = urllib.request.Request(f"{ADDR}/v1/{path}", method=method,
                                     data=None if body is None else json.dumps(body).encode(),
                                     headers={"X-Vault-Token": TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            text = response.read().decode()
            return json.loads(text) if text else {}
    except urllib.error.HTTPError as e:
        if e.code in ok_if:
            return {}
        raise SystemExit(f"vault {method} {path}: {e.code} {e.read().decode()}")


for _ in range(60):
    try:
        if call("GET", "sys/health").get("initialized"):
            break
    except (urllib.error.URLError, SystemExit, ConnectionError):
        pass
    time.sleep(1)
else:
    raise SystemExit("Vault did not start")

# Every request and answer (secrets hashed) is logged; a deployment ships this to its log store and alerts on unusual
# signing volume.
call("PUT", "sys/audit/stdout", {"type": "file", "options": {"file_path": "stdout"}}, ok_if=(400,))
call("POST", "sys/mounts/federated-transit", {"type": "transit"}, ok_if=(400,))   # 400: already enabled
call("POST", "federated-transit/keys/task-signing", {"type": "ecdsa-p256", "exportable": False})
call("PUT", "sys/policies/acl/orchestrator-signing", {"policy": (
    'path "federated-transit/sign/task-signing" { capabilities = ["update"] }\n'
    'path "federated-transit/keys/task-signing" { capabilities = ["read"] }\n')})
call("POST", "sys/auth/approle", {"type": "approle"}, ok_if=(400,))
# The secret and its tokens work only from Submission's address: a copy of the secret is useless anywhere else.
call("POST", "auth/approle/role/orchestrator", {"token_policies": ["orchestrator-signing"], "token_ttl": "1h", "token_max_ttl": "4h",
                                                "secret_id_bound_cidrs": [ORCHESTRATOR_CIDR], "token_bound_cidrs": [ORCHESTRATOR_CIDR]})
role_id = call("GET", "auth/approle/role/orchestrator/role-id")["data"]["role_id"]
secret_id = call("POST", "auth/approle/role/orchestrator/secret-id")["data"]["secret_id"]
keys = call("GET", "federated-transit/keys/task-signing")["data"]["keys"]

for name, value in (("role_id", role_id), ("secret_id", secret_id)):
    with open(os.path.join("/orchestrator", name), "w") as f:
        f.write(value)
with open("/public/trusted-keys.json", "w") as f:
    json.dump({f"task-signing:{version}": key["public_key"] for version, key in keys.items()}, f)
print(f"Vault ready: audit log on; Transit key task-signing, versions {sorted(keys)}; AppRole orchestrator bound to {ORCHESTRATOR_CIDR}")

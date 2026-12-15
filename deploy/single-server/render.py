#!/usr/bin/env python3
"""Renders the deployment into --out (default /opt/federated/run): compose.json, Caddyfile, vault/vault.hcl and realms/.
With ORCHESTRATOR=external (site.env): trusted-keys.json (the orchestrator's task-signing public key) instead of Vault's
config, and node-keys/ for the nodes' public keys. The hospital list is site HOSPITALS_FILE, or hospitals.txt.

Reads the hospital list, the site file and secrets.env. compose.json holds no secret values (Compose fills ${NAME} from
secrets.env); the realm files do, so they get mode 600 and, when run as root, Keycloak's user (uid 1000). Prints file
names only.
"""
import argparse
import json
import os
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(HERE))
from fed.caddy import render_caddyfile  # noqa: E402
from fed.compose import render_compose  # noqa: E402
from fed.hospitals import is_external, read_env_file, read_hospitals, read_site, signing_keys  # noqa: E402
from fed.realms import render_realms  # noqa: E402

KEYCLOAK_UID = 1000


def write(path, text, mode=0o644, owner=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, mode)
    os.fchmod(fd, mode)
    with os.fdopen(fd, "w") as f:
        f.write(text)
    if owner is not None:
        os.chown(path, owner, 0)
    print(path)


def trusted_keys(site) -> str:
    """The Agents' TaskSigning:TrustedKeysPath file for an external orchestrator: its task-signing public keys (PEM files on
    this server, from the orchestrator's operator) under their key IDs. After a rotation, keep the previous version listed
    so the tasks it signed stay valid."""
    trusted = {}
    for key_id, file in signing_keys(site):
        pem = Path(file).read_text()
        if not pem.lstrip().startswith("-----BEGIN PUBLIC KEY-----"):
            raise ValueError(f"{file}: expected a PEM public key (-----BEGIN PUBLIC KEY-----)")
        trusted[key_id] = pem
    return json.dumps(trusted, indent=2) + "\n"


def hospitals_file(site) -> Path:
    """site HOSPITALS_FILE (relative to this folder, or absolute), else hospitals.txt."""
    return HERE / (site.get("HOSPITALS_FILE") or "hospitals.txt")


def remove_stale_realms(realms: Path, rendered) -> None:
    """Removes realm files this render no longer writes (the other mode, a hospital taken out): Keycloak imports every file."""
    for path in realms.glob("*-realm.json"):
        if path.name not in rendered:
            path.unlink()
            print(f"removed {path}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--site", default="/opt/federated/site.env")
    parser.add_argument("--hospitals", help="default: site HOSPITALS_FILE, else hospitals.txt")
    parser.add_argument("--secrets", default="/opt/federated/secrets/secrets.env")
    parser.add_argument("--out", default="/opt/federated/run")
    args = parser.parse_args()

    out = Path(args.out)
    site = read_site(args.site)
    hospitals = read_hospitals(args.hospitals or hospitals_file(site))
    secrets = read_env_file(args.secrets)
    versions = read_env_file(REPO / "images" / "versions.env")

    write(out / "compose.json", json.dumps(render_compose(hospitals, site, versions), indent=2) + "\n")
    write(out / "Caddyfile", render_caddyfile(hospitals, site))
    if is_external(site):
        write(out / "trusted-keys.json", trusted_keys(site))
        (out / "node-keys").mkdir(exist_ok=True)
        shutil.rmtree(out / "vault", ignore_errors=True)  # left from local mode: no Vault here
    else:
        (out / "vault").mkdir(parents=True, exist_ok=True)
        shutil.copyfile(HERE / "vault" / "vault.hcl", out / "vault" / "vault.hcl")
        print(out / "vault" / "vault.hcl")
    owner = KEYCLOAK_UID if os.geteuid() == 0 else None
    realms = out / "realms"
    realms.mkdir(mode=0o700, exist_ok=True)
    if owner is not None:
        os.chown(realms, owner, 0)
    rendered = render_realms(hospitals, site, secrets, REPO / "dev" / "federated" / "keycloak")
    remove_stale_realms(realms, set(rendered))
    for name, realm in rendered.items():
        write(realms / name, json.dumps(realm, indent=2) + "\n", mode=0o600, owner=owner)


if __name__ == "__main__":
    main()

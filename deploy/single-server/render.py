#!/usr/bin/env python3
"""Renders the deployment into --out (default /opt/federated/run): compose.json, Caddyfile, vault/vault.hcl and realms/.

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
from fed.hospitals import read_env_file, read_hospitals, read_site  # noqa: E402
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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--site", default="/opt/federated/site.env")
    parser.add_argument("--hospitals", default=str(HERE / "hospitals.txt"))
    parser.add_argument("--secrets", default="/opt/federated/secrets/secrets.env")
    parser.add_argument("--out", default="/opt/federated/run")
    args = parser.parse_args()

    out = Path(args.out)
    hospitals = read_hospitals(args.hospitals)
    site = read_site(args.site)
    secrets = read_env_file(args.secrets)
    versions = read_env_file(REPO / "images" / "versions.env")

    write(out / "compose.json", json.dumps(render_compose(hospitals, site, versions), indent=2) + "\n")
    write(out / "Caddyfile", render_caddyfile(hospitals, site))
    (out / "vault").mkdir(parents=True, exist_ok=True)
    shutil.copyfile(HERE / "vault" / "vault.hcl", out / "vault" / "vault.hcl")
    print(out / "vault" / "vault.hcl")
    owner = KEYCLOAK_UID if os.geteuid() == 0 else None
    realms = out / "realms"
    realms.mkdir(mode=0o700, exist_ok=True)
    if owner is not None:
        os.chown(realms, owner, 0)
    for name, realm in render_realms(hospitals, site, secrets, REPO / "dev" / "federated" / "keycloak").items():
        write(realms / name, json.dumps(realm, indent=2) + "\n", mode=0o600, owner=owner)


if __name__ == "__main__":
    main()

#!/usr/bin/env python3
"""Writes every secret the deployment needs to <secrets-dir>/secrets.env (mode 600), for docker compose --env-file.

Run it again after adding a hospital: it adds only the missing secrets and never changes an existing line. It prints the
new names and values once, for your password manager; nothing else is printed or logged. DAAMS_API_KEY (from DAAMS) and the image
registry's robot account (from SRE) get empty lines to fill in by hand.
"""
import argparse
import base64
import os
import secrets
import string
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fed.hospitals import read_hospitals, read_site  # noqa: E402
from fed.secret_names import BY_HAND_FOR, is_encryption_key, secret_names  # noqa: E402

ALPHABET = string.ascii_letters + string.digits  # unquoted in connection strings and Keycloak files


def generate(name):
    if is_encryption_key(name):
        return base64.b64encode(secrets.token_bytes(32)).decode()
    return "".join(secrets.choice(ALPHABET) for _ in range(40))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--hospitals", required=True)
    parser.add_argument("--secrets-dir", required=True)
    parser.add_argument("--site", help="site.env: with ORCHESTRATOR=external, only this server's secrets")
    args = parser.parse_args()
    site = read_site(args.site) if args.site else {}

    os.makedirs(args.secrets_dir, mode=0o700, exist_ok=True)
    path = os.path.join(args.secrets_dir, "secrets.env")
    existing = open(path).read() if os.path.exists(path) else ""
    have = {line.split("=", 1)[0] for line in existing.splitlines() if "=" in line}

    new = [(name, generate(name)) for name in secret_names(read_hospitals(args.hospitals), site) if name not in have]
    for name in BY_HAND_FOR(site):
        if name not in have:
            new.append((name, ""))
            print(f"{name} is empty: fill it in by hand in {path} (see RUNBOOK.md)", file=sys.stderr)

    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, "a") as f:
        if existing and not existing.endswith("\n"):
            f.write("\n")
        for name, value in new:
            f.write(f"{name}={value}\n")
    for name, value in new:
        if value:
            print(f"{name}={value}")


if __name__ == "__main__":
    main()

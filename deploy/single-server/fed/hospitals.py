"""The hospital list (hospitals.txt): one line per hospital, `<name> <dataset_id> <seed_folder>`."""
import re
from dataclasses import dataclass

NAME = re.compile(r"^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")


@dataclass(frozen=True)
class Hospital:
    name: str
    dataset_id: str
    seed_folder: str
    index: int  # 1-based, in list order: it picks the hospital's tailnet ports


def env_key(name: str) -> str:
    """hospital-a gives HOSPITAL_A: the hospital's part of a secret's name."""
    return name.upper().replace("-", "_")


def read_hospitals(path) -> list[Hospital]:
    hospitals = []
    with open(path) as f:
        for number, line in enumerate(f, 1):
            line = line.split("#", 1)[0].strip()
            if not line:
                continue
            fields = line.split()
            if len(fields) != 3:
                raise ValueError(f"{path} line {number}: expected '<name> <dataset_id> <seed_folder>'")
            name, dataset_id, seed_folder = fields
            if not NAME.match(name):
                raise ValueError(f"{path} line {number}: hospital name '{name}' must be lower-case letters, digits and '-'")
            if any(h.name == name for h in hospitals):
                raise ValueError(f"{path} line {number}: hospital '{name}' is listed twice")
            hospitals.append(Hospital(name, dataset_id, seed_folder, len(hospitals) + 1))
    return hospitals


SITE_KEYS = ("PUBLIC_ORCHESTRATOR_HOST", "PUBLIC_AUTH_HOST", "TAILNET_HOST", "TAILSCALE_IP", "DAAMS_BASE_URL", "REPO_DIR")


def read_env_file(path) -> dict[str, str]:
    """NAME=value lines; blank lines and # comments are skipped."""
    values = {}
    with open(path) as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                name, value = line.split("=", 1)
                values[name.strip()] = value.strip()
    return values


def read_site(path) -> dict[str, str]:
    """The site file (site.env.example): every key in SITE_KEYS, non-empty."""
    site = read_env_file(path)
    missing = [k for k in SITE_KEYS if not site.get(k)]
    if missing:
        raise ValueError(f"{path}: set {', '.join(missing)}")
    return site

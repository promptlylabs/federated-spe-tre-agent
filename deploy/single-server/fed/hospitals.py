"""The hospital list (hospitals.txt): one line per hospital, `<name> <dataset_id> <seed_folder> [display name]`, and the
site file (site.env). The site's ORCHESTRATOR picks the mode: `local` (the default) runs the orchestrator on this server
too; `external` runs only the hospitals and the aggregator, against an orchestrator elsewhere (in the research environment)."""
import re
from dataclasses import dataclass

NAME = re.compile(r"^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")


@dataclass(frozen=True)
class Hospital:
    name: str
    dataset_id: str
    seed_folder: str
    index: int  # 1-based, in list order: it picks the hospital's tailnet ports
    display_name: str = ""  # for people (the Egress page); the name is used everywhere else

    @property
    def label(self) -> str:
        return self.display_name or self.name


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
            if len(fields) < 3:
                raise ValueError(f"{path} line {number}: expected '<name> <dataset_id> <seed_folder> [display name]'")
            name, dataset_id, seed_folder = fields[:3]
            display_name = " ".join(fields[3:])
            if not NAME.match(name):
                raise ValueError(f"{path} line {number}: hospital name '{name}' must be lower-case letters, digits and '-'")
            if any(h.name == name for h in hospitals):
                raise ValueError(f"{path} line {number}: hospital '{name}' is listed twice")
            hospitals.append(Hospital(name, dataset_id, seed_folder, len(hospitals) + 1, display_name))
    return hospitals


COMMON_KEYS = ("TAILNET_HOST", "TAILSCALE_IP", "REPO_DIR")
# The orchestrator on this server: its public hostnames and DAAMS's permit API.
LOCAL_KEYS = ("PUBLIC_ORCHESTRATOR_HOST", "PUBLIC_AUTH_HOST", "DAAMS_BASE_URL")
# The orchestrator elsewhere: Submission's and its Keycloak realm's https addresses, and its task-signing public key (a PEM
# file on this server) with the key's ID, as its operator gives them.
EXTERNAL_KEYS = ("ORCHESTRATOR_URL", "AUTH_URL", "TASK_SIGNING_KEY_FILE", "TASK_SIGNING_KEY_ID")
MODES = ("local", "external")


def is_external(site) -> bool:
    return site.get("ORCHESTRATOR", "local") == "external"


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
    """The site file (site.env.example): ORCHESTRATOR (local or external, default local), and every key its mode needs,
    non-empty. External addresses must be https."""
    site = read_env_file(path)
    site.setdefault("ORCHESTRATOR", "local")
    if site["ORCHESTRATOR"] not in MODES:
        raise ValueError(f"{path}: ORCHESTRATOR must be one of {', '.join(MODES)}")
    needed = COMMON_KEYS + (EXTERNAL_KEYS if is_external(site) else LOCAL_KEYS)
    missing = [k for k in needed if not site.get(k)]
    if missing:
        raise ValueError(f"{path}: set {', '.join(missing)}")
    plain = [k for k in ("ORCHESTRATOR_URL", "AUTH_URL") if is_external(site) and not site[k].startswith("https://")]
    if plain:
        raise ValueError(f"{path}: {', '.join(plain)} must start with https://")
    return site

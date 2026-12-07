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

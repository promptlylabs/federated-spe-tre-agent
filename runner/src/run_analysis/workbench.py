"""The researcher's workbench in a federated SPE: the study's task folder, the templates and the synthetic data.

The research environment names the two folders in environment variables. Their names are placeholders until the
research environment gives its own, and are named only here.
"""

import os
import shutil
import sys
from pathlib import Path

import pandas

from run_analysis.dataset import find_files, load_schema, read_dataset
from run_analysis.errors import AnalysisError

# The same folder as notebook.TEMPLATE_DIR (not imported from there: notebook imports check, which imports this).
TEMPLATE_DIR = Path(__file__).parent / "templates"

# The study's task folder on the federated volume: Lake Admin reads analysis.py from it.
TASK_DIR_VAR = "FEDERATED_TASK_DIR"
# The folder the research environment puts the synthetic data in: one subfolder per dataset, each with one CSV and its schema.json.
SYNTHETIC_DIR_VAR = "FEDERATED_SYNTHETIC_DIR"

TEMPLATES = ("analysis.py", "notebook_analysis.ipynb")


def task_dir() -> Path | None:
    """The task folder, when the variable is set and the folder exists; otherwise None."""
    value = os.environ.get(TASK_DIR_VAR)
    if not value:
        return None
    folder = Path(value)
    return folder if folder.is_dir() else None


def place_templates(folder: Path | None = None) -> list[Path]:
    """Copies each template the task folder doesn't have yet; never changes a file that is there. Returns the files
    written. A missing or read-only folder writes nothing and raises nothing: the workbench must start regardless."""
    folder = folder if folder is not None else task_dir()
    written: list[Path] = []
    if folder is None or not folder.is_dir():
        # Logged, so a variable the research environment names differently shows in the workbench's log instead of silently placing nothing.
        print(f"run_analysis: no templates placed: {TASK_DIR_VAR} is "
              + (f"{os.environ[TASK_DIR_VAR]!r}, not a folder" if os.environ.get(TASK_DIR_VAR) else "not set"),
              file=sys.stderr)
        return written
    for name in TEMPLATES:
        target = folder / name
        try:
            # "x": created only if it doesn't exist, so a file the researcher made meanwhile is never overwritten.
            with open(target, "xb") as out, open(TEMPLATE_DIR / name, "rb") as template:
                shutil.copyfileobj(template, out)
        except FileExistsError:
            continue
        except OSError:
            return written
        written.append(target)
    return written


def load_synthetic(name: str | None = None) -> pandas.DataFrame:
    """The synthetic copy of a dataset, loaded as run-analysis loads a hospital's dataset (its CSV checked against its
    schema.json), so the columns and types are the ones site_analysis gets. name may be left out when there is one."""
    value = os.environ.get(SYNTHETIC_DIR_VAR)
    root = Path(value) if value else None
    if root is None or not root.is_dir():
        raise AnalysisError("dataset_not_found", f"{SYNTHETIC_DIR_VAR} does not name the folder with the synthetic data")
    # Hidden folders (.ipynb_checkpoints, which Jupyter makes) are not datasets.
    names = sorted(p.name for p in root.iterdir() if p.is_dir() and not p.name.startswith("."))
    if name is None:
        if not names:
            raise AnalysisError("dataset_not_found", f"no synthetic dataset in {root}")
        if len(names) > 1:
            raise AnalysisError("ambiguous_dataset", "more than one synthetic dataset; name one: " + ", ".join(names))
        name = names[0]
    elif name not in names:
        raise AnalysisError("dataset_not_found", f"no synthetic dataset {name!r}; there are: " + ", ".join(names))
    csv_path, schema_path = find_files(root / name)
    return read_dataset(csv_path, load_schema(schema_path))

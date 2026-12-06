import os

import pytest

from run_analysis import check, notebook, workbench
from run_analysis.errors import AnalysisError
from run_analysis.notebook import TEMPLATE_DIR

FILLED = "def site_analysis(df):\n    return {'n': len(df)}\n\n\ndef aggregate(results):\n    return {'n': sum(r['n'] for r in results)}\n"


@pytest.fixture
def task_folder(tmp_path, monkeypatch):
    folder = tmp_path / "task"
    folder.mkdir()
    monkeypatch.setenv(workbench.TASK_DIR_VAR, str(folder))
    return folder


def test_place_templates_copies_both_into_the_task_folder(task_folder):
    written = workbench.place_templates()
    assert sorted(p.name for p in written) == sorted(workbench.TEMPLATES)
    for name in workbench.TEMPLATES:
        assert (task_folder / name).read_bytes() == (TEMPLATE_DIR / name).read_bytes()


def test_place_templates_never_overwrites(task_folder):
    (task_folder / "analysis.py").write_text("mine")
    written = workbench.place_templates()
    assert [p.name for p in written] == ["notebook_analysis.ipynb"]
    assert (task_folder / "analysis.py").read_text() == "mine"


def test_place_templates_does_nothing_without_a_usable_folder(tmp_path, monkeypatch, capsys):
    monkeypatch.delenv(workbench.TASK_DIR_VAR, raising=False)
    assert workbench.place_templates() == []
    assert f"{workbench.TASK_DIR_VAR} is not set" in capsys.readouterr().err
    monkeypatch.setenv(workbench.TASK_DIR_VAR, str(tmp_path / "not-mounted"))
    assert workbench.place_templates() == []
    assert "not-mounted" in capsys.readouterr().err
    locked = tmp_path / "locked"
    locked.mkdir()
    locked.chmod(0o555)
    try:
        if os.access(locked, os.W_OK):
            pytest.skip("running as root: a read-only folder is still writable")
        monkeypatch.setenv(workbench.TASK_DIR_VAR, str(locked))
        assert workbench.place_templates() == []
    finally:
        locked.chmod(0o755)


def test_check_analysis_defaults_to_the_task_folder(task_folder, monkeypatch):
    (task_folder / "analysis.py").write_text(FILLED)
    assert check.main([]) == 0
    monkeypatch.delenv(workbench.TASK_DIR_VAR)
    assert check.main([]) == 2


def test_an_explicit_path_wins_over_the_task_folder(task_folder, make_code):
    (task_folder / "analysis.py").write_text("this is not python (")
    assert check.main([str(make_code(FILLED))]) == 0


def test_convert_notebook_defaults_to_the_task_folder(task_folder):
    workbench.place_templates()
    (task_folder / "analysis.py").unlink()
    assert notebook.main([]) == 1  # converted, then refused as the untouched template
    assert (task_folder / "analysis.py").read_text().startswith("# Generated from notebook_analysis.ipynb")


def test_load_synthetic(tmp_path, monkeypatch, make_dataset):
    monkeypatch.delenv(workbench.SYNTHETIC_DIR_VAR, raising=False)
    with pytest.raises(AnalysisError, match=workbench.SYNTHETIC_DIR_VAR):
        workbench.load_synthetic()

    root = tmp_path / "synthetic"
    root.mkdir()
    monkeypatch.setenv(workbench.SYNTHETIC_DIR_VAR, str(root))
    with pytest.raises(AnalysisError, match="no synthetic dataset"):
        workbench.load_synthetic()

    dataset = make_dataset("age,sex\n30,F\n41,M\n", [{"name": "age", "type": "integer"}, {"name": "sex", "type": "string"}])
    dataset.rename(root / "cohort")
    df = workbench.load_synthetic()
    assert list(df.columns) == ["age", "sex"] and len(df) == 2

    # Jupyter's checkpoints folder is not a second dataset.
    (root / ".ipynb_checkpoints").mkdir()
    assert len(workbench.load_synthetic()) == 2

    (root / "other").mkdir()
    with pytest.raises(AnalysisError, match="cohort.*other"):
        workbench.load_synthetic()
    assert len(workbench.load_synthetic("cohort")) == 2

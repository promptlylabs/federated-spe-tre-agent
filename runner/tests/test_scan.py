import pytest

from run_analysis import check, scan

needs_semgrep = pytest.mark.skipif(not scan.installed(),
                                   reason="needs Semgrep and the rules (the test stage of runner/Dockerfile has them)")

SOCKET = "import socket\n\n\ndef site_analysis(df):\n    return {'n': len(df)}\n"


@needs_semgrep
def test_clean_code_has_no_findings():
    assert scan.scan(b"import pandas\nimport statsmodels.api as sm\n") == []


@needs_semgrep
def test_findings_are_worded_as_the_hospital_words_them():
    assert scan.scan(SOCKET.encode()) == ["import-not-allowed line 1: 'socket' is not on this hospital's list of allowed imports"]
    findings = scan.scan(b'x = eval("1")\n')
    assert len(findings) == 1 and findings[0].startswith("dynamic-code line 1: ")


def test_no_semgrep_means_no_scan(monkeypatch, tmp_path):
    monkeypatch.setattr(scan, "SEMGREP", tmp_path / "missing")
    assert scan.scan(SOCKET.encode()) is None


@needs_semgrep
def test_check_analysis_refuses_what_the_scan_finds(make_code, capsys):
    assert check.main([str(make_code(SOCKET))]) == 1
    assert "import-not-allowed line 1" in capsys.readouterr().out


def test_check_analysis_without_semgrep_says_so_and_goes_on(make_code, capsys, monkeypatch, tmp_path):
    # Outside the workbench (no rules' folder), a missing Semgrep only skips the scan.
    monkeypatch.setattr(scan, "SEMGREP", tmp_path / "missing")
    monkeypatch.setattr(scan, "RULES", tmp_path / "no-federated" / "scan-rules.yaml")
    assert check.main([str(make_code("def site_analysis(df):\n    return {'n': len(df)}\n"))]) == 0
    assert "no code scan:" in capsys.readouterr().out


@needs_semgrep
@pytest.mark.parametrize("code, line", [
    (b"# -*- coding: utf-7 -*-\nx = 1  # +AAo-import socket\n", 1),
    (b"#!/usr/bin/env python\n# vim: set fileencoding=latin-1 :\n", 2),
    (b"x = 1\r# coding: utf-7\n", 2),
])
def test_an_encoding_other_than_utf8_is_refused_as_at_a_hospital(code, line):
    assert scan.scan(code) == [f"encoding-not-utf8 line {line}: declares an encoding other than UTF-8, so the scan can't "
                               "read the code Python would run"]


@needs_semgrep
def test_a_utf8_declaration_is_fine():
    assert scan.scan(b"# -*- coding: utf-8 -*-\nimport pandas\n") == []


@needs_semgrep
def test_a_file_not_named_py_is_scanned_like_analysis_py(tmp_path, capsys):
    code = tmp_path / "analysis.txt"
    code.write_text(SOCKET)
    assert check.main([str(code)]) == 1
    assert "import-not-allowed line 1" in capsys.readouterr().out


def test_in_the_workbench_a_missing_semgrep_fails_the_check(make_code, capsys, monkeypatch, tmp_path):
    rules = tmp_path / "federated" / "scan-rules.yaml"
    rules.parent.mkdir()
    monkeypatch.setattr(scan, "RULES", rules)
    monkeypatch.setattr(scan, "SEMGREP", tmp_path / "missing")
    assert check.main([str(make_code("def site_analysis(df):\n    return {'n': len(df)}\n"))]) == 1
    assert "could not run" in capsys.readouterr().out

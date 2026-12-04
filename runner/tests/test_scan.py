import pytest

from run_analysis import check, scan

pytestmark = pytest.mark.skipif(not scan.SEMGREP.exists() or not scan.RULES.exists(),
                                reason="needs Semgrep and the rules (the test stage of runner/Dockerfile has them)")

SOCKET = "import socket\n\n\ndef site_analysis(df):\n    return {'n': len(df)}\n"


def test_clean_code_has_no_findings():
    assert scan.scan(b"import pandas\nimport statsmodels.api as sm\n") == []


def test_findings_are_worded_as_the_hospital_words_them():
    assert scan.scan(SOCKET.encode()) == ["import-not-allowed line 1: 'socket' is not on this hospital's list of allowed imports"]
    findings = scan.scan(b'x = eval("1")\n')
    assert len(findings) == 1 and findings[0].startswith("dynamic-code line 1: ")


def test_no_semgrep_means_no_scan(monkeypatch, tmp_path):
    monkeypatch.setattr(scan, "SEMGREP", tmp_path / "missing")
    assert scan.scan(SOCKET.encode()) is None


def test_check_analysis_refuses_what_the_scan_finds(make_code, capsys):
    assert check.main([str(make_code(SOCKET))]) == 1
    assert "import-not-allowed line 1" in capsys.readouterr().out


def test_check_analysis_without_semgrep_says_so_and_goes_on(make_code, capsys, monkeypatch, tmp_path):
    monkeypatch.setattr(scan, "SEMGREP", tmp_path / "missing")
    assert check.main([str(make_code("def site_analysis(df):\n    return {'n': len(df)}\n"))]) == 0
    assert "no code scan:" in capsys.readouterr().out

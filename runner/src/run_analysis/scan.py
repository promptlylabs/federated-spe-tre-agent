"""The hospitals' default code scan, run in the researcher's SPE before submission.

The same Semgrep, rules, arguments and wording as the Agent's SemgrepCodeScanner, so code a hospital's default scan
refuses is refused here first, with the same message. A hospital with its own rules may still refuse more.
"""

import json
import os
import subprocess
import tempfile
from pathlib import Path

from run_analysis.errors import AnalysisError

SEMGREP = Path("/opt/semgrep/bin/semgrep")
RULES = Path("/opt/app-root/share/federated/scan-rules.yaml")
TIMEOUT_SECONDS = 60

# SemgrepCodeScanner.ParseErrorTypes, ParseErrorRuleId and ParseErrorMessage.
_PARSE_ERROR_TYPES = {"PartialParsing", "Syntax error", "Lexical error", "Other syntax error"}
_PARSE_ERROR = ("parse-error", "the code could not be parsed")


def scan(source: bytes, name: str = "analysis.py") -> list[str] | None:
    """The findings, each "<rule-id> line <n>: <message>", sorted by line; [] when the code is clean; None when
    Semgrep or the rules are not installed here."""
    if not SEMGREP.is_file() or not RULES.is_file():
        return None
    with tempfile.TemporaryDirectory(prefix="code-scan-") as tmp:
        code = Path(tmp) / name
        code.write_bytes(source)
        env = dict(os.environ, XDG_CONFIG_HOME=os.path.join(tmp, "config"),
                   SEMGREP_SETTINGS_FILE=os.path.join(tmp, "config", "settings.yml"),
                   SEMGREP_LOG_FILE=os.path.join(tmp, "semgrep.log"),
                   SEMGREP_VERSION_CACHE_PATH=os.path.join(tmp, "version-cache"),
                   SEMGREP_ENABLE_VERSION_CHECK="0", SEMGREP_SEND_METRICS="off")
        try:
            done = subprocess.run(
                [str(SEMGREP), "--config", str(RULES), "--json", "--metrics=off", "--disable-version-check",
                 "--no-git-ignore", "--disable-nosem", str(code)],
                cwd=tmp, env=env, capture_output=True, timeout=TIMEOUT_SECONDS)
        except subprocess.TimeoutExpired:
            raise AnalysisError("scan_failed", f"the code scan could not run: it took longer than {TIMEOUT_SECONDS} seconds")
        try:
            output = json.loads(done.stdout)
        except json.JSONDecodeError:
            raise AnalysisError("scan_failed", f"the code scan could not run (exit {done.returncode})")
    findings = set()
    for error in output.get("errors", []):
        kind = error.get("type")
        kind = kind[0] if isinstance(kind, list) else kind
        if kind not in _PARSE_ERROR_TYPES:
            raise AnalysisError("scan_failed", f"the code scan could not run: {kind}")
        spans = error.get("spans") or []
        findings.add((spans[0]["start"]["line"] if spans else 1, *_PARSE_ERROR))
    if done.returncode != 0:
        raise AnalysisError("scan_failed", f"the code scan could not run (exit {done.returncode})")
    for match in output.get("results", []):
        rule = match["check_id"].rsplit(".", 1)[-1]
        findings.add((match["start"]["line"], rule, match["extra"]["message"]))
    return [f"{rule} line {line}: {message}" for line, rule, message in sorted(findings)]

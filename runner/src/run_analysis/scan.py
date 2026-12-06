"""The hospitals' default code scan, run in the researcher's SPE before submission.

The same Semgrep, rules, arguments and wording as the Agent's SemgrepCodeScanner, so code a hospital's default scan
refuses is refused here first, with the same message. A hospital with its own rules may still refuse more.
"""

import json
import os
import re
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

# SemgrepCodeScanner.NonUtf8EncodingLine and CodeScanMessages.Encoding*: Python decodes the file with the encoding a
# comment on line 1 or 2 declares, while Semgrep reads UTF-8, so under another encoding code can hide from the scan.
_ENCODING_DECLARATION = re.compile(r"^[ \t\f]*#.*?coding[:=][ \t]*([-\w.]+)")
_UTF8_NAME = re.compile(r"^utf[-_]?8$", re.IGNORECASE)
_ENCODING = ("encoding-not-utf8", "declares an encoding other than UTF-8, so the scan can't read the code Python would run")


def non_utf8_encoding_line(code: str) -> int | None:
    """The line (1 or 2) of an encoding declaration other than UTF-8, or None. Lines are split both on "\n" alone and
    on any line ending, so the check holds whichever way Python splits them."""
    for lines in (code.split("\n", 2), re.split(r"\r\n|\r|\n", code, maxsplit=2)):
        for number, line in enumerate(lines[:2], start=1):
            match = _ENCODING_DECLARATION.match(line)
            if match and not _UTF8_NAME.match(match.group(1)):
                return number
    return None


def installed() -> bool:
    """Whether Semgrep and the rules are here."""
    return SEMGREP.is_file() and RULES.is_file()


def in_workbench() -> bool:
    """Whether this is the federated workbench, whose image puts the rules' folder in place."""
    return RULES.parent.is_dir()


def scan(source: bytes) -> list[str] | None:
    """The findings, each "<rule-id> line <n>: <message>", sorted by line; [] when the code is clean; None when
    Semgrep or the rules are not installed here."""
    if not installed():
        return None
    # As the Agent: refused before Semgrep runs, whose result could not be trusted.
    line = non_utf8_encoding_line(source.decode("utf-8", errors="replace"))
    if line is not None:
        return [f"{_ENCODING[0]} line {line}: {_ENCODING[1]}"]
    with tempfile.TemporaryDirectory(prefix="code-scan-") as tmp:
        # Always analysis.py, as the Agent writes it: Semgrep skips a file whose name is not Python's.
        code = Path(tmp) / "analysis.py"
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

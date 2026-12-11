import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from fed.caddy import render_caddyfile  # noqa: E402
from fixtures import HOSPITALS, SITE  # noqa: E402

TS = SITE["TAILNET_HOST"]
DAAMS_ROUTES = ["/v1/tasks", "/v1/tasks/*", "/v1/service-info", "/api/FederatedTask/GetStudyResult", "/api/FederatedTask/Halt"]
TOKEN_ROUTES = ["/realms/Orchestrator/protocol/openid-connect/token", "/realms/Orchestrator/protocol/openid-connect/certs",
                "/realms/Orchestrator/.well-known/openid-configuration"]


def blocks(caddyfile):
    """Top-level site blocks: {address: body}."""
    return dict(re.findall(r"^(\S[^\n{]*?) \{\n(.*?)^\}", caddyfile, re.M | re.S))


class CaddyTests(unittest.TestCase):
    def setUp(self):
        self.blocks = blocks(render_caddyfile(HOSPITALS, SITE))

    def assert_allow_list(self, body, routes, upstream):
        self.assertEqual([" ".join(routes)], re.findall(r"@allowed path (.+)", body))
        self.assertIn(f"reverse_proxy {upstream}", body)
        self.assertRegex(body, r"handle \{\n\s+respond 404\n\s+\}")
        self.assertEqual(1, body.count("reverse_proxy"))

    def test_public_orchestrator_site_allows_only_daams_routes(self):
        self.assert_allow_list(self.blocks[SITE["PUBLIC_ORCHESTRATOR_HOST"]], DAAMS_ROUTES, "submission-api:8080")

    def test_public_auth_site_allows_only_the_orchestrator_token_routes(self):
        self.assert_allow_list(self.blocks[SITE["PUBLIC_AUTH_HOST"]], TOKEN_ROUTES, "keycloak:8080")

    def test_tailnet_sites_listen_only_on_tailnet_ports(self):
        tailnet = {address: body for address, body in self.blocks.items() if TS in address}
        self.assertEqual({f"https://{TS}:{p}" for p in (8440, 8441, 8442, 8450, 8451, 8452)}, set(tailnet))
        self.assertIn("reverse_proxy egress-ui-hospital-a:8080", tailnet[f"https://{TS}:8441"])
        self.assertIn("reverse_proxy egress-api-hospital-a:8080", tailnet[f"https://{TS}:8451"])
        self.assertEqual({SITE["PUBLIC_ORCHESTRATOR_HOST"], SITE["PUBLIC_AUTH_HOST"]}, set(self.blocks) - set(tailnet))

    def test_render_prints_no_secret_values(self):
        work = Path(tempfile.mkdtemp())
        (work / "site.env").write_text("".join(f"{k}={v}\n" for k, v in SITE.items()))
        (work / "hospitals.txt").write_text("hospital-a t2d_hospital_a dev/federated/data/demo/hospital-a\n")
        subprocess.run([sys.executable, str(HERE / "make_secrets.py"), "--hospitals", work / "hospitals.txt",
                        "--secrets-dir", work / "secrets"], capture_output=True, check=True)
        secrets = [l.split("=", 1)[1] for l in (work / "secrets" / "secrets.env").read_text().splitlines() if l.split("=", 1)[1]]

        run = subprocess.run([sys.executable, str(HERE / "render.py"), "--site", work / "site.env", "--hospitals", work / "hospitals.txt",
                              "--secrets", work / "secrets" / "secrets.env", "--out", work / "run"], capture_output=True, text=True, check=True)

        for value in secrets:
            self.assertNotIn(value, run.stdout + run.stderr)
        for name in ("compose.json", "Caddyfile", "vault/vault.hcl", "realms/Orchestrator-realm.json"):
            self.assertTrue((work / "run" / name).exists(), name)
        self.assertEqual(0o600, os.stat(work / "run" / "realms" / "hospital-a-egress-realm.json").st_mode & 0o777)


if __name__ == "__main__":
    unittest.main()

"""ORCHESTRATOR=external: this server runs only the hospitals and the aggregator; the orchestrator (Submission, its Keycloak
realm, Vault, its bucket) runs elsewhere, in the research environment. The local mode stays as it is (the other test files)."""
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from fed.caddy import render_caddyfile  # noqa: E402
from fed.compose import render_compose  # noqa: E402
from fed.hospitals import read_hospitals, read_site  # noqa: E402
from fed.realms import render_realms  # noqa: E402
from fed.secret_names import BY_HAND_FOR, secret_names  # noqa: E402
from fixtures import EXTERNAL_SITE, HOSPITALS, SITE, VERSIONS  # noqa: E402

REPO = Path(__file__).resolve().parents[3]
ORCHESTRATOR_SERVICES = {"submission-api", "vault", "rustfs-orchestrator", "seed-tres"}


def _secrets(hospitals):
    return {name: "x" for name in secret_names(hospitals, SITE)}


class ExternalComposeTests(unittest.TestCase):
    def setUp(self):
        self.services = render_compose(HOSPITALS, EXTERNAL_SITE, VERSIONS)["services"]

    def test_no_orchestrator_service_runs_here(self):
        self.assertFalse(ORCHESTRATOR_SERVICES & set(self.services))
        for name in ("keycloak", "postgres-orchestrator", "aggregator", "node-keys", "aggregator-keys"):
            self.assertIn(name, self.services)  # the hospitals' realms, the aggregator's database and the node keys stay

    def test_nodes_call_the_external_orchestrator(self):
        for name in ("agent-hospital-a", "agent-hospital-b", "aggregator"):
            env = self.services[name]["environment"]
            self.assertEqual("https://orchestrator.example.min-saude.pt", env["ApiEndpoints__SubmissionApiUrl"], name)
            self.assertEqual("https://auth.example.min-saude.pt/realms/Orchestrator", env["SubmissionKeyCloakSettings__BaseUrl"], name)
            self.assertEqual("https", env["SubmissionKeyCloakSettings__Protocol"], name)
            self.assertEqual("auth.example.min-saude.pt", env["SubmissionKeyCloakSettings__Server"], name)
            self.assertEqual("true", env["SubmissionKeyCloakSettings__RequireHttpsMetadata"], name)
            self.assertNotIn("submission-api", json.dumps(self.services[name]), name)
        self.assertEqual("https://auth.example.min-saude.pt/realms/Orchestrator",
                         self.services["aggregator"]["environment"]["TreKeyCloakSettings__Authority"])

    def test_hospitals_trust_the_orchestrators_task_signing_key_from_the_site(self):
        agent = self.services["agent-hospital-a"]
        self.assertIn("./trusted-keys.json:/signing/trusted-keys.json:ro", agent["volumes"])
        self.assertFalse([v for v in agent["volumes"] if v.startswith("signing-public")])

    def test_node_keys_are_exported_for_the_orchestrators_operator_not_registered(self):
        keys = self.services["node-keys"]
        self.assertEqual("export", keys["environment"]["NODE_KEYS_MODE"])
        self.assertNotIn("ADMIN_PASSWORD", keys["environment"])
        self.assertIn("./node-keys:/export", keys["volumes"])
        self.assertEqual({}, keys.get("depends_on", {}))
        self.assertEqual("none", keys["network_mode"])

    def test_nothing_is_published_to_the_internet(self):
        ports = self.services["caddy"]["ports"]
        self.assertFalse([p for p in ports if not p.startswith("${TAILSCALE_IP}:")])
        self.assertNotIn("${TAILSCALE_IP}:8450:8450", ports)  # no Submission here

    def test_a_display_name_reaches_the_egress_page_and_the_nif_stays_the_name(self):
        with tempfile.NamedTemporaryFile("w", suffix=".txt", delete=False) as f:
            f.write("599900008 300529d7-f283-47c3-97b9-9a4dcfd4b8b3 dev/federated/data/demo/hospital-a Demo A\n")
        hospitals = read_hospitals(f.name)
        services = render_compose(hospitals, EXTERNAL_SITE, VERSIONS)["services"]
        self.assertEqual("Demo A", services["egress-ui-599900008"]["environment"]["HospitalName"])
        self.assertEqual("599900008", services["agent-599900008"]["environment"]["TreName"])
        self.assertEqual("tre-599900008", services["agent-599900008"]["environment"]["SubmissionKeyCloakSettings__ClientId"])
        self.assertIn("s3://federated-datasets/dataset/300529d7-f283-47c3-97b9-9a4dcfd4b8b3/", services["seed-dataset-599900008"]["command"][0])


class ExternalSiteTests(unittest.TestCase):
    def _read(self, text):
        with tempfile.NamedTemporaryFile("w", suffix=".env", delete=False) as f:
            f.write(text)
        return read_site(f.name)

    def test_external_needs_the_orchestrators_addresses_and_signing_key_not_the_public_hosts(self):
        base = "ORCHESTRATOR=external\nTAILNET_HOST=t\nTAILSCALE_IP=1.2.3.4\nREPO_DIR=/r\n"
        with self.assertRaises(ValueError) as e:
            self._read(base)
        for key in ("ORCHESTRATOR_URL", "AUTH_URL", "TASK_SIGNING_KEY_FILE", "TASK_SIGNING_KEY_ID"):
            self.assertIn(key, str(e.exception))
        site = self._read(base + "ORCHESTRATOR_URL=https://o\nAUTH_URL=https://a/realms/Orchestrator\n"
                                 "TASK_SIGNING_KEY_FILE=/k.pem\nTASK_SIGNING_KEY_ID=task-signing:1\n")
        self.assertEqual("external", site["ORCHESTRATOR"])

    def test_external_addresses_must_be_https(self):
        with self.assertRaises(ValueError) as e:
            self._read("ORCHESTRATOR=external\nTAILNET_HOST=t\nTAILSCALE_IP=1.2.3.4\nREPO_DIR=/r\nORCHESTRATOR_URL=http://o\n"
                       "AUTH_URL=https://a/realms/Orchestrator\nTASK_SIGNING_KEY_FILE=/k.pem\nTASK_SIGNING_KEY_ID=task-signing:1\n")
        self.assertIn("ORCHESTRATOR_URL", str(e.exception))

    def test_an_unknown_mode_is_refused(self):
        with self.assertRaises(ValueError):
            self._read("ORCHESTRATOR=remote\n")

    def test_the_lab_hospitals_file_names_the_hospitals_by_nif(self):
        hospitals = read_hospitals(REPO / "deploy" / "single-server" / "hospitals.lab.txt")
        self.assertEqual(["599900008", "599900016", "599900024"], [h.name for h in hospitals])
        self.assertEqual(["Demo A", "Demo B", "Demo C"], [h.display_name for h in hospitals])
        self.assertEqual("300529d7-f283-47c3-97b9-9a4dcfd4b8b3", hospitals[0].dataset_id)


class ExternalRealmsCaddySecretsTests(unittest.TestCase):
    def test_no_orchestrator_realm_here(self):
        realms = render_realms(HOSPITALS, EXTERNAL_SITE, _secrets(HOSPITALS), REPO / "dev" / "federated" / "keycloak")
        self.assertNotIn("Orchestrator-realm.json", realms)
        self.assertIn("hospital-a-egress-realm.json", realms)

    def test_caddy_serves_only_the_tailnet_sites_of_keycloak_and_the_hospitals(self):
        caddyfile = render_caddyfile(HOSPITALS, EXTERNAL_SITE)
        for public in (SITE["PUBLIC_ORCHESTRATOR_HOST"], SITE["PUBLIC_AUTH_HOST"], "submission-api", ":8450"):
            self.assertNotIn(public, caddyfile)
        self.assertIn(":8440", caddyfile)
        self.assertIn("egress-ui-hospital-a", caddyfile)

    def test_only_the_secrets_this_server_uses_are_generated(self):
        names = set(secret_names(HOSPITALS, EXTERNAL_SITE))
        for gone in ("ORCHESTRATOR_API_SECRET", "ORCHESTRATOR_ADMIN_PASSWORD", "KEYCLOAK_REALM_ADMIN_PASSWORD",
                     "DAAMS_CLIENT_SECRET", "RUSTFS_ORCHESTRATOR_ACCESS_KEY", "RUSTFS_ORCHESTRATOR_SECRET_KEY"):
            self.assertNotIn(gone, names)
        for kept in ("KEYCLOAK_ADMIN_PASSWORD", "PG_ORCHESTRATOR_PASSWORD", "AGGREGATOR_C4GH_PASSPHRASE", "PG_HOSPITAL_A_PASSWORD"):
            self.assertIn(kept, names)
        self.assertNotIn("DAAMS_API_KEY", BY_HAND_FOR(EXTERNAL_SITE))
        self.assertIn("DAAMS_API_KEY", BY_HAND_FOR(SITE))


if __name__ == "__main__":
    unittest.main()


class ExternalRenderTests(unittest.TestCase):
    def test_trusted_keys_hold_the_sites_task_signing_key_under_its_id(self):
        import render
        with tempfile.NamedTemporaryFile("w", suffix=".pem", delete=False) as f:
            f.write("-----BEGIN PUBLIC KEY-----\nMFkw\n-----END PUBLIC KEY-----\n")
        trusted = json.loads(render.trusted_keys({**EXTERNAL_SITE, "TASK_SIGNING_KEY_FILE": f.name}))
        self.assertEqual({"task-signing:1": "-----BEGIN PUBLIC KEY-----\nMFkw\n-----END PUBLIC KEY-----\n"}, trusted)

    def test_a_task_signing_file_that_is_not_a_public_key_is_refused(self):
        import render
        with tempfile.NamedTemporaryFile("w", suffix=".pem", delete=False) as f:
            f.write("-----BEGIN PRIVATE KEY-----\nMIGH\n-----END PRIVATE KEY-----\n")
        with self.assertRaises(ValueError):
            render.trusted_keys({**EXTERNAL_SITE, "TASK_SIGNING_KEY_FILE": f.name})

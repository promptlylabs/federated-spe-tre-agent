import json
import re
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from fed.compose import render_compose  # noqa: E402
from fed.hospitals import env_key  # noqa: E402
from fed.secret_names import DAAMS_API_KEY, secret_names  # noqa: E402
from fixtures import HOSPITALS, SITE, VERSIONS  # noqa: E402

TS = SITE["TAILNET_HOST"]


class ComposeTests(unittest.TestCase):
    def setUp(self):
        self.compose = render_compose(HOSPITALS, SITE, VERSIONS)
        self.services = self.compose["services"]

    def test_only_caddy_publishes_ports_and_tailnet_ports_bind_the_tailscale_ip(self):
        published = {name for name, s in self.services.items() if s.get("ports")}
        self.assertEqual({"caddy"}, published)
        self.assertEqual(["80:80", "443:443"] + [f"${{TAILSCALE_IP}}:{p}:{p}" for p in (8440, 8441, 8442, 8450, 8451, 8452)],
                         self.services["caddy"]["ports"])

    def test_hospital_services_join_only_their_own_network(self):
        everywhere = {"orchestrator", "hosp-hospital-a", "hosp-hospital-b"}
        for name, service in self.services.items():
            networks = set(service.get("networks", {}))
            if name.endswith("-hospital-a"):
                self.assertEqual({"hosp-hospital-a"}, networks, name)
            elif name in ("submission-api", "keycloak", "caddy"):
                self.assertEqual(everywhere, networks, name)
            elif name in ("vault", "aggregator", "rustfs-orchestrator", "postgres-orchestrator"):
                self.assertEqual({"orchestrator"}, networks, name)

    def test_only_a_hospitals_own_services_hold_its_bucket_credentials(self):
        # Spec TC-31 and TC-32: the orchestrator, the aggregator and the other hospitals have no credentials for a
        # hospital's bucket, and (above) no network to it. Only that hospital's own services read its datasets.
        for hospital in HOSPITALS:
            keys = [f"${{RUSTFS_{env_key(hospital.name)}_{part}}}" for part in ("ACCESS_KEY", "SECRET_KEY")]
            holders = {name for name, service in self.services.items() if any(k in json.dumps(service) for k in keys)}
            self.assertIn(f"rustfs-{hospital.name}", holders)
            self.assertIn(f"agent-{hospital.name}", holders)
            self.assertEqual(set(), {name for name in holders if not name.endswith(f"-{hospital.name}")}, hospital.name)

    def test_no_dev_values_reach_the_deployment(self):
        text = json.dumps(self.compose)
        for dev in ("dev-", "fake-daams", "start-dev", '"DemoMode": "true"', 'SeedDemoData": "true"', "localhost",
                    "rustfsadmin", "Password=postgres;"):
            self.assertNotIn(dev, text)

    def test_every_variable_is_a_generated_secret_or_a_site_or_version_value(self):
        allowed = set(secret_names(HOSPITALS)) | {DAAMS_API_KEY, "TAILSCALE_IP", "SPMS_TAG", "RUNNER_VERSION"}
        used = set(re.findall(r"\$\{([A-Z0-9_]+)\}", json.dumps(self.compose)))
        self.assertEqual(set(), used - allowed)

    def test_submission_points_at_daams_and_has_the_fixed_address(self):
        submission = self.services["submission-api"]
        self.assertEqual(SITE["DAAMS_BASE_URL"], submission["environment"]["DaamsSettings__BaseUrl"])
        self.assertEqual("${DAAMS_API_KEY}", submission["environment"]["DaamsSettings__ApiKey"])
        self.assertEqual("172.31.240.10", submission["networks"]["orchestrator"]["ipv4_address"])

    def test_agents_check_issuers_at_the_tailnet_urls(self):
        env = self.services["agent-hospital-a"]["environment"]
        self.assertEqual(f"https://{TS}:8440/realms/hospital-a-tre", env["TreKeyCloakSettings__Authority"])
        self.assertEqual(f"https://{TS}:8440/realms/hospital-a-egress", env["DataEgressKeyCloakSettings__Authority"])
        self.assertEqual("http://keycloak:8080/realms/hospital-a-tre/.well-known/openid-configuration",
                         env["TreKeyCloakSettings__MetadataAddress"])
        self.assertEqual("hospital-a", env["TreName"])

    def test_a_published_runner_image_replaces_the_build(self):
        image = "harbor.example/federated-spe/federated-runner:2.0.1@sha256:" + "a" * 64
        services = render_compose(HOSPITALS, {**SITE, "RUNNER_IMAGE": image}, VERSIONS)["services"]

        self.assertFalse({"spe-workbench-jupyter-acro", "spe-runtime-jupyter-acro", "federated-runner"} & set(services))
        self.assertEqual(image, services["submission-api"]["environment"]["FederatedTaskSettings__ApprovedRunnerImages__0"])
        for name in ("aggregator", "agent-hospital-a", "agent-hospital-b"):
            self.assertEqual(image, services[name]["environment"]["FederatedTaskSettings__ApprovedImages"], name)

    def test_vault_reads_its_config_once(self):
        # The image's entrypoint adds -config=/vault/config itself; a second -config loads vault.hcl twice and the
        # listener fails with "address already in use".
        self.assertEqual(["server"], self.services["vault"]["command"])
        self.assertIn("./vault:/vault/config:ro", self.services["vault"]["volumes"])

    def test_every_agent_and_egress_api_has_its_own_encryption_key(self):
        keys = {name: s["environment"].get("EncryptionSettings__Key") for name, s in self.services.items()
                if s.get("restart") == "unless-stopped" and isinstance(s.get("build"), dict)
                and s["build"].get("dockerfile") in ("Agent/Agent.Api/Dockerfile", "Egress/Data-Egress-API/Dockerfile")}
        self.assertEqual({"aggregator", "agent-hospital-a", "agent-hospital-b", "egress-api-hospital-a", "egress-api-hospital-b"},
                         set(keys))
        self.assertEqual("${AGGREGATOR_ENCRYPTION_KEY}", keys["aggregator"])
        self.assertEqual("${AGENT_HOSPITAL_A_ENCRYPTION_KEY}", keys["agent-hospital-a"])
        self.assertEqual("${EGRESS_HOSPITAL_B_ENCRYPTION_KEY}", keys["egress-api-hospital-b"])

    def test_keycloak_lives_on_the_tailnet_and_the_orchestrator_realm_on_the_public_host(self):
        # The admin console and the hospital realms are on the tailnet; only Orchestrator has the public frontend URL
        # (set in its realm), so the console never redirects to the public host, which answers it with 404.
        self.assertEqual(f"https://{TS}:8440", self.services["keycloak"]["environment"]["KC_HOSTNAME"])

    def test_nodes_log_in_with_their_own_keys_and_have_no_client_secret(self):
        for name, owner in (("agent-hospital-a", "hospital-a"), ("aggregator", "aggregator")):
            env, service = self.services[name]["environment"], self.services[name]
            self.assertEqual(("/node-key/node.pem", f"{owner}:1", ""), (env["SubmissionKeyCloakSettings__PrivateKeyPath"],
                             env["SubmissionKeyCloakSettings__KeyId"], env["SubmissionKeyCloakSettings__ClientSecret"]), name)
            self.assertIn(f"node-key-{owner}:/node-key:ro", service["volumes"], name)
            self.assertEqual("service_completed_successfully", service["depends_on"]["node-keys"]["condition"], name)
        self.assertEqual(["/opt/crypt4gh/bin/python", "/node_keys.py", "hospital-a=/keys/hospital-a/node.pem",
                          "hospital-b=/keys/hospital-b/node.pem", "aggregator=/keys/aggregator/node.pem"],
                         self.services["node-keys"]["entrypoint"])

    def test_results_are_encrypted_to_the_aggregator_and_only_it_holds_the_private_key(self):
        agent, aggregator = self.services["agent-hospital-a"], self.services["aggregator"]
        self.assertEqual("/aggregator/aggregator.pub", agent["environment"]["FederatedTaskSettings__AggregatorPublicKeyPath"])
        self.assertIn("aggregator-public:/aggregator:ro", agent["volumes"])
        self.assertEqual("${AGGREGATOR_C4GH_PASSPHRASE}", aggregator["environment"]["FederatedTaskSettings__AggregatorKeyPassphrase"])
        self.assertIn("aggregator-key:/aggregator-key:ro", aggregator["volumes"])
        holders = {name for name, s in self.services.items() if any(v.startswith("aggregator-key:") for v in s.get("volumes", []))}
        self.assertEqual({"aggregator", "aggregator-keys"}, holders)

    def test_submission_can_clear_keycloak_s_key_cache_and_agents_take_decisions_only_from_egress(self):
        submission = self.services["submission-api"]["environment"]
        self.assertEqual(("keycloak-admin", "${KEYCLOAK_REALM_ADMIN_PASSWORD}", "http://submission-api:8080"),
                         (submission["KeycloakAdmin__Username"], submission["KeycloakAdmin__Password"],
                          submission["FederatedKeys__JwksBaseUrl"]))
        self.assertEqual("egress-app", self.services["agent-hospital-a"]["environment"]["FederatedTaskSettings__EgressAccount"])
        self.assertEqual("hospital-a", self.services["egress-ui-hospital-a"]["environment"]["HospitalName"])

    def test_caddy_mounts_the_tailscale_socket_folder(self):
        # A file mount keeps tailscaled's old socket after it restarts; the folder follows the new one.
        self.assertIn("/var/run/tailscale:/var/run/tailscale", self.services["caddy"]["volumes"])


if __name__ == "__main__":
    unittest.main()

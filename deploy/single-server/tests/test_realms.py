import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from fed.realms import render_realms  # noqa: E402
from fed.secret_names import secret_names  # noqa: E402
from fixtures import HOSPITALS, SITE  # noqa: E402

DEV_REALMS = Path(__file__).resolve().parents[3] / "dev" / "federated" / "keycloak"
TS = SITE["TAILNET_HOST"]
BUILT_IN = ("account", "account-console", "admin-cli", "broker", "realm-management", "security-admin-console")


def clients(realm):
    return {c["clientId"]: c for c in realm["clients"] if c["clientId"] not in BUILT_IN}


def users(realm):
    return {u["username"]: u for u in realm["users"]}


class RealmTests(unittest.TestCase):
    def setUp(self):
        self.secrets = {name: f"secret-of-{name.lower()}" for name in secret_names(HOSPITALS)}
        self.realms = render_realms(HOSPITALS, SITE, self.secrets, DEV_REALMS)

    def test_orchestrator_keeps_only_the_deployed_clients_and_users(self):
        realm = self.realms["Orchestrator-realm.json"]
        self.assertEqual("Orchestrator", realm["realm"])
        self.assertEqual({"Orchestrator-API", "federated-aggregator", "daams", "tre-hospital-a", "tre-hospital-b"}, set(clients(realm)))
        self.assertEqual({f"service-account-{c}" for c in ("federated-aggregator", "daams", "tre-hospital-a", "tre-hospital-b")}
                         | {"orchestrator-admin", "keycloak-admin"}, set(users(realm)))
        self.assertEqual(["federated-submitter"], users(realm)["service-account-daams"]["realmRoles"])
        self.assertEqual(["tre-admin"], users(realm)["service-account-tre-hospital-b"]["realmRoles"])
        self.assertEqual(["orchestrator-admin"], users(realm)["orchestrator-admin"]["realmRoles"])
        self.assertEqual({"realm-management": ["manage-realm"]}, users(realm)["keycloak-admin"]["clientRoles"])
        self.assertEqual(f"https://{SITE['PUBLIC_AUTH_HOST']}", realm["attributes"]["frontendUrl"])

    def test_nodes_log_in_with_their_own_key_from_the_registry(self):
        realm = self.realms["Orchestrator-realm.json"]
        for client_id, owner in (("tre-hospital-b", "hospital-b"), ("federated-aggregator", "aggregator")):
            client = clients(realm)[client_id]
            self.assertEqual("client-jwt", client["clientAuthenticatorType"], client_id)
            self.assertNotIn("secret", client, client_id)
            self.assertEqual(f"http://submission-api:8080/api/FederatedKeys/{owner}/jwks", client["attributes"]["jwks.url"])

    def test_each_hospital_has_its_own_reviewer_realm(self):
        a, b = self.realms["hospital-a-egress-realm.json"], self.realms["hospital-b-egress-realm.json"]
        self.assertEqual({"reviewer-hospital-a", "service-account-tre-agent"}, set(users(a)))
        self.assertNotIn("reviewer-hospital-a", users(b))
        self.assertEqual("hospital-a-egress", a["realm"])
        for realm in (a, b, self.realms["hospital-a-tre-realm.json"]):
            self.assertEqual(f"https://{TS}:8440", realm["attributes"]["frontendUrl"])
        self.assertEqual({"TRE-API"}, set(clients(self.realms["hospital-a-tre-realm.json"])))
        self.assertEqual({"egress-app"}, set(users(self.realms["hospital-a-tre-realm.json"])))

    def test_secrets_come_from_the_secrets_file(self):
        ui = clients(self.realms["hospital-a-egress-realm.json"])["Data-Egress-UI"]
        self.assertEqual(self.secrets["EGRESS_UI_HOSPITAL_A_SECRET"], ui["secret"])
        self.assertEqual([f"https://{TS}:8441/*"], ui["redirectUris"])
        text = json.dumps(self.realms)
        self.assertNotIn("dev-", text)
        self.assertNotIn("localhost", text)

    def test_user_passwords_are_not_temporary(self):
        reviewer = users(self.realms["hospital-a-egress-realm.json"])["reviewer-hospital-a"]
        egress_app = users(self.realms["hospital-a-tre-realm.json"])["egress-app"]
        self.assertEqual([{"type": "password", "value": self.secrets["REVIEWER_HOSPITAL_A_PASSWORD"], "temporary": False}],
                         reviewer["credentials"])
        self.assertEqual([{"type": "password", "value": self.secrets["EGRESS_APP_HOSPITAL_A_PASSWORD"], "temporary": False}],
                         egress_app["credentials"])
        admin = users(self.realms["Orchestrator-realm.json"])["orchestrator-admin"]
        self.assertEqual([{"type": "password", "value": self.secrets["ORCHESTRATOR_ADMIN_PASSWORD"], "temporary": False}],
                         admin["credentials"])


if __name__ == "__main__":
    unittest.main()

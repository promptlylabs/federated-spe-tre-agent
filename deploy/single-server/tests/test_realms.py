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

    def test_dare_control_keeps_only_the_deployed_clients(self):
        realm = self.realms["Dare-Control-realm.json"]
        self.assertEqual({"Dare-Control-API", "federated-aggregator", "daams", "tre-hospital-a", "tre-hospital-b"}, set(clients(realm)))
        self.assertEqual({f"service-account-{c}" for c in ("federated-aggregator", "daams", "tre-hospital-a", "tre-hospital-b")},
                         set(users(realm)))
        self.assertEqual(["dare-federated-submitter"], users(realm)["service-account-daams"]["realmRoles"])
        self.assertEqual(self.secrets["TRE_HOSPITAL_B_SECRET"], clients(realm)["tre-hospital-b"]["secret"])
        self.assertEqual(f"https://{SITE['PUBLIC_AUTH_HOST']}", realm["attributes"]["frontendUrl"])

    def test_each_hospital_has_its_own_reviewer_realm(self):
        a, b = self.realms["hospital-a-egress-realm.json"], self.realms["hospital-b-egress-realm.json"]
        self.assertEqual({"reviewer-hospital-a", "service-account-tre-agent"}, set(users(a)))
        self.assertNotIn("reviewer-hospital-a", users(b))
        self.assertEqual("hospital-a-egress", a["realm"])
        for realm in (a, b, self.realms["hospital-a-tre-realm.json"]):
            self.assertEqual(f"https://{TS}:8440", realm["attributes"]["frontendUrl"])
        self.assertEqual({"Dare-TRE-API"}, set(clients(self.realms["hospital-a-tre-realm.json"])))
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


if __name__ == "__main__":
    unittest.main()

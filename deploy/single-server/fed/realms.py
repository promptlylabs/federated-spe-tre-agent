"""Renders the deployment's Keycloak realms from the dev realms (dev/federated/keycloak), so roles, mappers and audiences
stay as the dev stack tests them. Only the deployed clients and users are kept; every secret comes from secrets.env.

Orchestrator: Orchestrator-API, federated-aggregator, daams, and tre-<name> per hospital (DAAMS and the nodes log in here).
  The nodes (each hospital's Agent and the aggregator) log in with their own key (private_key_jwt): their clients have no
  secret, and Keycloak reads each node's public keys from Submission's key registry (jwks.url). Users: the operator
  orchestrator-admin (node-key registration, the demo) and keycloak-admin, the account Submission uses to clear Keycloak's
  key cache when a node key is removed (realm-management manage-realm).
<name>-egress: from Data-Egress, the hospital's reviewer reviewer-<name> and the Agent's client tre-agent.
<name>-tre: from tre-test, the Egress app's login egress-app back to the Agent (client TRE-API).
Keycloak's own URL (KC_HOSTNAME) is the tailnet one: the admin console and the hospital realms, where reviewers log in.
Orchestrator's frontend URL is the public auth hostname, so the tokens DAAMS and the nodes get carry that issuer.
"""
import copy
import json
from pathlib import Path

from .compose import KEYCLOAK_PORT, JWKS_BASE_URL, egress_ui_port
from .hospitals import env_key, is_external

BUILT_IN = {"account", "account-console", "admin-cli", "broker", "realm-management", "security-admin-console"}
DEV_HOSPITAL = "hospital-a"  # the dev realm's hospital the per-hospital Orchestrator client is copied from


def _load(dev_dir, name):
    return json.loads((Path(dev_dir) / f"{name}-realm.json").read_text())


def _keep(realm, client_ids, usernames):
    realm["clients"] = [c for c in realm["clients"] if c["clientId"] in BUILT_IN or c["clientId"] in client_ids]
    realm["users"] = [u for u in realm["users"] if u["username"] in usernames]


def _client(realm, client_id):
    return next(c for c in realm["clients"] if c["clientId"] == client_id)


def _user(realm, username):
    return next(u for u in realm["users"] if u["username"] == username)


def _password(user, value):
    user["credentials"] = [{"type": "password", "value": value, "temporary": False}]


def _rename(realm, name, frontend_url=None):
    realm["realm"] = name
    realm["id"] = name
    realm["sslRequired"] = "external"
    if frontend_url:
        realm.setdefault("attributes", {})["frontendUrl"] = frontend_url


def _key_login(client, owner):
    """A node's client: private_key_jwt against the owner's keys in Submission's registry, and no secret."""
    client.pop("secret", None)
    client["clientAuthenticatorType"] = "client-jwt"
    attributes = client.setdefault("attributes", {})
    attributes["use.jwks.url"] = "true"
    attributes["jwks.url"] = f"{JWKS_BASE_URL}/api/FederatedKeys/{owner}/jwks"


def _orchestrator(hospitals, site, secrets, dev_dir):
    realm = _load(dev_dir, "Orchestrator")
    template_client = copy.deepcopy(_client(realm, f"tre-{DEV_HOSPITAL}"))
    template_user = copy.deepcopy(_user(realm, f"service-account-tre-{DEV_HOSPITAL}"))
    _keep(realm, {"Orchestrator-API", "federated-aggregator", "daams"},
          {"service-account-federated-aggregator", "service-account-daams", "orchestrator-admin", "keycloak-admin"})
    _client(realm, "Orchestrator-API")["secret"] = secrets["ORCHESTRATOR_API_SECRET"]
    _client(realm, "daams")["secret"] = secrets["DAAMS_CLIENT_SECRET"]
    _key_login(_client(realm, "federated-aggregator"), "aggregator")
    _password(_user(realm, "orchestrator-admin"), secrets["ORCHESTRATOR_ADMIN_PASSWORD"])
    _password(_user(realm, "keycloak-admin"), secrets["KEYCLOAK_REALM_ADMIN_PASSWORD"])
    for u in ("orchestrator-admin", "keycloak-admin"):
        _user(realm, u)["email"] = f"{u}@{site['TAILNET_HOST']}"
    for h in hospitals:
        client = copy.deepcopy(template_client)
        client.pop("id", None)
        client["clientId"] = f"tre-{h.name}"
        if "name" in client:
            client["name"] = f"tre-{h.name}"
        _key_login(client, h.name)
        realm["clients"].append(client)
        user = copy.deepcopy(template_user)
        user.pop("id", None)
        user["username"] = f"service-account-tre-{h.name}"
        user["serviceAccountClientId"] = f"tre-{h.name}"
        realm["users"].append(user)
    _rename(realm, "Orchestrator", f"https://{site['PUBLIC_AUTH_HOST']}")  # KC_HOSTNAME is the tailnet URL
    return realm


def _egress(h, site, secrets, dev_dir, frontend):
    k = env_key(h.name)
    realm = _load(dev_dir, "Data-Egress")
    reviewer = copy.deepcopy(_user(realm, "reviewer-a"))
    _keep(realm, {"Data-Egress-API", "Data-Egress-UI", "tre-agent"}, {"service-account-tre-agent"})
    reviewer.pop("id", None)
    reviewer.update(username=f"reviewer-{h.name}", email=f"reviewer-{h.name}@{site['TAILNET_HOST']}",
                    lastName=f"Reviewer, {h.label}")
    _password(reviewer, secrets[f"REVIEWER_{k}_PASSWORD"])
    realm["users"].append(reviewer)
    _client(realm, "Data-Egress-API")["secret"] = secrets[f"EGRESS_API_{k}_SECRET"]
    _client(realm, "tre-agent")["secret"] = secrets[f"TRE_AGENT_{k}_SECRET"]
    ui = _client(realm, "Data-Egress-UI")
    ui_url = f"https://{site['TAILNET_HOST']}:{egress_ui_port(h)}"
    ui.update(secret=secrets[f"EGRESS_UI_{k}_SECRET"], redirectUris=[f"{ui_url}/*"], webOrigins=[ui_url])
    ui.setdefault("attributes", {})["post.logout.redirect.uris"] = f"{ui_url}/*"
    _rename(realm, f"{h.name}-egress", frontend)
    return realm


def _tre(h, secrets, dev_dir, frontend):
    k = env_key(h.name)
    realm = _load(dev_dir, "tre-test")
    _keep(realm, {"TRE-API"}, {"egress-app"})
    _client(realm, "TRE-API")["secret"] = secrets[f"TRE_API_{k}_SECRET"]
    _password(_user(realm, "egress-app"), secrets[f"EGRESS_APP_{k}_PASSWORD"])
    _user(realm, "egress-app")["email"] = f"egress-app@{h.name}.invalid"
    _rename(realm, f"{h.name}-tre", frontend)
    return realm


def render_realms(hospitals, site, secrets, dev_realm_dir) -> dict[str, dict]:
    frontend = f"https://{site['TAILNET_HOST']}:{KEYCLOAK_PORT}"
    # With an external orchestrator its realm lives there: this Keycloak holds only the hospitals' realms.
    realms = {} if is_external(site) else {"Orchestrator-realm.json": _orchestrator(hospitals, site, secrets, dev_realm_dir)}
    for h in hospitals:
        realms[f"{h.name}-egress-realm.json"] = _egress(h, site, secrets, dev_realm_dir, frontend)
        realms[f"{h.name}-tre-realm.json"] = _tre(h, secrets, dev_realm_dir, frontend)
    return realms

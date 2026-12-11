"""Renders the Caddyfile. From the internet only two sites answer, each with an allow-list and 404 for everything else.
The tailnet sites listen on their own ports, which Compose publishes on the Tailscale IP only; Caddy gets their
certificates from Tailscale (*.ts.net) through the tailscaled socket. Caddy sets X-Forwarded-Proto/Host/For itself.
"""
from .compose import KEYCLOAK_PORT, SUBMISSION_PORT, egress_api_port, egress_ui_port
from .hospitals import is_external

DAAMS_ROUTES = ["/v1/tasks", "/v1/tasks/*", "/v1/service-info", "/api/FederatedTask/GetStudyResult", "/api/FederatedTask/Halt"]
TOKEN_ROUTES = ["/realms/Orchestrator/protocol/openid-connect/token", "/realms/Orchestrator/protocol/openid-connect/certs",
                "/realms/Orchestrator/.well-known/openid-configuration"]


def _allow_list(address, routes, upstream):
    return (f"{address} {{\n"
            f"\t@allowed path {' '.join(routes)}\n"
            f"\thandle @allowed {{\n\t\treverse_proxy {upstream}\n\t}}\n"
            f"\thandle {{\n\t\trespond 404\n\t}}\n"
            "}\n")


def _proxy(address, upstream):
    return f"{address} {{\n\treverse_proxy {upstream}\n}}\n"


def render_caddyfile(hospitals, site) -> str:
    ts = f"https://{site['TAILNET_HOST']}"
    header = "# Rendered by deploy/single-server/render.py. Do not edit: change the renderer and render again.\n"
    if is_external(site):
        # The orchestrator runs elsewhere: nothing public here, and Keycloak only for the hospitals' realms.
        sites = [header, "# Tailnet only: Keycloak (the hospitals' realms, the admin console).\n" + _proxy(f"{ts}:{KEYCLOAK_PORT}", "keycloak:8080")]
        return "\n".join(sites + _hospital_sites(hospitals, ts))
    sites = [
        header,
        "# Public: only the routes DAAMS uses.\n" + _allow_list(site["PUBLIC_ORCHESTRATOR_HOST"], DAAMS_ROUTES, "submission-api:8080"),
        "# Public: only the Orchestrator realm's token, keys and discovery.\n" + _allow_list(site["PUBLIC_AUTH_HOST"], TOKEN_ROUTES, "keycloak:8080"),
        "# Tailnet only: Keycloak (every realm, the admin console) and Submission's full API.\n"
        + _proxy(f"{ts}:{KEYCLOAK_PORT}", "keycloak:8080") + "\n" + _proxy(f"{ts}:{SUBMISSION_PORT}", "submission-api:8080"),
    ]
    return "\n".join(sites + _hospital_sites(hospitals, ts))


def _hospital_sites(hospitals, ts):
    return [f"# Tailnet only: {h.name}'s Egress page and API, for its reviewers.\n"
            + _proxy(f"{ts}:{egress_ui_port(h)}", f"egress-ui-{h.name}:8080") + "\n"
            + _proxy(f"{ts}:{egress_api_port(h)}", f"egress-api-{h.name}:8080") for h in hospitals]

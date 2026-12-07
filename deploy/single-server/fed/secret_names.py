"""The name of every secret the deployment generates. DAAMS_API_KEY is DAAMS's, entered by hand, never generated."""
from .hospitals import env_key

ORCHESTRATOR = ["KEYCLOAK_ADMIN_PASSWORD", "PG_ORCHESTRATOR_PASSWORD", "DARE_CONTROL_API_SECRET", "FEDERATED_AGGREGATOR_SECRET",
                "DAAMS_CLIENT_SECRET", "RUSTFS_ORCHESTRATOR_ACCESS_KEY", "RUSTFS_ORCHESTRATOR_SECRET_KEY", "HANGFIRE_PASSWORD"]
PER_HOSPITAL = ["PG_{K}_PASSWORD", "TRE_{K}_SECRET", "EGRESS_API_{K}_SECRET", "EGRESS_UI_{K}_SECRET", "TRE_AGENT_{K}_SECRET",
                "DARE_TRE_API_{K}_SECRET", "EGRESS_APP_{K}_PASSWORD", "REVIEWER_{K}_PASSWORD", "RUSTFS_{K}_ACCESS_KEY",
                "RUSTFS_{K}_SECRET_KEY"]
DAAMS_API_KEY = "DAAMS_API_KEY"


def secret_names(hospitals) -> list[str]:
    return ORCHESTRATOR + [name.format(K=env_key(h.name)) for h in hospitals for name in PER_HOSPITAL]

"""The name of every secret the deployment generates. DAAMS_API_KEY is DAAMS's, entered by hand, never generated."""
from .hospitals import env_key

# The nodes (each hospital's Agent and the aggregator) log in with their own keys (node-keys), so they have no client secret.
ORCHESTRATOR = ["KEYCLOAK_ADMIN_PASSWORD", "PG_ORCHESTRATOR_PASSWORD", "ORCHESTRATOR_API_SECRET", "ORCHESTRATOR_ADMIN_PASSWORD",
                "KEYCLOAK_REALM_ADMIN_PASSWORD", "DAAMS_CLIENT_SECRET", "RUSTFS_ORCHESTRATOR_ACCESS_KEY",
                "RUSTFS_ORCHESTRATOR_SECRET_KEY", "HANGFIRE_PASSWORD", "AGGREGATOR_ENCRYPTION_KEY", "AGGREGATOR_C4GH_PASSPHRASE"]
PER_HOSPITAL = ["PG_{K}_PASSWORD", "EGRESS_API_{K}_SECRET", "EGRESS_UI_{K}_SECRET", "TRE_AGENT_{K}_SECRET",
                "TRE_API_{K}_SECRET", "EGRESS_APP_{K}_PASSWORD", "REVIEWER_{K}_PASSWORD", "RUSTFS_{K}_ACCESS_KEY",
                "RUSTFS_{K}_SECRET_KEY", "AGENT_{K}_ENCRYPTION_KEY", "EGRESS_{K}_ENCRYPTION_KEY"]
DAAMS_API_KEY = "DAAMS_API_KEY"
# Given by others and entered by hand in secrets.env, never generated: DAAMS's API key, and the Harbor robot account
# (pull-only, from SRE) the server pulls the published runner image with.
BY_HAND = [DAAMS_API_KEY, "HARBOR_ROBOT_NAME", "HARBOR_ROBOT_SECRET"]


def is_encryption_key(name: str) -> bool:
    """The Agent's and Egress API's EncryptionSettings:Key: AES-256, so 32 random bytes in base64."""
    return name.endswith("_ENCRYPTION_KEY")


def secret_names(hospitals) -> list[str]:
    return ORCHESTRATOR + [name.format(K=env_key(h.name)) for h in hospitals for name in PER_HOSPITAL]

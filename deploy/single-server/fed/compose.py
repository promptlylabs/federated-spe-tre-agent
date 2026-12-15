"""Renders the deployment's Compose file (as a dict; written as JSON, which Compose reads as YAML).

No secret values: every secret is a ${NAME} that `docker compose --env-file /opt/federated/secrets/secrets.env` fills in.
Networks: `orchestrator` holds Submission, the aggregator, Vault, the orchestrator's RustFS and Postgres and Keycloak; each
hospital has its own `hosp-<name>`, which only Submission, Keycloak and Caddy join besides the hospital's own services.

With ORCHESTRATOR=external (site.env) the orchestrator runs elsewhere: Submission, Vault, its bucket, seed-tres and the
public sites are left out. Keycloak stays for the hospitals' realms, its Postgres for the aggregator's databases too. The
Agents and the aggregator call ORCHESTRATOR_URL and log in at AUTH_URL; the hospitals trust TASK_SIGNING_KEY_FILE.
"""
from urllib.parse import urlparse

from .hospitals import env_key, is_external

SUBMISSION_IP = "172.31.240.10"  # Vault accepts the orchestrator's AppRole only from this address
KEYCLOAK_PORT = 8440
SUBMISSION_PORT = 8450
JWKS_BASE_URL = "http://submission-api:8080"  # Keycloak reads each node's public keys from Submission's key registry
DEV_RUNNER = "federated.local/spms-datalake/federated-runner:${RUNNER_VERSION}"  # built on the server from the submodule
NO_JOBS = {"JobSettings__syncSchedule": "0", "JobSettings__scanSchedule": "0", "JobSettings__healthCheckSchedule": "0",
           "JobSettings__bucketCleanupSchedule": "0", "HasuraSettings__IsEnabled": "false",
           "RabbitMQ__HostAddress": "rabbitmq-not-used", "Hangfire__Username": "admin", "Hangfire__Password": "${HANGFIRE_PASSWORD}"}
# KeycloakDemoMode only lets the services' back-channel calls to http://keycloak:8080 (inside Docker) skip HTTPS. It adds no
# demo user or data; DemoMode stays false.
APP = {"ASPNETCORE_ENVIRONMENT": "Production", "ASPNETCORE_URLS": "http://+:8080", "KeycloakDemoMode": "true",
       "DemoMode": "false", "Features__SeedDemoData": "false"}


def egress_ui_port(h):
    return KEYCLOAK_PORT + h.index


def egress_api_port(h):
    return SUBMISSION_PORT + h.index


def _kc(site):
    return f"https://{site['TAILNET_HOST']}:{KEYCLOAK_PORT}"


def _pg(host, database, password_var):
    return f"Server={host};Port=5432;Database={database};User Id=postgres;Password=${{{password_var}}};Include Error Detail=true"


def _postgres(password_var, volume, network, database=None):
    service = {"image": "postgres:16.4", "restart": "unless-stopped",
               "environment": {"POSTGRES_USER": "postgres", "POSTGRES_PASSWORD": f"${{{password_var}}}"},
               "volumes": [f"{volume}:/var/lib/postgresql/data"], "networks": {network: {}},
               "healthcheck": {"test": ["CMD", "pg_isready", "-U", "postgres"], "interval": "3s", "retries": 30}}
    if database:
        service["environment"]["POSTGRES_DB"] = database
    return service


def _rustfs(key_prefix, volume, network):
    return {"image": "rustfs/rustfs:1.0.4", "restart": "unless-stopped",
            "environment": {"RUSTFS_ADDRESS": ":9000", "RUSTFS_CONSOLE_ENABLE": "false",
                            "RUSTFS_ACCESS_KEY": f"${{{key_prefix}_ACCESS_KEY}}", "RUSTFS_SECRET_KEY": f"${{{key_prefix}_SECRET_KEY}}"},
            "volumes": [f"{volume}:/data"], "networks": {network: {}}}


def _submission_url(site):
    return site["ORCHESTRATOR_URL"].rstrip("/") if is_external(site) else "http://submission-api:8080"


def _orchestrator_realm(client_id, secret_var=None, site=None):
    """Settings for the Orchestrator realm: this server's Keycloak (inside Docker), or the external one at AUTH_URL."""
    if site is not None and is_external(site):
        base = site["AUTH_URL"].rstrip("/")
        server, protocol, https = urlparse(base).netloc, "https", "true"
    else:
        base, server, protocol, https = "http://keycloak:8080/realms/Orchestrator", "keycloak:8080", "http", "false"
    return {"SubmissionKeyCloakSettings__Authority": base, "SubmissionKeyCloakSettings__MetadataAddress": f"{base}/.well-known/openid-configuration",
            "SubmissionKeyCloakSettings__BaseUrl": base, "SubmissionKeyCloakSettings__ClientId": client_id,
            "SubmissionKeyCloakSettings__ClientSecret": f"${{{secret_var}}}" if secret_var else "",
            "SubmissionKeyCloakSettings__Server": server,
            "SubmissionKeyCloakSettings__Protocol": protocol, "SubmissionKeyCloakSettings__RequireHttpsMetadata": https}


def _node_login(client_id, owner, site):
    """A node's login to Submission (a hospital's Agent or the aggregator): its client's service account, with the node's
    own key (private_key_jwt, the first key registered for the owner), never a client secret."""
    return {**_orchestrator_realm(client_id, site=site), "SubmissionKeyCloakSettings__ConfigInputMethod": "Upload",
            "SubmissionKeyCloakSettings__Username": client_id, "SubmissionKeyCloakSettings__PrivateKeyPath": "/node-key/node.pem",
            "SubmissionKeyCloakSettings__KeyId": f"{owner}:1"}


def _node_keys(hospitals, site):
    """One-shot: each node's login key, made once in the node's own volume and registered in Submission's key registry as
    the operator orchestrator-admin. The Agents and the aggregator start after it."""
    owners = [h.name for h in hospitals] + ["aggregator"]
    if is_external(site):
        # The orchestrator's operator registers the keys (RUNBOOK.md): this only makes them and writes the public halves
        # to run/node-keys/node-keys.json. No network: nothing here talks to the orchestrator.
        return {"build": _build(site, "Agent/Agent.Api/Dockerfile"), "restart": "no", "user": "root",
                "entrypoint": ["/opt/crypt4gh/bin/python", "/node_keys.py"] + [f"{o}=/keys/{o}/node.pem" for o in owners],
                "environment": {"NODE_KEYS_MODE": "export", "NODE_KEYS_EXPORT": "/export/node-keys.json"},
                "volumes": [f"{site['REPO_DIR']}/deploy/single-server/node_keys.py:/node_keys.py:ro", "./node-keys:/export"]
                           + [f"node-key-{o}:/keys/{o}" for o in owners],
                "network_mode": "none"}
    return {"build": _build(site, "Agent/Agent.Api/Dockerfile"), "restart": "no", "user": "root",
            "entrypoint": ["/opt/crypt4gh/bin/python", "/node_keys.py"] + [f"{o}=/keys/{o}/node.pem" for o in owners],
            "environment": {"ADMIN_CLIENT_SECRET": "${ORCHESTRATOR_API_SECRET}", "ADMIN_PASSWORD": "${ORCHESTRATOR_ADMIN_PASSWORD}"},
            "volumes": [f"{site['REPO_DIR']}/deploy/single-server/node_keys.py:/node_keys.py:ro"]
                       + [f"node-key-{o}:/keys/{o}" for o in owners],
            "networks": {"orchestrator": {}},
            "depends_on": {"keycloak": {"condition": "service_healthy"}, "submission-api": {"condition": "service_started"},
                           "seed-tres": {"condition": "service_completed_successfully"}}}


def _aggregator_keys(site):
    """One-shot: the aggregator's crypt4gh key pair, made once. Hospitals encrypt each result to the public key; only the
    aggregator holds the private key, protected by AGGREGATOR_C4GH_PASSPHRASE."""
    return {"build": _build(site, "Agent/Agent.Api/Dockerfile"), "restart": "no", "user": "root",
            "entrypoint": ["/bin/sh", "-c"],
            "command": ["if [ ! -f /private/aggregator.sec ]; then\n"
                        "  printf '%s\\n%s\\n' \"$$C4GH_PASSPHRASE\" \"$$C4GH_PASSPHRASE\" | "
                        "/opt/crypt4gh/bin/crypt4gh-keygen -f --sk /private/aggregator.sec --pk /public/aggregator.pub\n"
                        "fi"],
            "environment": {"C4GH_PASSPHRASE": "${AGGREGATOR_C4GH_PASSPHRASE}"},
            "volumes": ["aggregator-key:/private", "aggregator-public:/public"],
            "network_mode": "none"}


def _realm(site, realm, prefix, audiences=None):
    """Settings for a hospital realm: tokens carry the tailnet issuer; discovery and keys come from keycloak:8080."""
    settings = {f"{prefix}__Authority": f"{_kc(site)}/realms/{realm}",
                f"{prefix}__MetadataAddress": f"http://keycloak:8080/realms/{realm}/.well-known/openid-configuration"}
    if audiences:
        settings[f"{prefix}__ValidAudiences"] = audiences
    return settings


def _build(site, dockerfile):
    return {"context": site["REPO_DIR"], "dockerfile": dockerfile}


def _runner(site):
    """The published runner (site RUNNER_IMAGE, name and digest in the image registry) or, until it is published, the server's own build."""
    return site.get("RUNNER_IMAGE") or DEV_RUNNER


def _orchestrator(hospitals, site):
    repo = site["REPO_DIR"]
    runner = _runner(site)
    hosp_networks = {f"hosp-{h.name}": {} for h in hospitals}
    public = site.get("PUBLIC_ORCHESTRATOR_HOST", "")  # local mode only: external leaves Submission out (_external)
    return {
        "postgres-orchestrator": _postgres("PG_ORCHESTRATOR_PASSWORD", "pg-orchestrator", "orchestrator", database="keycloak"),
        "keycloak": {
            "image": "quay.io/keycloak/keycloak:26.8.1", "restart": "unless-stopped", "command": ["start", "--import-realm"],
            "environment": {
                "KC_DB": "postgres", "KC_DB_URL": "jdbc:postgresql://postgres-orchestrator:5432/keycloak", "KC_DB_USERNAME": "postgres",
                "KC_DB_PASSWORD": "${PG_ORCHESTRATOR_PASSWORD}", "KC_BOOTSTRAP_ADMIN_USERNAME": "admin",
                "KC_BOOTSTRAP_ADMIN_PASSWORD": "${KEYCLOAK_ADMIN_PASSWORD}",
                # The tailnet URL (admin console, hospital realms); Orchestrator's realm sets the public auth host.
                "KC_HOSTNAME": _kc(site),
                "KC_HOSTNAME_BACKCHANNEL_DYNAMIC": "true", "KC_HTTP_ENABLED": "true", "KC_PROXY_HEADERS": "xforwarded",
                "KC_HEALTH_ENABLED": "true"},
            "volumes": ["./realms:/opt/keycloak/data/import:ro"],
            "networks": {"orchestrator": {}, **hosp_networks},
            "depends_on": {"postgres-orchestrator": {"condition": "service_healthy"}},
            "healthcheck": {"test": ["CMD-SHELL", "exec 3<>/dev/tcp/127.0.0.1/9000 && printf 'GET /health/ready HTTP/1.1\\r\\nHost: 127.0.0.1\\r\\nConnection: close\\r\\n\\r\\n' >&3 && grep -q '\"UP\"' <&3"],
                            "interval": "5s", "retries": 60}},
        "vault": {"image": "hashicorp/vault:1.17.6", "restart": "unless-stopped", "command": ["server"],  # the entrypoint adds -config=/vault/config
                  "cap_add": ["IPC_LOCK"], "volumes": ["vault-data:/vault/file", "./vault:/vault/config:ro"],
                  "networks": {"orchestrator": {}}},
        "rustfs-orchestrator": _rustfs("RUSTFS_ORCHESTRATOR", "rustfs-orchestrator", "orchestrator"),
        "submission-api": {
            "build": _build(site, "Submission/Submission.Api/Dockerfile"), "restart": "unless-stopped",
            "environment": {
                **APP, **_orchestrator_realm("Orchestrator-API", "ORCHESTRATOR_API_SECRET"),
                "ConnectionStrings__DefaultConnection": _pg("postgres-orchestrator", "Orchestrator", "PG_ORCHESTRATOR_PASSWORD"),
                # Clears Keycloak's key cache when a node key is removed, so a removed key stops logging in at once.
                "KeycloakAdmin__Username": "keycloak-admin", "KeycloakAdmin__Password": "${KEYCLOAK_REALM_ADMIN_PASSWORD}",
                "FederatedKeys__JwksBaseUrl": JWKS_BASE_URL,
                "FederatedResultsStorageSettings__Url": "http://rustfs-orchestrator:9000",
                "FederatedResultsStorageSettings__AccessKey": "${RUSTFS_ORCHESTRATOR_ACCESS_KEY}",
                "FederatedResultsStorageSettings__SecretKey": "${RUSTFS_ORCHESTRATOR_SECRET_KEY}",
                "FederatedTaskSettings__ApprovedRunnerImages__0": runner,
                "FederatedTaskSettings__ServiceId": f"{'.'.join(reversed(public.split('.')))}.tes",
                "FederatedTaskSettings__OrganizationName": "Federated SPE (DAAMS lab trial)",
                "FederatedTaskSettings__OrganizationUrl": f"https://{public}",
                "DaamsSettings__BaseUrl": site.get("DAAMS_BASE_URL", ""), "DaamsSettings__ApiKey": "${DAAMS_API_KEY}",
                "TaskSigning__VaultAddress": "http://vault:8200", "TaskSigning__RoleIdPath": "/signing/role_id",
                "TaskSigning__SecretIdPath": "/signing/secret_id"},
            "volumes": ["signing-orchestrator:/signing:ro"],
            "networks": {"orchestrator": {"ipv4_address": SUBMISSION_IP}, **hosp_networks},
            "depends_on": {"postgres-orchestrator": {"condition": "service_healthy"}, "keycloak": {"condition": "service_healthy"},
                           "rustfs-orchestrator": {"condition": "service_started"}, "vault": {"condition": "service_started"}}},
        "aggregator": {
            "build": _build(site, "Agent/Agent.Api/Dockerfile"), "restart": "unless-stopped", "user": "root",
            # The private key only the aggregator holds: it decrypts the hospitals' results to pool them.
            "volumes": ["/var/run/docker.sock:/var/run/docker.sock", "aggregator-key:/aggregator-key:ro",
                        "node-key-aggregator:/node-key:ro"],
            "environment": {
                **APP, **NO_JOBS, **_node_login("federated-aggregator", "aggregator", site),
                "FederatedTaskSettings__AggregatorPrivateKeyPath": "/aggregator-key/aggregator.sec",
                "FederatedTaskSettings__AggregatorKeyPassphrase": "${AGGREGATOR_C4GH_PASSPHRASE}",
                "ConnectionStrings__DefaultConnection": _pg("postgres-orchestrator", "Aggregator", "PG_ORCHESTRATOR_PASSWORD"),
                "ConnectionStrings__CredentialsConnection": _pg("postgres-orchestrator", "Aggregator_Credentials", "PG_ORCHESTRATOR_PASSWORD"),
                "ApiEndpoints__SubmissionApiUrl": _submission_url(site),
                **_aggregator_api_realm(site),
                "EncryptionSettings__Key": "${AGGREGATOR_ENCRYPTION_KEY}",
                "FederatedTaskSettings__Role": "Aggregator", "FederatedTaskSettings__ApprovedImages": runner,
                "JobSettings__federatedTaskSchedule": "1"},
            "networks": {"orchestrator": {}},
            "depends_on": {"postgres-orchestrator": {"condition": "service_healthy"}, "keycloak": {"condition": "service_healthy"},
                           "submission-api": {"condition": "service_started"},
                           "node-keys": {"condition": "service_completed_successfully"},
                           "aggregator-keys": {"condition": "service_completed_successfully"}}},
        "seed-tres": _seed_tres(hospitals),
        "node-keys": _node_keys(hospitals, site),
        "aggregator-keys": _aggregator_keys(site),
        "caddy": {
            "image": "caddy:2.8.4", "restart": "unless-stopped",
            "ports": ["80:80", "443:443"] + [f"${{TAILSCALE_IP}}:{p}:{p}" for p in _tailnet_ports(hospitals)],
            "volumes": ["/opt/federated/caddy/data:/data", "/opt/federated/caddy/config:/config", "./Caddyfile:/etc/caddy/Caddyfile:ro",
                        "/var/run/tailscale:/var/run/tailscale"],
            "networks": {"orchestrator": {}, **hosp_networks},
            "depends_on": {"submission-api": {"condition": "service_started"}, "keycloak": {"condition": "service_started"}}},
        # Build-only: the runner chain from the submodule, onto the host's Docker daemon, where the Agents start runs.
        "spe-workbench-jupyter-acro": {
            "build": f"{repo}/upstream/spms-spe-workbench-images/jupyter-acro",
            "image": "federated.local/spms-datalake/spe-workbench-jupyter-acro:${SPMS_TAG}", "platform": "linux/amd64",
            "entrypoint": ["true"], "restart": "no", "profiles": ["build"]},
        "spe-runtime-jupyter-acro": {
            "build": {"context": f"{repo}/upstream/spms-spe-workbench-images/jupyter-acro-runtime",
                      "args": {"BASE_IMAGE": "federated.local/spms-datalake/spe-workbench-jupyter-acro"},
                      "additional_contexts": {"federated.local/spms-datalake/spe-workbench-jupyter-acro": "service:spe-workbench-jupyter-acro"}},
            "image": "federated.local/spms-datalake/spe-runtime-jupyter-acro:${SPMS_TAG}", "platform": "linux/amd64",
            "entrypoint": ["true"], "restart": "no", "profiles": ["build"]},
        "federated-runner": {
            "build": {"context": f"{repo}/runner",
                      "args": {"BASE_IMAGE": "federated.local/spms-datalake/spe-runtime-jupyter-acro",
                               "BASE_NAME": "federated.local/spms-datalake/spe-runtime-jupyter-acro:${SPMS_TAG}",
                               "RUNNER_VERSION": "${RUNNER_VERSION}", "ALLOW_UNPINNED_BASE": "1"},
                      "additional_contexts": {"federated.local/spms-datalake/spe-runtime-jupyter-acro": "service:spe-runtime-jupyter-acro"}},
            "image": DEV_RUNNER, "platform": "linux/amd64", "entrypoint": ["true"], "restart": "no", "profiles": ["build"]},
    }


def _aggregator_api_realm(site):
    """The aggregator's own API checks Orchestrator tokens: the issuer and where to read its keys."""
    if is_external(site):
        base = site["AUTH_URL"].rstrip("/")
        return {"TreKeyCloakSettings__Authority": base, "TreKeyCloakSettings__MetadataAddress": f"{base}/.well-known/openid-configuration"}
    return {"TreKeyCloakSettings__Authority": f"https://{site['PUBLIC_AUTH_HOST']}/realms/Orchestrator",
            "TreKeyCloakSettings__MetadataAddress": "http://keycloak:8080/realms/Orchestrator/.well-known/openid-configuration"}


def _external(services, hospitals):
    """Leaves out what runs at the external orchestrator, and every public port: the nodes only call out."""
    for name in ("submission-api", "vault", "rustfs-orchestrator", "seed-tres"):
        del services[name]
    aggregator = services["aggregator"]["depends_on"]
    for name in ("keycloak", "submission-api"):
        del aggregator[name]
    caddy = services["caddy"]
    caddy["ports"] = [f"${{TAILSCALE_IP}}:{p}:{p}" for p in _tailnet_ports(hospitals, submission=False)]
    caddy["depends_on"] = {"keycloak": {"condition": "service_started"}}


def _tailnet_ports(hospitals, submission=True):
    if not submission:
        return [KEYCLOAK_PORT] + [egress_ui_port(h) for h in hospitals] + [egress_api_port(h) for h in hospitals]
    return [KEYCLOAK_PORT] + [egress_ui_port(h) for h in hospitals] + [SUBMISSION_PORT] + [egress_api_port(h) for h in hospitals]


def _seed_tres(hospitals):
    inserts = "\n".join(
        f"""psql -c "INSERT INTO \\"Tres\\" (\\"Name\\",\\"AdminUsername\\",\\"About\\",\\"FormData\\",\\"LastHeartBeatReceived\\",\\"KeycloakClientId\\")
         SELECT '{h.name}','tre-admin-{h.name}','{h.name}','{{}}',now(),'tre-{h.name}'
         WHERE NOT EXISTS (SELECT 1 FROM \\"Tres\\" WHERE lower(\\"Name\\")='{h.name}');\"""" for h in hospitals)
    return {"image": "postgres:16.4", "restart": "no", "networks": {"orchestrator": {}},
            "environment": {"PGHOST": "postgres-orchestrator", "PGUSER": "postgres", "PGPASSWORD": "${PG_ORCHESTRATOR_PASSWORD}",
                            "PGDATABASE": "Orchestrator"},
            "command": ["sh", "-c", "until psql -tAc 'SELECT \"KeycloakClientId\" FROM \"Tres\" LIMIT 1' >/dev/null 2>&1; "
                                    "do echo 'waiting for Submission migrations'; sleep 3; done\n" + inserts.replace("$", "$$")],
            "depends_on": {"submission-api": {"condition": "service_started"}}}


def _hospital(h, site):
    runner = _runner(site)
    n, k, net = h.name, env_key(h.name), f"hosp-{h.name}"
    pg = f"postgres-{n}"
    tailnet = f"https://{site['TAILNET_HOST']}"
    egress_kc = {"DataEgressKeyCloakSettings__BaseUrl": f"http://keycloak:8080/realms/{n}-egress",
                 **_realm(site, f"{n}-egress", "DataEgressKeyCloakSettings")}
    return {
        pg: _postgres(f"PG_{k}_PASSWORD", f"pg-{n}", net),
        f"rustfs-{n}": _rustfs(f"RUSTFS_{k}", f"rustfs-{n}", net),
        f"agent-{n}": {
            "build": _build(site, "Agent/Agent.Api/Dockerfile"), "restart": "unless-stopped", "user": "root",
            "volumes": ["/var/run/docker.sock:/var/run/docker.sock",
                        # The orchestrator's task-signing public key: from this server's Vault, or from the site (external).
                        "./trusted-keys.json:/signing/trusted-keys.json:ro" if is_external(site) else "signing-public:/signing:ro",
                        "aggregator-public:/aggregator:ro", f"node-key-{n}:/node-key:ro"],
            "environment": {
                **APP, **NO_JOBS, **_node_login(f"tre-{n}", n, site), "TreName": n,
                # Every result is encrypted to the aggregator's public key before it leaves.
                "FederatedTaskSettings__AggregatorPublicKeyPath": "/aggregator/aggregator.pub",
                # Only the Egress app's account (egress-app in the hospital's TRE realm) records review decisions.
                "FederatedTaskSettings__EgressAccount": "egress-app",
                "TaskSigning__TrustedKeysPath": "/signing/trusted-keys.json", "EncryptionSettings__Key": f"${{AGENT_{k}_ENCRYPTION_KEY}}",
                "ConnectionStrings__DefaultConnection": _pg(pg, "TRE", f"PG_{k}_PASSWORD"),
                "ConnectionStrings__CredentialsConnection": _pg(pg, "TRE_Credentials", f"PG_{k}_PASSWORD"),
                "ApiEndpoints__SubmissionApiUrl": _submission_url(site),
                **_realm(site, f"{n}-tre", "TreKeyCloakSettings", "TRE-API,TRE-UI"),
                **_realm(site, f"{n}-egress", "DataEgressKeyCloakSettings"),
                "ApiEndpoints__EgressApiUrl": f"http://egress-api-{n}:8080",
                "FederatedEgressSettings__BaseUrl": f"http://keycloak:8080/realms/{n}-egress",
                "FederatedEgressSettings__ClientId": "tre-agent", "FederatedEgressSettings__ClientSecret": f"${{TRE_AGENT_{k}_SECRET}}",
                "MinioTRESettings__Url": f"http://rustfs-{n}:9000", "MinioTRESettings__AccessKey": f"${{RUSTFS_{k}_ACCESS_KEY}}",
                "MinioTRESettings__SecretKey": f"${{RUSTFS_{k}_SECRET_KEY}}", "FederatedTaskSettings__ApprovedImages": runner,
                "JobSettings__federatedTaskSchedule": "1"},
            "networks": {net: {}},
            "depends_on": {pg: {"condition": "service_healthy"}, f"rustfs-{n}": {"condition": "service_started"},
                           "node-keys": {"condition": "service_completed_successfully"},
                           "aggregator-keys": {"condition": "service_completed_successfully"}}},
        f"egress-api-{n}": {
            "build": _build(site, "Egress/Data-Egress-API/Dockerfile"), "restart": "unless-stopped",
            "environment": {
                **APP, "ConnectionStrings__DefaultConnection": _pg(pg, "DataEgress", f"PG_{k}_PASSWORD"), **egress_kc,
                "EncryptionSettings__Key": f"${{EGRESS_{k}_ENCRYPTION_KEY}}",
                "DataEgressKeyCloakSettings__Realm": f"{n}-egress", "DataEgressKeyCloakSettings__ClientId": "Data-Egress-API",
                "DataEgressKeyCloakSettings__ClientSecret": f"${{EGRESS_API_{k}_SECRET}}",
                "DataEgressKeyCloakSettings__ValidAudiences": "Data-Egress-API,Data-Egress-UI",
                **_realm(site, f"{n}-tre", "TreKeyCloakSettings"),
                "TreKeyCloakSettings__BaseUrl": f"http://keycloak:8080/realms/{n}-tre", "TreKeyCloakSettings__Realm": f"{n}-tre",
                "TreKeyCloakSettings__ClientId": "TRE-API", "TreKeyCloakSettings__ClientSecret": f"${{TRE_API_{k}_SECRET}}",
                "TreAPISettings__Address": f"http://agent-{n}:8080",
                "DataEgressAPISettings__Address": f"{tailnet}:{egress_api_port(h)}",
                "MinioSettings__Url": f"http://rustfs-{n}:9000", "MinioSettings__AccessKey": f"${{RUSTFS_{k}_ACCESS_KEY}}",
                "MinioSettings__SecretKey": f"${{RUSTFS_{k}_SECRET_KEY}}"},
            "networks": {net: {}},
            "depends_on": {pg: {"condition": "service_healthy"}}},
        f"egress-ui-{n}": {
            "build": _build(site, "Egress/Data-Egress-UI/Dockerfile"), "restart": "unless-stopped",
            "environment": {
                **APP, **egress_kc, "HospitalName": h.label,
                "DataEgressKeyCloakSettings__AccountManagementURL": f"{_kc(site)}/realms/{n}-egress/account",
                "DataEgressKeyCloakSettings__ClientId": "Data-Egress-UI",
                "DataEgressKeyCloakSettings__ClientSecret": f"${{EGRESS_UI_{k}_SECRET}}",
                "DataEgressKeyCloakSettings__TokenExpiredAddress": f"{tailnet}:{egress_ui_port(h)}/Account/LoginAfterTokenExpired",
                "DataEgressKeyCloakSettings__Proxy": "false", "DataEgressAPISettings__Address": f"http://egress-api-{n}:8080"},
            "networks": {net: {}},
            "depends_on": {f"egress-api-{n}": {"condition": "service_started"}}},
        f"seed-dataset-{n}": {
            "image": "amazon/aws-cli:2.15.0", "restart": "no", "networks": {net: {}},
            "environment": {"AWS_ACCESS_KEY_ID": f"${{RUSTFS_{k}_ACCESS_KEY}}", "AWS_SECRET_ACCESS_KEY": f"${{RUSTFS_{k}_SECRET_KEY}}",
                            "AWS_DEFAULT_REGION": "us-east-1"},
            "volumes": [f"{site['REPO_DIR']}/{h.seed_folder}:/seed:ro"], "entrypoint": ["/bin/sh", "-c"],
            "command": [f"until aws --endpoint-url http://rustfs-{n}:9000 s3 ls >/dev/null 2>&1; do echo 'waiting for RustFS'; sleep 3; done\n"
                        f"aws --endpoint-url http://rustfs-{n}:9000 s3 mb s3://federated-datasets 2>/dev/null || true\n"
                        f"for f in cohort.csv schema.json; do aws --endpoint-url http://rustfs-{n}:9000 s3 cp /seed/$$f "
                        f"s3://federated-datasets/dataset/{h.dataset_id}/$$f; done"],
            "depends_on": {f"rustfs-{n}": {"condition": "service_started"}}},
        f"seed-egress-creds-{n}": {
            "image": "curlimages/curl:8.10.1", "restart": "no", "networks": {net: {}}, "entrypoint": ["/bin/sh", "-c"],
            "environment": {"CLIENT_SECRET": f"${{EGRESS_API_{k}_SECRET}}", "REVIEWER": f"reviewer-{n}",
                            "REVIEWER_PASSWORD": f"${{REVIEWER_{k}_PASSWORD}}", "EGRESS_APP_PASSWORD": f"${{EGRESS_APP_{k}_PASSWORD}}"},
            "command": [
                f"api=http://egress-api-{n}:8080\n"
                "until curl -sf $$api/health >/dev/null; do echo 'waiting for the Egress API'; sleep 3; done\n"
                # Keycloak can refuse the first logins right after it starts: try for a minute.
                "for i in $$(seq 20); do\n"
                f"  token=$$(curl -sf http://keycloak:8080/realms/{n}-egress/protocol/openid-connect/token "
                "-d grant_type=password -d client_id=Data-Egress-API --data-urlencode client_secret=$$CLIENT_SECRET "
                "--data-urlencode username=$$REVIEWER --data-urlencode password=$$REVIEWER_PASSWORD "
                "| sed -n 's/.*\"access_token\":\"\\([^\"]*\\)\".*/\\1/p')\n"
                "  [ -n \"$$token\" ] && break\n  echo \"waiting for a token for $$REVIEWER\"; sleep 3\ndone\n"
                "[ -n \"$$token\" ] || { echo \"no token for $$REVIEWER\"; exit 1; }\n"
                "if curl -sf $$api/api/TreCredentials/CheckCredentialsAreValid -H \"Authorization: Bearer $$token\" | grep -qi '\"result\":true'; then\n"
                "  echo 'egress-app login already stored'; exit 0\nfi\n"
                "response=$$(curl -s -X POST $$api/api/TreCredentials/UpdateCredentials -H \"Authorization: Bearer $$token\" "
                "-H 'Content-Type: application/json' "
                "-d \"{\\\"userName\\\":\\\"egress-app\\\",\\\"passwordEnc\\\":\\\"$$EGRESS_APP_PASSWORD\\\",\\\"confirmPassword\\\":\\\"$$EGRESS_APP_PASSWORD\\\"}\")\n"
                "if echo \"$$response\" | grep -qi '\"valid\":true'; then echo 'egress-app login stored'; else echo 'UpdateCredentials failed'; exit 1; fi"],
            "depends_on": {f"egress-api-{n}": {"condition": "service_started"}, "keycloak": {"condition": "service_healthy"}}},
    }


def render_compose(hospitals, site, versions) -> dict:
    """versions (SPMS_TAG, RUNNER_VERSION) are read by Compose from images/versions.env, passed as a second --env-file."""
    services = _orchestrator(hospitals, site)
    if site.get("RUNNER_IMAGE"):
        for build_only in ("spe-workbench-jupyter-acro", "spe-runtime-jupyter-acro", "federated-runner"):
            del services[build_only]
    for h in hospitals:
        services.update(_hospital(h, site))
    if is_external(site):
        _external(services, hospitals)
    networks = {"orchestrator": {"ipam": {"config": [{"subnet": "172.31.240.0/24", "ip_range": "172.31.240.128/25"}]}}}
    networks.update({f"hosp-{h.name}": {} for h in hospitals})
    volumes = ["pg-orchestrator", "aggregator-key", "aggregator-public", "node-key-aggregator"]
    if not is_external(site):
        volumes[1:1] = ["rustfs-orchestrator", "vault-data", "signing-orchestrator", "signing-public"]
    volumes += [v for h in hospitals for v in (f"pg-{h.name}", f"rustfs-{h.name}", f"node-key-{h.name}")]
    return {"name": "federated", "services": services, "networks": networks, "volumes": {v: {} for v in volumes}}

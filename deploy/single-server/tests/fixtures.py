"""Shared test inputs: two hospitals and a site file."""
from fed.hospitals import Hospital

HOSPITALS = [Hospital("hospital-a", "t2d_hospital_a", "dev/federated/data/demo/hospital-a", 1),
             Hospital("hospital-b", "t2d_hospital_b", "dev/federated/data/demo/hospital-b", 2)]
SITE = {"PUBLIC_ORCHESTRATOR_HOST": "orchestrator.spe-lab.promptlyhealth.ai", "PUBLIC_AUTH_HOST": "auth.spe-lab.promptlyhealth.ai",
        "TAILNET_HOST": "fed-trial-1.tail1234.ts.net", "TAILSCALE_IP": "100.101.102.103",
        "DAAMS_BASE_URL": "https://lake-admin.apps.lab.dl.min-saude.pt/api", "REPO_DIR": "/opt/federated/src/federated-spe-tre-agent"}
VERSIONS = {"SPMS_TAG": "1.2.1", "RUNNER_VERSION": "2.0.1"}
# The orchestrator runs elsewhere (SPMS); this server runs only the hospitals and the aggregator.
EXTERNAL_SITE = {"ORCHESTRATOR": "external", "TAILNET_HOST": "fed-trial-1.tail1234.ts.net", "TAILSCALE_IP": "100.101.102.103",
                 "REPO_DIR": "/opt/federated/src/federated-spe-tre-agent",
                 "ORCHESTRATOR_URL": "https://orchestrator.example.min-saude.pt",
                 "AUTH_URL": "https://auth.example.min-saude.pt/realms/Orchestrator",
                 "TASK_SIGNING_KEY_FILE": "/opt/federated/task-signing.pem", "TASK_SIGNING_KEY_ID": "task-signing:1"}

# Vault for task signing: Transit key task-signing on disk, so it survives restarts. Reachable only on the orchestrator's
# Docker network (no published port), so the listener has no TLS. After each start Vault is sealed: see RUNBOOK.md.
storage "file" {
  path = "/vault/file"
}

listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = 1
}

ui            = false
disable_mlock = false

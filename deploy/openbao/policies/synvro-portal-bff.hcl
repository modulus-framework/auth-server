# Account Portal BFF (ADR-007; the service does not exist yet). It reads the portal client secrets and nothing else.
path "secret/data/organizations/+/account-portal-client" {
  capabilities = ["read"]
}

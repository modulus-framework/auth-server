# The operator who runs erase-secrets for an erased organization (FR-RLM-010, docs/operations/runbooks/organization-erasure.md). NOT a service's policy: setup.sh does not apply
# it, and no Synvro host may ever hold it. Policy paths cannot be limited to one organization, so this can delete ANY organization's secrets and keys: give it to a person,
# for one run, with a short-lived token. Mounts "transit" and "secret"; change the paths if OpenBao:TransitMount or OpenBao:KvMount differ.
path "sys/mounts/transit" {
  capabilities = ["read"]
}

path "sys/mounts/secret" {
  capabilities = ["read"]
}

path "transit/keys" {
  capabilities = ["list"]
}

path "transit/keys/+" {
  capabilities = ["read", "delete"]
}

path "transit/keys/+/config" {
  capabilities = ["update"]
}

path "secret/metadata/organizations/*" {
  capabilities = ["list", "delete"]
}

path "secret/metadata/synvro/organizations/*" {
  capabilities = ["list", "delete"]
}

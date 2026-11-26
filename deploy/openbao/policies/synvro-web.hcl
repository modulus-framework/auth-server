# Web host (gap G-02). It creates one Transit key per key version, signs tokens, wraps and unwraps data keys, and stores each organization's Account Portal client secret.
# It cannot read those secrets back, export, back up, rotate, delete, list or reconfigure keys, or change mounts, policies or roles.
# "+" matches exactly one path segment, so "transit/keys/+" does not include ".../config" or ".../rotate".
# Not yet per organization (ADR-006, module 006): this role can use every organization's keys.
path "transit/keys/+" {
  capabilities = ["create", "read", "update"]
}

path "transit/sign/+" {
  capabilities = ["update"]
}

path "transit/decrypt/+" {
  capabilities = ["update"]
}

path "transit/datakey/wrapped/+" {
  capabilities = ["update"]
}

path "secret/data/organizations/+/account-portal-client" {
  capabilities = ["create", "update"]
}

# The Identity Console's own clients, one per organization: the web host writes each secret and its backend-for-frontend reads it. The only secrets this role can read.
# The Platform Organization's (AS-PLT-21):
path "secret/data/platform/console-client" {
  capabilities = ["create", "read", "update"]
}

# Every other organization's, for its administrators (FR-APP-008, AS-APP-16):
path "secret/data/organizations/+/console-client" {
  capabilities = ["create", "read", "update"]
}

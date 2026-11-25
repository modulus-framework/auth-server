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

# The Identity Console's own client (AS-PLT-21): the web host writes it at first-run setup and its backend-for-frontend reads it. The only secret this role can read.
path "secret/data/platform/console-client" {
  capabilities = ["create", "read", "update"]
}

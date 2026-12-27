# Web host (gap G-02). It creates one Transit key per key version, signs tokens, wraps and unwraps data keys, and stores each organization's Account Portal client secret.
# It reads back only the clients' secrets of its own backends-for-frontend (below); it cannot export, back up, rotate, delete, list or reconfigure keys, or change mounts, policies or roles.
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

# Each organization's Account Portal client: the web host writes the secret at provisioning and its portal backend-for-frontend reads it (spec 018 proposal D5, accepted 2026-12-02 after the owner was told
# the role could not read it before). Like the Console's secrets below, a takeover of the web host exposes them; the separate role synvro-portal-bff is left for a portal service of its own.
path "secret/data/organizations/+/account-portal-client" {
  capabilities = ["create", "read", "update"]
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

# Client secrets of an organization's external identity providers (module 014): the web host writes one when a provider is registered, reads it at sign-in and removes it with the provider.
# The erasure of an organization destroys them with the organization's other secrets.
path "secret/data/organizations/+/identity-providers/+" {
  capabilities = ["create", "read", "update"]
}

path "secret/metadata/organizations/+/identity-providers/+" {
  capabilities = ["delete"]
}

# Signing secrets of an organization's webhooks (module 016): the web host writes one at creation and rotation and removes it with the webhook. It does not read them.
path "secret/data/organizations/+/webhooks/+" {
  capabilities = ["create", "update"]
}

path "secret/metadata/organizations/+/webhooks/+" {
  capabilities = ["delete"]
}

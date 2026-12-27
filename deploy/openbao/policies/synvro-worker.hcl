# Worker (gap G-02). It creates keys for first use and scheduled rotation, and reads an organization's SMTP password to send its mail.
# It cannot sign, decrypt, or touch Account Portal secrets.
path "transit/keys/+" {
  capabilities = ["create", "read", "update"]
}

path "transit/datakey/wrapped/+" {
  capabilities = ["update"]
}

path "secret/data/synvro/organizations/+/smtp" {
  capabilities = ["read"]
}

# The signing secret of a webhook, to sign the deliveries it sends (module 016).
path "secret/data/organizations/+/webhooks/+" {
  capabilities = ["read"]
}

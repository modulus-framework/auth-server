#!/bin/sh
# Applies the Synvro mounts, policies and one AppRole per service to OpenBao. Run it as an operator who may manage them (BAO_ADDR and BAO_TOKEN set), never as a Synvro host.
# It can be run again. It prints no secret.
#
# Secret ids: if OPENBAO_WEB_SECRET_ID or OPENBAO_WORKER_SECRET_ID is set, that value is registered for the role (the development stack does this, with the role ids "synvro-web" and
# "synvro-worker"). In production leave them unset, read each generated role id and issue a secret id:
#   bao read auth/approle/role/synvro-web/role-id
#   bao write -f auth/approle/role/synvro-web/secret-id
set -eu
POLICIES=${1:-$(dirname "$0")/policies}

enabled() { bao "$1" list -format=json | grep -q "\"$2/\""; }
enabled secrets transit || bao secrets enable transit >/dev/null
enabled secrets secret || bao secrets enable -path=secret -version=2 kv >/dev/null
enabled auth approle || bao auth enable approle >/dev/null

for service in web worker portal-bff; do
  bao policy write "synvro-$service" "$POLICIES/synvro-$service.hcl" >/dev/null
  # Short-lived tokens that carry this service's policy only. The secret id does not expire by itself, because a host signs in again with it; rotate it as the deployment guide describes.
  bao write "auth/approle/role/synvro-$service" token_policies="synvro-$service" token_no_default_policy=true token_ttl=1h token_max_ttl=4h secret_id_num_uses=0 secret_id_ttl=0 >/dev/null
done

register() {
  [ -n "$2" ] || return 0
  bao write "auth/approle/role/synvro-$1/role-id" role_id="synvro-$1" >/dev/null
  if ! printf '%s' "$2" | bao write "auth/approle/role/synvro-$1/custom-secret-id" secret_id=- >/dev/null 2>&1; then
    # Already registered by an earlier run: accept that only if signing in with it works.
    printf '%s' "$2" | bao write auth/approle/login role_id="synvro-$1" secret_id=- >/dev/null
  fi
}
register web "${OPENBAO_WEB_SECRET_ID:-}"
register worker "${OPENBAO_WORKER_SECRET_ID:-}"
echo "OpenBao is set up for Synvro: policies and AppRoles synvro-web, synvro-worker, synvro-portal-bff"

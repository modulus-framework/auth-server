# The account that takes OpenBao snapshots (scripts/ops/backup.sh openbao). NOT a service's policy: setup.sh does not apply it, and no Synvro host may hold it.
# A snapshot holds every key and secret, still sealed: store it away from the unseal shares.
path "sys/storage/raft/snapshot" {
  capabilities = ["read"]
}

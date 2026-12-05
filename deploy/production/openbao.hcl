# One OpenBao node with Raft storage (single server). It starts sealed: an operator unseals it after every restart.
# No TLS: the listener is on the stack's internal network only and publishes no port. Anyone who can read that network's traffic on this machine can read tokens and secrets.
ui = false
api_addr = "http://openbao:8200"
cluster_addr = "http://openbao:8201"

storage "raft" {
  path    = "/openbao/file"
  node_id = "node1"
}

listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = true
}

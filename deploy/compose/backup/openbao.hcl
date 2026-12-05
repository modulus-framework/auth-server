# Restore drill only: one OpenBao node with Raft storage, so that it can be snapshotted. No TLS.
ui = false
api_addr = "http://openbao:8200"
cluster_addr = "http://127.0.0.1:8201"

storage "raft" {
  path    = "/openbao/file"
  node_id = "drill"
}

listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = true
}

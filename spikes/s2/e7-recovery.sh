#!/usr/bin/env bash
# Spike S2 E7: snapshot and Shamir recovery on a clean instance (raft storage, 5 shares, threshold 3).
set -euo pipefail
IMG=docker.io/openbao/openbao:2
CFG='storage "raft" { path = "/openbao/file" node_id = "n1" }
listener "tcp" { address = "0.0.0.0:8200" tls_disable = true }
api_addr = "http://127.0.0.1:8200"
cluster_addr = "http://127.0.0.1:8201"
disable_mlock = true'
W=$(mktemp -d)
start() { docker rm -f "$1" >/dev/null 2>&1 || true; docker run -d --name "$1" -p "$2":8200 -e BAO_LOCAL_CONFIG="$CFG" -e BAO_ADDR=http://127.0.0.1:8200 "$IMG" server >/dev/null; for i in $(seq 1 30); do curl -s "http://127.0.0.1:$2/v1/sys/health?sealedcode=200&uninitcode=200" >/dev/null && return; sleep 1; done; echo "no start"; exit 1; }
api() { local port=$1 tok=$2 method=$3 path=$4 body=${5:-}; curl -s -X "$method" -H "X-Vault-Token: $tok" ${body:+-d "$body"} "http://127.0.0.1:$port/v1/$path"; }
unseal3() { local port=$1; shift; for k in "$@"; do curl -s -X PUT -d "{\"key\":\"$k\"}" "http://127.0.0.1:$port/v1/sys/unseal" >/dev/null; done; }
j() { python3 -c "import sys,json;d=json.load(sys.stdin);print(eval(sys.argv[1]))" "$1"; }

echo "== host 1: init (5 shares, threshold 3), keys, signature"
start s2-raft-a 18210
INIT=$(curl -s -X PUT -d '{"secret_shares":5,"secret_threshold":3}' http://127.0.0.1:18210/v1/sys/init)
ROOT=$(echo "$INIT" | j "d['root_token']"); mapfile -t KEYS < <(echo "$INIT" | j "'\n'.join(d['keys'])")
unseal3 18210 "${KEYS[0]}" "${KEYS[2]}" "${KEYS[4]}"
sleep 2
api 18210 "$ROOT" POST sys/mounts/transit '{"type":"transit"}' >/dev/null
api 18210 "$ROOT" POST transit/keys/org-a-k1 '{"type":"ecdsa-p256"}' >/dev/null
api 18210 "$ROOT" POST transit/keys/org-b-k1 '{"type":"ecdsa-p256"}' >/dev/null
INPUT=$(printf 'header.payload' | base64 -w0)
SIG=$(api 18210 "$ROOT" POST transit/sign/org-a-k1 "{\"input\":\"$INPUT\",\"hash_algorithm\":\"sha2-256\",\"marshaling_algorithm\":\"jws\"}" | j "d['data']['signature']")
PUB_A=$(api 18210 "$ROOT" GET transit/keys/org-a-k1 | j "d['data']['keys']['1']['public_key']")
PUB_B=$(api 18210 "$ROOT" GET transit/keys/org-b-k1 | j "d['data']['keys']['1']['public_key']")

echo "== snapshot"
docker exec -e BAO_TOKEN="$ROOT" s2-raft-a bao operator raft snapshot save /tmp/snap.snap >/dev/null
docker cp s2-raft-a:/tmp/snap.snap "$W/snap.snap"
ls -l "$W/snap.snap" | awk '{print "snapshot bytes:",$5}'

echo "== host 1 destroyed; clean host 2: fresh init, restore, unseal with ORIGINAL shares"
docker rm -f s2-raft-a >/dev/null
T0=$(date +%s.%N)
start s2-raft-b 18211
INIT2=$(curl -s -X PUT -d '{"secret_shares":1,"secret_threshold":1}' http://127.0.0.1:18211/v1/sys/init)
ROOT2=$(echo "$INIT2" | j "d['root_token']"); K2=$(echo "$INIT2" | j "d['keys'][0]")
unseal3 18211 "$K2"; sleep 2
docker cp "$W/snap.snap" s2-raft-b:/tmp/snap.snap
docker exec -e BAO_TOKEN="$ROOT2" s2-raft-b bao operator raft snapshot restore -force /tmp/snap.snap >/dev/null
sleep 2
unseal3 18211 "${KEYS[1]}" "${KEYS[3]}" "${KEYS[4]}"   # a different set of 3 of the original 5 shares
sleep 3
T1=$(date +%s.%N)

echo "== verify on host 2 with the ORIGINAL root token"
PUB_A2=$(api 18211 "$ROOT" GET transit/keys/org-a-k1 | j "d['data']['keys']['1']['public_key']")
PUB_B2=$(api 18211 "$ROOT" GET transit/keys/org-b-k1 | j "d['data']['keys']['1']['public_key']")
[ "$PUB_A" = "$PUB_A2" ] && [ "$PUB_B" = "$PUB_B2" ] && echo "public keys identical (kids unchanged): OK" || { echo "PUBLIC KEYS DIFFER"; exit 1; }
V=$(api 18211 "$ROOT" POST transit/verify/org-a-k1 "{\"input\":\"$INPUT\",\"signature\":\"$SIG\",\"hash_algorithm\":\"sha2-256\",\"marshaling_algorithm\":\"jws\"}" | j "d['data']['valid']")
echo "old signature verifies after restore: $V"
N=$(api 18211 "$ROOT" POST transit/sign/org-a-k1 "{\"input\":\"$INPUT\",\"hash_algorithm\":\"sha2-256\",\"marshaling_algorithm\":\"jws\"}" | j "d['data']['signature'][:9]")
echo "new signing after restore: $N"
python3 -c "print('restore + unseal on clean host: %.1f s (excludes snapshot transfer)' % ($T1 - $T0))"
docker rm -f s2-raft-b >/dev/null; rm -rf "$W"

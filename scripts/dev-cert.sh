#!/usr/bin/env bash
# A self-signed certificate for the Console stack on this machine (deploy/compose/compose.console.yaml). Development only: it is written to deploy/compose/certs, which Git ignores.
# The key is readable by others on this machine because the container's unprivileged user must read it through the mount. Never use it anywhere else.
set -euo pipefail
DIR="$(cd "$(dirname "$0")/../deploy/compose" && pwd)/certs"
if [ -f "$DIR/dev.crt" ] && openssl x509 -checkend 86400 -noout -in "$DIR/dev.crt" >/dev/null 2>&1; then exit 0; fi
mkdir -p "$DIR"
# Git Bash on Windows would otherwise rewrite the subject into a Windows path. Other shells ignore this.
export MSYS2_ARG_CONV_EXCL="/CN="
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 30 -keyout "$DIR/dev.key" -out "$DIR/dev.crt" -subj "/CN=platform.auth.localhost" \
  -addext "subjectAltName=DNS:platform.auth.localhost,DNS:*.auth.localhost,DNS:localhost,IP:127.0.0.1" -addext "basicConstraints=critical,CA:TRUE" -addext "extendedKeyUsage=serverAuth" 2>/dev/null
chmod 644 "$DIR/dev.crt" "$DIR/dev.key"
echo "Development certificate written to $DIR (valid 30 days)"

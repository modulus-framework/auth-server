#!/bin/sh
# A private CA and the certificate the web instances serve to the proxy and to themselves (never to browsers). Run again to replace both, then restart proxy, web1 and web2.
#   sh internal-certs.sh <directory> <name>...          e.g. sh internal-certs.sh internal-tls auth.example.com '*.auth.example.com'
# The names must cover every organization's host name, custom domains included: the Console's and the Account Portal's backends call their own instance and check the certificate against the
# organization's name. A name that is missing makes sign-in fail there. The CA key is destroyed after signing. The files are world-readable so that the containers' accounts can read them;
# the directory keeps other accounts of this machine out.
set -eu
[ $# -ge 2 ] || { echo "usage: internal-certs.sh <directory> <name>..." >&2; exit 2; }
directory=$1
shift
names="DNS:localhost,IP:127.0.0.1"
for name in "$@"; do
  case $name in *[!A-Za-z0-9.*-]*|"") echo "internal-certs: '$name' is not a host name" >&2; exit 2 ;; esac
  names="$names,DNS:$name"
done
mkdir -p "$directory"
chmod 700 "$directory"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 825 -keyout "$work/ca.key" -out "$directory/ca.crt" -subj "/CN=synvro-internal-ca" \
  -addext "basicConstraints=critical,CA:TRUE,pathlen:0" -addext "keyUsage=critical,keyCertSign" 2>/dev/null
openssl req -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -keyout "$directory/web.key" -out "$work/web.csr" -subj "/CN=localhost" 2>/dev/null
printf "subjectAltName=%s\nbasicConstraints=CA:FALSE\nextendedKeyUsage=serverAuth\n" "$names" > "$work/ext"
openssl x509 -req -in "$work/web.csr" -CA "$directory/ca.crt" -CAkey "$work/ca.key" -CAcreateserial -days 825 -extfile "$work/ext" -out "$directory/web.crt" 2>/dev/null
chmod 644 "$directory/ca.crt" "$directory/web.crt" "$directory/web.key"
echo "Internal certificate for $names written to $directory (valid 825 days)"

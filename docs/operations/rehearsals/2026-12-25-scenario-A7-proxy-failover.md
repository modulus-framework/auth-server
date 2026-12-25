# Rehearsal, scenario A7 again, and the proxy fix for G-51 (2026-12-25)

Linux, rootless Podman, one machine, tiny data. Previous release `c2ac06f`, current tree the per-application PKCE and RS256 change.

## Before the fix
Three runs, every check passed, but token requests timed out during replacements: 1, 2 and 1 of about 280. A control run of the old code on both sides saw none in its six replacements. The one request traced in the proxy log went to `web3` 0.8 s before HAProxy marked it down; no connection was made and HAProxy answered 503 after 16 s. The client gives up at 10 s.

`scripts/compose-proxy-failover-check.py` reproduces it: HAProxy 503 after 15 s (address gone) and 20 s (silent instance); Nginx 3 s (gone) and no answer within 30 s (silent; its default connect timeout is 60 s).

## Fix
`haproxy.cfg`: `timeout connect 3s`, `option redispatch 1`. `nginx.conf`: `proxy_connect_timeout 3s`. Only a connection that was never made is retried.

## After the fix
- The check passes for both proxies: every request answered 200 in at most 3 s.
- A7 twice (the new HAProxy configuration on the proxy throughout): every check passed, 290 of 290 and 274 of 274 token requests answered 200.
- `compose-proxy-check.py haproxy` and `nginx` pass.

## What this does not show
Load; a request already sent to an instance that then dies (not retried, by design); Nginx in a rolling rehearsal (its stack has one upstream name).

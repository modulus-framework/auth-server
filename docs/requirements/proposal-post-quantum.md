# Proposal: post-quantum cryptography

**Status:** part 2 deferred until a relying party asks. Asked for on 2026-12-25 ("use post-quantum cryptography for security"). Part 1 is done.

## What is at risk
A large quantum computer would break RSA and elliptic curves (RS256, ES256, ECDHE), not AES-256, SHA-2 or our password hashing. Two different risks:
- **Recorded traffic, decrypted later.** A real risk today, because the recording happens today.
- **Forged signatures.** Needs the quantum computer to exist while the key is still trusted. Access tokens live 10 minutes and signing keys rotate.

## 1. Key exchange in TLS (done 2026-12-25)
`deploy/proxy/haproxy.cfg` and `nginx.conf` put `X25519MLKEM768` first; checked against both proxy images (the group is a Proposed Standard, RFC 10024), and `compose-proxy-check.py` checks it where the machine's OpenSSL can. Not covered: connections inside the deployment (application, PostgreSQL, Valkey, OpenBao), outbound calls, and a web host reached without the proxy (the .NET runtime image has OpenSSL 3.0.13, which has no ML-KEM).

## Already resistant
Codes and refresh tokens are sealed with AES-256 (`A256KW`, `A256CBC-HS512`).

## 2. ML-DSA token signatures (not built)
Proposal: a third choice of `idTokenSigningAlg`, `ML-DSA-65` (RFC 9964), opt-in per application. `ES256` stays the default; nothing is replaced.

| Needed | State on 2026-12-25 |
|---|---|
| Signing in OpenBao Transit | Available since 2.7; we run 2.7.4. Not tried here |
| .NET: `MLDsa`, `Microsoft.IdentityModel` `MlDsaSecurityKey` | In 8.23.0, which we reference. Needs OpenSSL 3.5 |
| Runtime image with OpenSSL 3.5 | **No:** `aspnet:10.0` is Ubuntu 24.04 with 3.0.13. A base image change |
| OpenIddict publishing an ML-DSA key in the JWKS | **Unknown.** Spike first: one library is reported to drop such keys silently |
| Stable APIs only (owner, 2026-12-25) | **Unchecked:** no experimental .NET or library API may be used for this |
| Relying parties that verify it | Few |
| Size | An ML-DSA-65 token is several KB: check header and cookie limits |

**Decided 2026-12-25** (owner: follow the recommendation): wait. A spike (the unknown rows) when a relying party asks for it, then decide. It is a new feature, so it waits on the owner (rule of 2026-11-25).

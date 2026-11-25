# Quickstart: Organization and tenancy

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Create organization `acme` with hostname `acme.auth.localhost`
2. `curl https://acme.auth.localhost/.well-known/openid-configuration` returns 200
3. `curl -H "Host: nope.auth.localhost" …` returns 421
4. Suspend `acme`; the discovery URL and token endpoint return the organization-unavailable response within 5 s

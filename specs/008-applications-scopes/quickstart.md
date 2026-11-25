# Quickstart: Applications and scopes/resources

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Create a SPA app; no secret is issued
2. Create a web app; the secret is returned once; a second GET omits it
3. Rotate; both secrets work during overlap; after overlap only the new one

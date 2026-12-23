# Quickstart: OIDC federation

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Register a second Synvro organization as an IdP (generic OIDC)
2. Click the IdP button on the login page and sign in
3. Try linking with an unverified email claim; confirm refusal

Step 1 and 2 need the providers' address to be HTTPS; the development stack is not. Not yet run on a stack (see `tasks.md`, T021).

# Quickstart: MFA / TOTP and recovery codes

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Enrol TOTP with an authenticator or `oathtool`; confirm
2. Log out and in; complete the TOTP challenge
3. Use a recovery code once; a second use fails

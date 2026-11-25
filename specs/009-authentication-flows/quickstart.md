# Quickstart: Authentication flows and Auth Portal

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Sign in to the test SPA; observe the login page CSP header
2. Enable MFA for the app; log in again and complete TOTP
3. Open a second app: no login prompt (SSO). Log out: both sessions end

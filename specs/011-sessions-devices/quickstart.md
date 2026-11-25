# Quickstart: Sessions and devices

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Log in from two browsers; list sessions
2. Revoke one; its next refresh and SSO fail; the other continues
3. Set concurrent limit to 1 with evict-oldest; log in again; the first is evicted
4. Set device lock to `enforce` (step-up, reason); sign in from an unenrolled browser: no session, generic `device_not_authorized`; the enrolled browser signs in
5. From the unenrolled browser, request enrollment; approve it as an administrator; sign in from it; revoke it and watch its session and next refresh fail
6. Switch to `monitor`; sign in from an unknown device and see it in the device-readiness report

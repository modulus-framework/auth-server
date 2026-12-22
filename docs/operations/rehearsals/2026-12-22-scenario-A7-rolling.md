# Rehearsal, scenario A7: rolling upgrade and rolling rollback of three web instances (2026-12-22)

Plan: `../rehearsal-plan-rollback-failover.md` (A7, added to scenario A). Script: `python3 scripts/compose-rolling-rehearsal.py` (on Windows `py`). Own Compose project `synvro-rehearsal-r-<time>`, removed afterwards (no container or volume left). Windows, Docker Desktop, one machine, tiny data. Previous release `75fbd6d`, current tree `94a9296`.

## What was done
- R1: the previous release on three web instances behind HAProxy (TLS to the application, `compose.scale.yaml`) and one worker; owner enrolled, machine client made; all checks pass.
- R2: the current tree built, its migrator run (`audit:0008`, `organization-tenancy:0011`, `sessions:0006`, all additive), then each instance replaced in turn: `docker stop`, `rm`, then `compose up --no-recreate --scale web=3 web`, which creates only the missing instance from the new image; wait until healthy plus 6 s for the proxy's health check; then the worker.
- R3: the previous images built again, the worker replaced first, then the three instances one at a time, over the migrated database, the migrator not run.
- After every step (clusters of `previous,previous,current`, `previous,current,current`, and the mirror images in R3): the owner signs in twice with the authenticator (some instance issues the token) and each token is used on six requests in a row (the proxy takes turns, so every instance sees it); the machine client's token is issued. A thread asked for a machine token every 1.5 s throughout, with no retry.

## Result
- All steps passed, including in the mixed states: a token issued by an old instance was accepted by new ones and the reverse (the six requests all answered 200), key list, signing key rotation and `audit:verify` pass at the end of R2 and R3. 253 of 253 token requests answered 200, none failed or timed out, 5 to 7 of them during each replacement.
- Replacing one instance took 12 to 13 s (stop, create, healthy, plus the 6 s wait); the whole of R2 about 3 minutes, R3 the same (these include checks and sign-ins, not just the swap).
- Compose names the new instance with the next free number (`web-4`, `web-5`, ...), not the old one's. An operator script or a log search by container name must not assume `web-1`.

## What this does not show
- **Few requests in the window**: about one every 1.5 s, because the token endpoint allows 60 a minute per client and the first run at 10 a second was refused with 429 (the limit working as designed, not a finding). With more traffic, requests in flight on a stopping instance and the proxy's detection time (`inter 2s fall 3`, up to about 6 s) could fail; this run does not measure that. `docker stop` is graceful; a killed instance is not covered.
- Migrations that the old code cannot work with (that is A4: every sign-in fails with 500), one worker only, a cold build, real data, a real orchestrator (rolling updates by Kubernetes, Nomad and the like were not tried).
- Readiness is the instances' own health check; the proxy does not publish `/health/ready`.

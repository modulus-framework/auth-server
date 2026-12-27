# Dependency and licence inventory

**Status legend:** *Per BRS* = licence as stated in BRS §2, not independently verified · *Claimed* = stated by the author from general knowledge, **not verified** · *Declared* = SPDX expression read from the exact version's package metadata (nuspec); licence text not yet read · *Verified* = licence text of the exact version checked (fill in version, date, reviewer). **Nothing is Verified yet.** All entries must be verified at version-lock time (M0) and re-verified on upgrade.

## Runtime and platform
| Component | Purpose | Licence (claimed) | Status | Version (locked) | Notes |
|---|---|---|---|---|---|
| .NET 10 / ASP.NET Core | Backend | MIT | Per BRS | | LTS |
| Entity Framework Core (`Microsoft.EntityFrameworkCore`) | Persistence | MIT | Verified | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences read from the nuspecs); locked 2026-11-21 (nuspec SPDX `MIT`); transitive packages checked MIT |
| Npgsql.EntityFrameworkCore.PostgreSQL | EF Core PostgreSQL provider | PostgreSQL licence | Verified | 10.0.4 | locked 2026-11-21 (nuspec SPDX `PostgreSQL`); same version line as Npgsql |
| YamlDotNet | OpenAPI diff gate (tools/Synvro.Gates); contract body checks (tests/Isolation.Tests) | MIT | Declared | 18.1.2 | locked 2026-11-21 (nuspec SPDX `MIT`); 18.1.0 to 18.1.2 on 2026-12-22 for GHSA-r5w3-c3gf-w53h (high: recursive node hashing can exhaust the stack; fixed in 18.1.2), licence re-checked below; build-time tool and tests only |
| Npgsql | PostgreSQL driver | PostgreSQL licence | Declared | 10.0.4 | locked 2026-11-20 (nuspec SPDX `PostgreSQL`) |
| Dapper | Read queries | Apache-2.0 | Declared | 2.1.100 | locked 2026-11-21 (nuspec SPDX `Apache-2.0`); BRS §16 |
| OpenIddict (`OpenIddict.AspNetCore`, `OpenIddict.EntityFrameworkCore`) | OAuth/OIDC engine | Apache-2.0 | Verified | 7.10.1 | updated 2026-12-25 from 7.9.0 (same major; licences of the new packages read from their nuspecs); referenced by `Synvro.Modules.Protocol.Infrastructure` since 2026-11-22; locked 2026-11-21 for spike S1 (nuspec SPDX `Apache-2.0`, net10.0 targets); transitives Microsoft.IdentityModel.* 8.23.0 are MIT; Protocol module Infrastructure only |
| Microsoft.IdentityModel.JsonWebTokens | Access-token checks in the resource-server helper `Synvro.ResourceServer` (FR-OID-009, FR-OID-010), not in the server | MIT | Declared | 8.26.0 | updated 2026-12-25 from 8.23.0 (same major; licences of the new packages read from their nuspecs); added as a direct reference 2026-12-08; the same version OpenIddict 7.9.0 already brings in, so nothing new is shipped by the server; nuspec SPDX `MIT` read for it and its dependencies `Microsoft.IdentityModel.Tokens`, `.Logging`, `.Abstractions` 8.23.0 (all MIT) and `Microsoft.Bcl.Cryptography` (MIT); used by `src/ResourceServer`, and since 2026-12-23 by `Synvro.Modules.OidcFederation.Infrastructure` to check external providers' ID tokens (module 014) |
| Microsoft.Bcl.Cryptography | Transitive only (through Microsoft.IdentityModel.Tokens, so OpenIddict and `Synvro.ResourceServer`); pinned to a patched version | MIT | Declared | 10.0.16 | pinned 2026-12-14: 10.0.2 has advisory GHSA-jhxf-6qff-p2jg (CVE-2026-128145, denial of service, high; fixed in 10.0.16), which failed every build; nuspec SPDX `MIT` read for 10.0.16; no dependencies on net10.0 |
| PostgreSQL | Database | PostgreSQL licence | Per BRS | | |
| Valkey | Cache | BSD-3-Clause | Per BRS | | |
| StackExchange.Redis | Valkey client (shared rate limit counters, ADR-009), `BuildingBlocks.Infrastructure` only | MIT | Declared | 3.6.0 | updated 2026-12-25 from 3.4.35 (same major; licences of the new packages read from their nuspecs); locked 2026-11-27 (nuspec SPDX `MIT`; the package carries no licence file); latest stable that day, published 2026-11-12; dependencies `RESPite` 3.4.35, `System.IO.Hashing` 10.0.13 and two `Microsoft.Extensions` abstractions, all nuspec `MIT`; `dotnet list package --vulnerable` reported nothing; works with Valkey 8 in the tests |
| OpenBao | Secrets/keys | MPL-2.0 | Per BRS | | unmodified |
| Otp.NET | TOTP | MIT | Per BRS | | |
| fido2-net-lib | Passkeys and security keys (R2) | MIT | Per BRS | | |
| FIDO Metadata Service data | Not used at R2 (manual AAGUID allow-list); possible later | terms to verify | Claimed | | verify before any use |
| SMS/voice provider adapters | Phone OTP (R2): generic HTTP adapter first, no vendor SDK | to verify per provider | Claimed | | vendor terms to verify before any vendor adapter |
| APNs / FCM | Mobile push (R3): called through their HTTP APIs, no vendor SDK | service terms to verify | Claimed | | verify before use |
| iOS and Android push SDKs | Synvro-authored SDKs (R3) | MIT (ADR-015) | Not applicable | | Synvro-authored |
| NSec.Cryptography | Argon2id password hashing (ADR-004), module 004 Infrastructure only | MIT | Verified | 26.4.0 | added 2026-11-27: licence file of 26.4.0 read (MIT, Copyright (c) 2026 Klaus Hartke); only dependency `libsodium`; `dotnet list package --vulnerable` reported nothing that day. Benchmark on a Ryzen 5 8600G, m=64 MiB t=3: libsodium 48 ms, BouncyCastle 2.7.0 264 ms, same output, so BouncyCastle (already shipped through MailKit) was not chosen. Konscious.Security.Cryptography was not evaluated. libsodium computes Argon2 with p=1 and a 16-byte salt only: importing hashes with other values (FR-USR-007) will need another verifier |
| libsodium (NuGet package with native libraries) | Used by NSec.Cryptography | ISC | Verified | 1.0.22 | licence file of 1.0.22 read (ISC, Copyright (c) 2013-2026 Frank Denis); native code shipped in the web host; on Windows it needs the Visual C++ runtime (not tested) |
| PBKDF2-HMAC-SHA256 (`System.Security.Cryptography`, .NET BCL) | Interim password hasher (module 004) | n/a (framework) | Verified | MIT (runtime) | No package added. Since Argon2id (2026-11-27) it only verifies hashes stored before, which are converted at the next successful login. |
| Microsoft.AspNetCore.OpenApi | Description of the admin and account APIs made from the code (FR-API-001), web host only | MIT | Declared | 10.0.16 | added 2026-12-27 (nuspec SPDX `MIT`); brings `Microsoft.OpenApi` (next row) and nothing else |
| Microsoft.OpenApi | Transitive of `Microsoft.AspNetCore.OpenApi`, not referenced directly | MIT | Declared | 2.13.0 | 2026-12-27 (nuspec SPDX `MIT`); no dependencies on net8.0 or later |
| MailKit | SMTP client of module 003 | MIT | Declared | 4.18.2 | updated 2026-12-25 from 4.18.1 (same major; licences of the new packages read from their nuspecs); locked 2026-11-23 (nuspec SPDX `MIT`); transitives MimeKit 4.18.1 (MIT), BouncyCastle.Cryptography 2.7.0 (MIT), System.Formats.Asn1 (MIT); `System.Security.Cryptography.Pkcs` pinned to 10.0.15 (MIT) because 10.0.0 has advisory GHSA-846f-f764-76mx |
| System.Security.Cryptography.Pkcs | Security pin of a MailKit transitive (module 003) | MIT | Declared | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences of the new packages read from their nuspecs); nuspec SPDX `MIT` (read 2026-11-25); pinned because 10.0.0 has advisory GHSA-846f-f764-76mx |
| Quartz.NET | Scheduling | Apache-2.0 | Claimed | | |
| LDAP client (e.g. Novell.Directory.Ldap.NETStandard) | LDAP/AD sync (spec 107, R2) | MIT (to verify) | Claimed | | choose and verify before 107 starts |
| OAuth provider adapters (own, or e.g. AspNet.Security.OAuth.Providers) | Social login presets (spec 022, R1.1) | to verify | Claimed | | prefer own thin adapters |
| RADIUS client | RADIUS authenticator (spec 109, R2) | to verify | Claimed | | or own implementation |
| Microsoft.AspNetCore.Authentication.Negotiate | Kerberos/SPNEGO (spec 203, R3) | MIT (to verify) | Claimed | | needs system Kerberos libraries; verify their licence |
| Fluid.Core | Template engine for 003, 009, 019 (spike S4 decision 2026-11-21); in use by module 003 since 2026-11-23 | MIT | Declared | 3.0.1 | updated 2026-12-25 from 3.0.0 (same major; licences of the new packages read from their nuspecs); locked 2026-11-21 (nuspec SPDX `MIT`); transitives Parlot (BSD-3-Clause), TimeZoneConverter (MIT), Microsoft.Bcl.* (MIT); used only behind the `SafeModel` whitelist converter |
| Scriban | Rejected candidate in spike S4; referenced only by the throwaway `spikes/s4` project, never shipped | BSD-2-Clause | Declared | 7.6.1 | remove from `Directory.Packages.props` when `spikes/s4` is archived |
| Serilog | Logging | Apache-2.0 | Per BRS | | |
| OpenTelemetry .NET | Telemetry | Apache-2.0 | Per BRS | | |
| SAML library | R3 | **unknown** | **Unverified** | | spike S5 |
| PDF library | Reports R1.1 | **unknown** | **Unverified** | | exclude non-OSI community licences |
| Offline GeoIP database | Session location (optional) | **unknown** | **Unverified** | | check redistribution terms |
| Breached-password list | Password policy | **unknown** | **Unverified** | | check redistribution terms. Since 2026-11-28 Synvro reads a list the operator supplies and neither bundles nor distributes one: the operator checks the terms (spec 004 section 9) |

## Frontend
| Component | Purpose | Licence (claimed) | Status |
|---|---|---|---|
| React, react-dom | UI | MIT | Declared | 19.3.1 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| TypeScript | Language | Apache-2.0 | Per BRS |
| Radix UI (`@radix-ui/react-*`) | Accessible primitives | MIT | Declared | 1.x (dialog 1.3.1 latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| Tailwind CSS | Styling | MIT | Declared | 4.3.5 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| Vite, @vitejs/plugin-react | Build | MIT | Declared | 8.3.8 / 6.3.0 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| OpenAPI client generator | API client | to verify | Claimed |
| Playwright (`@playwright/test`) | E2E tests | Apache-2.0 | Verified | 1.65.1 (pinned) | owner-approved 2026-11-21; licence text of 1.65.1 read in `node_modules` 2026-11-25 (also `playwright`, `playwright-core` 1.65.1: Apache-2.0); `license-npm` gate passes |
| axe-core, @axe-core/playwright | Accessibility tests | MPL-2.0 | Declared | 4.14.1 / 4.14.0 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text; MPL-2.0 is allowed unmodified; test tooling only, not shipped |

## Infrastructure and tooling (not linked into the product)
| Component | Purpose | Licence (claimed) | Status | Notes |
|---|---|---|---|---|
| HAProxy | Reverse proxy | GPL-2.0 (community) | Claimed | separate service, unmodified, not shipped; BRS lists "open-source editions"; example and check use `haproxy:3.2-alpine` (3.2.28, 2026-12-05) |
| Nginx | Reverse proxy | BSD-2-Clause | Claimed | unmodified, not shipped; example and check use `nginx:1.28-alpine` (1.28.3, 2026-12-05) |
| Prometheus | Metrics (scrapes the in-process `/metrics` endpoint; no Prometheus client package: the host uses `System.Diagnostics.Metrics` and a small text exporter) | Apache-2.0 | Per BRS | |
| Alertmanager | Alert delivery; in this repository only the delivery check of the development stack (`prom/alertmanager:v0.35.1`, with `prom/prometheus:v3.16.0`; images unmodified, not shipped) | Apache-2.0 | Verified | added 2026-11-28: `LICENSE` of both upstream repositories read (main branch, not the tagged versions); the images' other contents were not examined |
| Grafana OSS | Dashboards | AGPL-3.0 | Per BRS | optional, separate, unmodified |
| Docker Engine / Podman | Containers | Apache-2.0 | Per BRS | |
| Open Policy Agent | Advanced policy (R2) | Apache-2.0 | Per BRS | optional |
| Testcontainers, Testcontainers.PostgreSql | Evaluated for integration tests (module 001) and **not adopted**: its container start call hangs on Podman; the isolation fixture starts a container through the CLI instead | MIT | Declared | 4.17.0 | removed from `Directory.Packages.props` 2026-11-21; revisit if CI uses Docker |
| xunit | Tests | Apache-2.0 | Declared | 2.9.3 | locked in `Directory.Packages.props` 2026-11-20 |
| xunit.runner.visualstudio | Test runner | Apache-2.0 | Declared | 3.1.5 | locked 2026-11-20 |
| Microsoft.NET.Test.Sdk | Test host | MIT | Declared | 17.14.2 | updated 2026-12-25 from 17.14.1 (same major; licences of the new packages read from their nuspecs); locked 2026-11-20 |
| coverlet.collector | Coverage | MIT | Declared | 6.0.4 | locked 2026-11-20 |
| Microsoft.AspNetCore.TestHost | In-memory HTTP host for tests | MIT | Declared | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences of the new packages read from their nuspecs); locked 2026-11-21 |
| Microsoft.AspNetCore.Mvc.Testing | Starts the real web host in memory, for the authorization sweep of its routes (tests only) | MIT | Declared | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences of the new packages read from their nuspecs); locked 2026-12-25 |
| Microsoft.Extensions.Hosting | Worker host | MIT | Declared | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences of the new packages read from their nuspecs); locked 2026-11-20 |
| Microsoft.Extensions.DependencyInjection(.Abstractions) | DI for building blocks and tests | MIT | Declared | 10.0.16 | updated 2026-12-25 from 10.0.15 (same major; licences of the new packages read from their nuspecs); locked 2026-11-21 |
| .NET SDK 10.0.403 | Build | MIT | Per BRS | 10.0.403 | pinned in `global.json` |
| NetArchTest / ArchUnitNET | Architecture tests (type-level rules, later) | MIT / Apache-2.0 | Claimed | | NetArchTest.Rules 1.3.2 carries no licence in its package metadata, so it is **not** added; the module boundary rules parse project references instead (tests/Architecture.Tests). Verify the licence text before adding either library |
| k6 or NBomber | Load tests | AGPL-3.0 (k6) / to verify | Claimed | tool only, not distributed |
| PgBouncer | Optional connection pooler; used in spike S3 to test transaction pooling, not part of the reference topology | ISC (to verify) | Claimed | | spike tool only until verified |
| gitleaks, Trivy / OSV-Scanner, CycloneDX tooling | Supply-chain checks | MIT / Apache-2.0 | Claimed | |
| Mailpit | Dev mail catcher | MIT | Claimed | dev only |
| OWASP ZAP | DAST baseline | Apache-2.0 | Claimed | |
| TypeScript | Language (web) | Apache-2.0 | Declared | 7.0.2 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| @tanstack/react-table (TanStack Table) | Headless data grid over semantic `<table>` | MIT | Declared | 9.3.1 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text; accessibility checked in spike S4 supporting check, fallback is a plain paginated table |
| openapi-typescript, openapi-fetch | Typed API client generated from the OpenAPI contracts | MIT | Declared | 7.13.0 / 0.17.0 (latest seen) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| @redocly/cli | Bundles the OpenAPI contracts (external $refs to openapi-common.yaml) before openapi-typescript | MIT | Declared | 2.99.0 (2026-12-25) | owner-approved 2026-11-21 (build-time tool only, not shipped); lock the exact version in `web/package-lock.json` and re-check its licence text |
| msw (Mock Service Worker) | API mocks for development and tests | MIT | Declared | 3.0.13 (2026-12-25) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| Vitest, @testing-library/react | Web unit and component tests | MIT | Declared | 5.1.2 / 16.3.3 (2026-12-25) | owner-approved 2026-11-21; licence declared in npm registry metadata; lock the exact version in `web/package-lock.json` and re-check its licence text |
| OIDF conformance suite | OIDC conformance | to verify | Claimed | tool only |
| Keycloak (`quay.io/keycloak/keycloak:26.4`) | The external OpenID provider of `scripts/compose-federation-check.py` (module 014) | Apache-2.0 | Claimed | added 2026-12-24; separate service, unmodified, not shipped, test only; licence text not read |

## Review log
| Date | Reviewer | Scope | Result |
|---|---|---|---|
| 2026-11-21 | Owner (via backend agent) | Transitive npm licences found by the new `license-npm` gate: MIT-0 (@csstools/*), Python-2.0 (argparse), BlueOak-1.0.0 (graceful-fs, lru-cache), CC0-1.0 (mdn-data) | Approved; allow-list extended in license-policy.md, AGENTS.md/CLAUDE.md and LicenseGate.DefaultAllowList; `license-npm` gate green on `web/package-lock.json` |

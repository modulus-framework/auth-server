# Traceability overview

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part J
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

| BRS items | Owning spec | Release |
|---|---|---|
| PLT-001/004/005/006/010/011 | 002, 006, 003 | R1 |
| PLT-002/007/008/009/013 | 002, 015, 020 | R1 (008/009 basic) |
| PLT-012/014/015/016 | 002, 016, 001 | R1 |
| RLM-001–007, 010–013, 015–018, 021 | 001 (+006 for 015/016) | R1 |
| RLM-008/009/014/019/020/022 | 019, 003, 014, 020, 001 | R1.1 / R1 |
| USR-001–009, 012–014 | 004 | R1 |
| USR-010/011/015/017/018 | 004 | R1 |
| USR-005, USR-016 | 004 | R1.1 / R2 |
| Unit/Group §5.4 | 005 | R1 |
| §5.5 methods: password, TOTP, recovery, OIDC login | 009, 010, 014 | R1 |
| §5.5 Email OTP | 010 | R1.1 |
| §5.5 Phone OTP, SMS OTP (voice) | 104 | R2 (interface only in R1) |
| §5.5/§5.6 authentication policy and assurance | 010 (FR-MFA-004), 106 | R1 / R2 |
| §5.5 mobile push (A-16) | 105 | R3 |
| §5.5 WebAuthn: passkeys and security keys | 100 | R2 |
| §5.5 SAML Login | 200 | R3 |
| §5.5 Risk-based auth | 202 | R3 |
| §5.7 flows | 007 | R1 (Device R1.1, Token Exchange R2+ pending S1) |
| §5.8/5.9 | 008 | R1 |
| §5.10 RBAC/basic ABAC | 013 | R1 |
| §5.10 advanced | 102 | R2 |
| §5.11 | 011 | R1 |
| §5.12 | 014 / 201 | R1 / R3 |
| §5.13 | 200 | R3 |
| §5.14 | 006 | R1 |
| §5.15 | 012 | R1 |
| §5.16 SCIM | 101 | R2 |
| §5.17 | 015 / 103 | R1 / R2 |
| §5.18 | 003 | R1 |
| §5.19 | 019 | R1.1 |
| §5.20 | 016 | R1 |
| §5.21, §12 | 020 | R1 / R1.1 |
| SEC-001–020 | Constitution, security-baseline, per-module | R1 |
| BR-001–025 | Mapped individually in `traceability.csv` (e.g., BR-008→007/008, BR-012→004/007, BR-017→007/011, BR-022→012/007, BR-023→014) | R1 |
| Casdoor-parity items (BRS-v1.1 A-18; no BRS v1.0 ids, so no CSV rows) | 022, 107, 108, 109, 110, 203, 204; extensions in 004, 009, 010, 019, 021 | R1.1 / R2 / R3 |
| AC-001–025 | `test-strategy.md` maps each AC to a milestone gate (AC-021 → M-R2, AC-022 → M-R3) | R1/R2/R3 |

Note: AC-021 (SCIM) and AC-022 (SAML) are **not** R1 acceptance criteria. The BRS lists them as pre-production acceptance, which conflicts with its own release table (F-01). The pack marks them as release-specific gates.

Row-level mapping: [`traceability.csv`](traceability.csv). Regenerate/verify with `scripts/check-traceability.ps1`.

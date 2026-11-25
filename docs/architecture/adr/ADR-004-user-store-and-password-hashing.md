# ADR-004: User store and password hashing

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
BRS §7.3 forbids OpenIddict entities as the user model. ASP.NET Core Identity couples users to its own store and cookie model.

## Options considered
(a) ASP.NET Core Identity stores. (b) Custom user domain with our own repositories, using only abstractions (IPasswordHasher) from the framework.

## Decision
Option (b). Argon2id by default (parameters chosen by benchmark in M2 for ≈100 ms per hash on reference hardware, never below m=19 MiB, t=2, p=1) behind our own IPasswordHasher that can verify imported PBKDF2/bcrypt hashes and rehash on login. NIST 800-63B policy; offline breached-password check.

## Consequences
More code than adopting Identity, but organization-aware uniqueness, lifecycle states, anonymisation and attribute schemas fit without fighting a framework.

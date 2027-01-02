# Feature Specification: Notifications

**Spec ID**: `003-notifications`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.18, PLT-011, RLM-009  
**Depends on**: 001  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Channel-agnostic notification delivery (SMTP in R1), templates with localisation, outbox-backed retries, delivery status and history.

- **Owns:** notify
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — User receives verification and reset emails (P0)
As an end user, I want reliable emails so that I can verify my address and recover my account.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Organization uses its own SMTP (P1)
As an organization administrator, I want to use our SMTP server so that mail comes from our domain.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-NTF-001** Provider abstraction `INotificationChannel` (SMTP implemented with MailKit, MIT). Per-organization SMTP override with platform default. SMTP credentials stored as vault references. TLS certificates are always validated (chain, validity period, server purpose, host name) and there is no setting that turns validation off. The operator may trust private certificate authorities in addition to the system ones with `Notifications:Smtp:TrustedCaBundlePath` (see section 7). ⇢ 5.18, PLT-011, RLM-009
- **FR-NTF-002** Delivery through the outbox with retry (exponential backoff, max 8 attempts, dead-letter), status tracking, idempotent on `(template, subject, dedupe_key)`. ⇢ 5.18
- **FR-NTF-003** Template engine: sandboxed, localized (fallback chain `locale → organization default → en`), versioned. System templates for verification, reset, login alert, MFA change, suspension, security alert, account notice (2027-01-02: a change to a person's own account that is no security matter). ⇢ 5.18, 5.19
  *(architect decision, 2026-11-25, delegated by the owner)* The templates that carry a one-time link (verification, password reset, enrollment) are restricted so that the link cannot reach another server. HTML may use only `p br a strong em b i ul ol li h1 h2 h3 div span`, without attributes, except `<a href="{{ link }}">`. Their only template syntax is a plain `{{ name }}` of an allowed variable: no tags, filters, literals or trimming dashes. The subject never holds the link; outside the one `href`, `{{ link }}` stands alone between spaces, line ends or block elements. No part may contain a written address (`://`, `//`, `www.`, `mailto:`) or a character reference other than `&amp;`, `&nbsp;` and `&copy;`. The same check applies when a stored organization template is rendered: one that fails it is not sent. A bare domain name written as text cannot be recognised, but it cannot receive the link.
- **FR-NTF-004** Notification history (metadata only, **no tokens/links retained after expiry**). ⇢ 5.18

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-NTF-01 [FR-NTF-001] Given an organization with its own SMTP override, when a mail is sent, then the organization server is used; without override, the platform default is used; credentials are never returned by the API.
- AS-NTF-07 [FR-NTF-001] Given a configured private CA bundle, when the SMTP server presents a valid certificate issued under it (STARTTLS or implicit TLS), then the connection succeeds and the mail is sent with authentication; the system CAs stay trusted.
- AS-NTF-08 [FR-NTF-001] Given a certificate that is untrusted, expired, issued for another host name or not valid for server authentication, when connecting, then it is refused before any credential or mail is sent; given a configured bundle that is unreadable or invalid, when the worker starts, then startup fails.
- AS-NTF-02 [FR-NTF-002] Given SMTP down, when a notification is queued, then it is retried with exponential backoff up to 8 times then dead-lettered with an alert.
- AS-NTF-03 [FR-NTF-002] Given the same (template, subject, dedupe_key) queued twice, when processed, then one message is sent.
- AS-NTF-04 [FR-NTF-003] Given a template referencing a non-allow-listed variable or filter, when saved, then 422 and the template is not stored.
- AS-NTF-10 [FR-NTF-003] Given a verification, reset or enrollment template that could send its link to another server (another element or attribute, another address, text joined to the link, logic around it, an encoded address), when saved or previewed, then 422 and nothing is stored; the system templates pass; a stored one that fails is not sent.
- AS-NTF-11 [FR-NTF-003] Given two administrators who read the same template, when both save, then the first is stored and the second gets 412 and changes nothing; a save without `If-Match` is 422. `"0"` names the built-in template, before any save.
- AS-NTF-05 [FR-NTF-003] Given a user locale without a template, when sending, then fallback goes locale → organization default → en.
- AS-NTF-06 [FR-NTF-004] Given a delivered password-reset email, when notification history is read, then metadata only is present and no token or link.
- AS-NTF-09 [FR-NTF-001] Given an administrator without a recent second factor, when they change the organization's mail server settings or a template, then 403 `auth.step_up_required` and nothing changes (owner decision 2026-11-25: whoever controls either can read or redirect password-reset links).

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |

## 7. Edge cases and design notes
- **Private CA bundle (owner decision, 2026-11-25).** `Notifications:Smtp:TrustedCaBundlePath` is optional and names a PEM file of CA certificates, mounted read-only. It is operator configuration only and applies to every SMTP connection, the platform server and organizations' own servers alike; organizations cannot set it. System CAs stay trusted. The bundle is read once at startup (restart to rotate). Startup fails if the file cannot be read, holds no certificate, holds anything other than certificates (for example a private key), a malformed block, a certificate that is not a CA, or one that is expired or not yet valid. For a chain under a private CA, revocation is checked whenever a certificate in it names a CRL or OCSP source, and an unobtainable answer refuses the connection; a chain that names none is accepted without a revocation check.
- SMTP down → retried then dead-lettered with alert; template with disallowed variable rejected at save; reset link never present in stored history.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None open. MailKit and Mailpit are listed in the dependency inventory; their licence texts and versions are verified when versions are locked in M0 (inventory task), not a specification question.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-NTF-001 | 5.18, PLT-011, RLM-009 |
| FR-NTF-002 | 5.18 |
| FR-NTF-003 | 5.18, 5.19 |
| FR-NTF-004 | 5.18 |

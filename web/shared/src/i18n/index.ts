// Minimal i18n scaffold (NFR-I18N-001): English only at R1, but no hard-coded
// user-facing strings — everything goes through a message catalog. RTL-ready
// layouts use CSS logical properties (handled in the apps' styles).

export type MessageKey = string;

export interface Catalog {
  [key: MessageKey]: string;
}

export const en: Catalog = {
  // Problem-details codes (FR-CON-005 / FR-ACC-005): every known code has a message.
  "error.unknown": "Something went wrong. Please try again.",
  "error.auth.unauthenticated": "Your session has expired. Please sign in again.",
  "error.auth.step_up_required": "Please re-enter your password to continue.",
  "error.authz.denied": "You do not have permission to do that.",
  "error.csrf.invalid": "Your session was refreshed. Retrying…",
  "error.concurrency.stale": "Someone else changed this item. Review the newer version before retrying.",
  "error.rate_limit.exceeded": "Too many requests. Please wait and try again.",
  "error.validation.failed": "Please fix the highlighted fields.",
  "error.platform.maintenance": "Synvro is under maintenance. Please try again later.",
  "error.service.unavailable": "The service is temporarily unavailable. Please try again later.",
  "nav.dashboard": "Dashboard",
  "nav.organizations": "Organizations",
  "nav.users": "Users",
  "nav.settings": "Settings",
  "nav.units": "Units",
  "nav.applications": "Applications",
  "nav.roles": "Roles & permissions",
  "nav.identityProviders": "Identity providers",
  "nav.sessions": "Sessions & devices",
  "nav.keys": "Keys",
  "nav.audit": "Security events & audit",
  "section.profile": "Profile",
  "section.password": "Password",
  "section.mfa": "Multi-factor authentication",
  "section.sessions": "Sessions",
  "section.devices": "My devices",
  "section.consents": "Consents",
  "section.loginHistory": "Login history",
  "section.linkedAccounts": "Linked accounts",
  "section.dataExport": "Data export",
  "section.accountDeletion": "Delete account",
  "error.user.current_password_wrong": "The current password is not right, or the account is locked for a while after too many tries.",
  "error.user.password_too_short": "The new password is too short.",
  "error.user.password_too_long": "The new password is too long.",
  "error.user.password_contains_username": "The new password must not contain your username or email address.",
  "error.user.password_contains_organization_name": "The new password must not contain the name of your organization.",
  "error.user.password_breached": "This password appears in a list of passwords exposed in data breaches. Choose a different one.",
  "error.user.password_reused": "You used this password recently. Choose a different one.",
  "error.account.second_step_required": "Sign in again with your authenticator to do this.",
  "error.account.forbidden": "This session may not change the password. Sign in again.",
  "account.title": "My account",
  "account.signedInAs": "Signed in as {name}.",
  "account.signOut": "Sign out",
  "account.skipToContent": "Skip to content",
  "account.sectionUnavailable": "This section is not available yet.",
  "account.loading": "Loading…",
  "account.redirecting": "Redirecting to sign-in…",
  "account.nav": "Account sections",
  "error.session.not_found": "That session is already over.",
  "sessions.heading": "Your sessions",
  "sessions.intro": "Where you are signed in. End a session you do not recognize; to leave this one, sign out.",
  "sessions.loading": "Loading…",
  "sessions.current": "This session",
  "sessions.signedInAt": "Signed in",
  "sessions.lastSeen": "Last active",
  "sessions.endsAtLatest": "Ends at the latest",
  "sessions.end": "End this session",
  "sessions.endOthers": "Sign out of all other sessions",
  "sessions.ended": "The session was ended.",
  "sessions.endedOthers": "Your other sessions were ended.",
  "error.mfa.code_invalid": "The code is incorrect or has expired.",
  "error.mfa.already_enrolled": "An authenticator is already set up. Remove it first.",
  "error.mfa.not_enrolled": "No authenticator is set up.",
  "mfa.heading": "Authenticator app",
  "mfa.intro": "A six-digit code from an authenticator app is asked for after your password.",
  "mfa.loading": "Loading…",
  "mfa.off": "No authenticator is set up.",
  "mfa.on": "An authenticator is set up.",
  "mfa.codesLeft": "Recovery codes left",
  "mfa.setUp": "Set up an authenticator",
  "mfa.key": "Key",
  "mfa.keyHelp": "Add this key to your authenticator app, then enter the six-digit code it shows. The key is shown only now.",
  "mfa.open": "Open in your authenticator app",
  "mfa.code": "Code",
  "mfa.activate": "Turn on",
  "mfa.codesHeading": "Your recovery codes",
  "mfa.codesHelp": "Each works once if you lose your authenticator. Save them now: they are not shown again.",
  "mfa.codesSaved": "I have saved them",
  "mfa.newCodes": "Make new recovery codes",
  "mfa.newCodesHelp": "The old codes stop working.",
  "mfa.remove": "Remove the authenticator",
  "mfa.removeHelp": "Enter a current code or an unused recovery code.",
  "mfa.removed": "The authenticator was removed.",
  "mfa.reauthenticate": "Sign in again with your authenticator",
  "password.heading": "Change password",
  "password.intro": "Choose a new password. Signing out of your other devices happens when you save.",
  "password.current": "Current password",
  "password.new": "New password",
  "password.confirm": "Repeat the new password",
  "password.mismatch": "The two new passwords are not the same.",
  "password.required": "Fill in all three fields.",
  "password.submit": "Change password",
  "password.saving": "Saving…",
  "password.done": "Your password was changed. Your other sessions and devices were signed out, and we sent you an email about it.",
  "password.reauthenticate": "Sign in again",
  "common.error.correlationId": "Error reference",
  "common.retry": "Retry",
  "common.cancel": "Cancel",
  "common.save": "Save",
  "common.delete": "Delete",
  "common.copy": "Copy",
  "common.copied": "Copied",
};

const catalogs: Record<string, Catalog> = { en };

export function getCatalog(locale: string): Catalog {
  return catalogs[locale] ?? catalogs["en"]!;
}

export function createTranslator(catalog: Catalog) {
  return (key: MessageKey): string => catalog[key] ?? key;
}

export type Translator = ReturnType<typeof createTranslator>;

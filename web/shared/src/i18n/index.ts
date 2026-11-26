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

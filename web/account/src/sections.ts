// FR-ACC-001: Account Portal sections at R1. Passkeys, phone OTP and push appear
// only when specs 100, 104 and 105 ship — do not add them before then.
export interface AccountSection {
  id: string;
  labelKey: string;
}

export const accountSections: readonly AccountSection[] = [
  { id: "profile", labelKey: "section.profile" },
  { id: "password", labelKey: "section.password" },
  { id: "mfa", labelKey: "section.mfa" },
  { id: "sessions", labelKey: "section.sessions" },
  { id: "devices", labelKey: "section.devices" },
  { id: "consents", labelKey: "section.consents" },
  { id: "login-history", labelKey: "section.loginHistory" },
  { id: "linked-accounts", labelKey: "section.linkedAccounts" },
  { id: "data-export", labelKey: "section.dataExport" },
  { id: "account-deletion", labelKey: "section.accountDeletion" },
];

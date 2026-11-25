// FR-ACC-001: sections list excludes future features (passkeys 100, phone OTP 104, push 105).
// Tag: FR=FR-ACC-001
import { describe, expect, it } from "vitest";
import { accountSections } from "../src/sections.js";

describe("accountSections [FR=FR-ACC-001]", () => {
  it("contains the ten R1 sections in order", () => {
    expect(accountSections.map((s) => s.id)).toEqual([
      "profile",
      "password",
      "mfa",
      "sessions",
      "devices",
      "consents",
      "login-history",
      "linked-accounts",
      "data-export",
      "account-deletion",
    ]);
  });

  it("does not offer passkeys, phone OTP or push (specs 100/104/105 not shipped)", () => {
    const ids = accountSections.map((s) => s.id).join(",");
    expect(ids).not.toContain("passkey");
    expect(ids).not.toContain("phone");
    expect(ids).not.toContain("push");
  });
});

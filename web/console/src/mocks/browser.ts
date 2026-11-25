// Dev-only MSW wiring: the backend/BFF is built in parallel; the console runs
// against contract-derived mocks until it lands (web/README.md). Not loaded in
// production builds.
import { setupWorker } from "msw/browser";
import { defaultHandlers, bffUserFixture } from "@synvro/shared/mocks";
import { http, HttpResponse } from "msw";

const organizationId = bffUserFixture.organization.id;

const devHandlers = [
  http.get("*/bff/api/platform/stats", () =>
    HttpResponse.json({ organizations: 3, activeOrganizations: 2, activeUsers: 148, MFAEnrolled: 61 }),
  ),
  http.get("*/bff/api/organizations", () =>
    HttpResponse.json({
      items: [
        {
          id: "01922a3f-0000-7000-8000-000000000001",
          slug: "acme",
          name: "Acme",
          status: "Active",
          primaryHostname: "acme.auth.localhost",
          issuer: "https://acme.auth.localhost",
          settingsVersion: 1,
          createdAt: "2026-11-21T00:00:00Z",
          updatedAt: "2026-11-21T00:00:00Z",
        },
        {
          id: "01922a3f-0000-7000-8000-000000000002",
          slug: "globex",
          name: "Globex",
          status: "Provisioning",
          primaryHostname: "globex.auth.localhost",
          issuer: "https://globex.auth.localhost",
          settingsVersion: 1,
          createdAt: "2026-11-21T00:00:00Z",
          updatedAt: "2026-11-21T00:00:00Z",
        },
      ],
      nextCursor: null,
    }),
  ),
  http.get(`*/bff/api/organizations/${organizationId}/users`, () =>
    HttpResponse.json({
      items: [
        {
          id: "01922a3f-0000-7000-8000-000000000010",
          username: "jdoe",
          status: "Active",
          email: "jane@acme.example",
          displayName: "Jane Doe",
          emailVerified: true,
          createdAt: "2026-11-21T00:00:00Z",
          updatedAt: "2026-11-21T00:00:00Z",
        },
        {
          id: "01922a3f-0000-7000-8000-000000000011",
          username: "jsmith",
          status: "Locked",
          email: "john@acme.example",
          displayName: "John Smith",
          emailVerified: false,
          createdAt: "2026-11-21T00:00:00Z",
          updatedAt: "2026-11-21T00:00:00Z",
        },
      ],
      nextCursor: null,
    }),
  ),
];

export const worker = setupWorker(...devHandlers, ...defaultHandlers);

export async function startWorker(): Promise<void> {
  // The app is served under /console/ (Vite base); the worker script lives there too.
  await worker.start({
    onUnhandledFrame: "bypass",
    serviceWorker: { url: `${import.meta.env.BASE_URL}mockServiceWorker.js` },
  });
}

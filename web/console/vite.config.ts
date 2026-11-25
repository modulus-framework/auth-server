import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

export default defineConfig({
  // Served at /console/ on the Platform Organization host (spec 017).
  base: "/console/",
  plugins: [react(), tailwindcss()],
  server: {
    // HTTPS locally via mkcert certs (see web/README.md); set VITE_DEV_CERT keys
    // in the environment rather than committing a cert. HTTP only for smoke tests.
    ...(process.env.VITE_DEV_CERT_KEY && process.env.VITE_DEV_CERT_CERT
      ? {
          https: { key: process.env.VITE_DEV_CERT_KEY, cert: process.env.VITE_DEV_CERT_CERT },
        }
      : {}),
    host: "auth.localhost",
    port: 5173,
  },
});

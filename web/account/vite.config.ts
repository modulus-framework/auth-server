import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

export default defineConfig({
  // Served at /account/ on each organization host (spec 018).
  base: "/account/",
  plugins: [react(), tailwindcss()],
  server: {
    // HTTPS locally via mkcert certs (see web/README.md).
    ...(process.env.VITE_DEV_CERT_KEY && process.env.VITE_DEV_CERT_CERT
      ? {
          https: { key: process.env.VITE_DEV_CERT_KEY, cert: process.env.VITE_DEV_CERT_CERT },
        }
      : {}),
    host: "acme.auth.localhost",
    port: 5174,
  },
});

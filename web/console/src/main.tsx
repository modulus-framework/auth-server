import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./app/App.js";
import "./index.css";

// Radix locks scrolling with a <style> element. Its helper (get-nonce) reads this well-known global.
const nonce = document.querySelector<HTMLMetaElement>('meta[name="csp-nonce"]')?.content;
if (nonce !== undefined && nonce !== "__CSP_NONCE__") {
  (globalThis as { __webpack_nonce__?: string }).__webpack_nonce__ = nonce;
}

async function bootstrap(): Promise<void> {
  if (import.meta.env.DEV) {
    const { startWorker } = await import("./mocks/browser.js");
    await startWorker();
  }
  createRoot(document.getElementById("root")!).render(
    <StrictMode>
      <App />
    </StrictMode>,
  );
}

void bootstrap();

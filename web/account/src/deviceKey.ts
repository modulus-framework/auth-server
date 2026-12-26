// Which of the person's devices this browser is, and the signature it gives to approve another one (FR-SES-009). The message is the server's own, built here from
// the challenge and the chosen device, so that a signature can only ever approve the device the person confirmed.
import { readDeviceKeys, type StoredDeviceKey } from "./deviceStore.js";

const base64Url = (buffer: ArrayBuffer): string =>
  btoa(String.fromCharCode(...new Uint8Array(buffer)))
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=+$/, "");

/** The JWK thumbprint of RFC 7638, as the server computes `keyThumbprint`. */
export async function thumbprint(publicKey: CryptoKey): Promise<string> {
  const { x, y } = await crypto.subtle.exportKey("jwk", publicKey);
  return base64Url(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(`{"crv":"P-256","kty":"EC","x":"${x}","y":"${y}"}`)));
}

export interface ThisDevice {
  deviceId: string;
  key: StoredDeviceKey;
}

/** Null when this browser holds no key of a listed device, or cannot keep keys at all. */
export async function findThisDevice(devices: readonly { id: string; keyThumbprint: string; state: string }[]): Promise<ThisDevice | null> {
  try {
    for (const key of await readDeviceKeys()) {
      const own = await thumbprint(key.pair.publicKey);
      const match = devices.find((d) => d.keyThumbprint === own);
      if (match !== undefined) return { deviceId: match.id, key };
    }
  } catch {
    return null;
  }
  return null;
}

export async function signApproval(key: StoredDeviceKey, challenge: { challengeId: string; nonce: string }, targetDeviceId: string): Promise<string> {
  // The issuer exactly as the server names itself, which is not always the page's origin.
  const discovery = (await (await fetch("/.well-known/openid-configuration")).json()) as { issuer: string };
  const message = `synvro-device-proof-v1\napprove\n${discovery.issuer}\n${key.userId}\n${challenge.challengeId}\n${challenge.nonce}\n${targetDeviceId}`;
  return base64Url(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.pair.privateKey, new TextEncoder().encode(message)));
}

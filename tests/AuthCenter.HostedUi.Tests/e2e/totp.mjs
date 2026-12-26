import { createHmac } from "node:crypto";

const PERIOD = 30_000;
// Between giving a code and the server checking it there is a browser, which a busy machine slows down.
const MARGIN = 10_000;
const usedSteps = new Map();

/**
 * A TOTP code (RFC 6238, SHA-1, 6 digits) of an authenticator app. AuthCenter accepts the codes of the
 * current, the next and the previous time step, and each one once. The previous one expires as soon as
 * the period ends: when it is the only one left and little time remains, this waits for the next period.
 */
export async function totp(secret) {
  const key = base32(secret.replace(/\s+/g, ""));
  const used = usedSteps.get(secret) ?? new Set();
  usedSteps.set(secret, used);
  for (;;) {
    const now = Date.now();
    const current = Math.floor(now / PERIOD);
    const remaining = PERIOD - now % PERIOD;
    const valid = remaining >= MARGIN ? [current, current + 1, current - 1] : [current, current + 1];
    const step = valid.find(candidate => !used.has(candidate));
    if (step !== undefined) {
      used.add(step);
      return codeOf(key, step);
    }
    await new Promise(resolve => setTimeout(resolve, remaining));
  }
}

function codeOf(key, step) {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const hmac = createHmac("sha1", key).update(counter).digest();
  const offset = hmac[hmac.length - 1] & 0x0f;
  return String((hmac.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}

function base32(value) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = "";
  for (const character of value.toUpperCase().replace(/=+$/, "")) {
    const index = alphabet.indexOf(character);
    if (index < 0) throw new Error(`Invalid base32 character ${character}.`);
    bits += index.toString(2).padStart(5, "0");
  }
  const bytes = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) bytes.push(parseInt(bits.slice(i, i + 8), 2));
  return Buffer.from(bytes);
}

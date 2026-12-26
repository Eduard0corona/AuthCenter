import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { test } from "node:test";
import { totp } from "./e2e/totp.mjs";

// The browser tests ask for several codes of the same authenticator app within seconds. The clock is
// controlled here, because what matters is where in the 30-second period each code is given.

const PERIOD = 30_000;
const START = 1_800_000_000_000; // The start of a period.

// The digits the test vectors of RFC 6238 use, and the base32 text an authenticator app receives.
const DIGITS = "12345678901234567890";
const BASE32 = Array.from(Buffer.from(DIGITS), byte => byte.toString(2).padStart(8, "0")).join("")
  .replace(/.{5}/g, bits => "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"[parseInt(bits, 2)]);
function codeOf(step) {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(step));
  const hmac = createHmac("sha1", DIGITS).update(counter).digest();
  return String((hmac.readUInt32BE(hmac[19] & 0x0f) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}
const stepAt = (time, code) => [-1, 0, 1].map(offset => Math.floor(time / PERIOD) + offset).find(step => codeOf(step) === code);

/** Each test needs its own secret, whose used codes are remembered: spaces are ignored. */
const secretFor = index => BASE32.replace(/(.{4})/, `$1${" ".repeat(index)}`);

/** Waits for a code while the controlled clock advances, and says when it was given. */
async function codeWhile(t, secret) {
  let code;
  const pending = totp(secret).then(value => { code = value; });
  for (let waited = 0; code === undefined && waited <= PERIOD; waited += 100) {
    await new Promise(resolve => setImmediate(resolve));
    if (code === undefined) t.mock.timers.tick(100);
  }
  await pending;
  return { code, time: Date.now() };
}

test("a code is the one the standard gives", async t => {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: 59_000 });
  assert.equal((await codeWhile(t, secretFor(1))).code, "287082");
});

test("no code is repeated or expires within the next five seconds, wherever the period is", async t => {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: START });
  let index = 2;
  for (const offset of [0, 10_000, 24_000, 26_000, 29_000, 29_956, 29_999]) {
    t.mock.timers.setTime(START + index * 10 * PERIOD + offset);
    const secret = secretFor(index++);
    const steps = [];
    for (let count = 0; count < 5; count++) {
      const { code, time } = await codeWhile(t, secret);
      const step = stepAt(time, code);
      assert.notEqual(step, undefined, `code ${count + 1} at ${offset} ms is valid when it is given`);
      assert.equal(stepAt(time + 5_000, code), step, `code ${count + 1} at ${offset} ms is still valid five seconds later`);
      steps.push(step);
    }
    assert.equal(new Set(steps).size, steps.length, `the codes at ${offset} ms are different`);
  }
});

test("the first three codes do not wait when the period has time left", async t => {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: START + 5_000 });
  for (let count = 0; count < 3; count++) assert.equal((await codeWhile(t, secretFor(20))).time, START + 5_000);
});

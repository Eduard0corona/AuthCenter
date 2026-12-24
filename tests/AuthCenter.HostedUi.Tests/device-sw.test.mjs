import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";

const source = await readFile(new URL("../../src/AuthCenter.Api/wwwroot/device-sw.js", import.meta.url), "utf8");
const origin = "https://identity.example.test";

// The worker with the few browser objects it uses; windows are the pages it controls or could.
function worker(windows = []) {
  const listeners = {};
  const shown = [];
  const opened = [];
  const self = {
    location: new URL(`${origin}/device-sw.js`),
    addEventListener: (type, listener) => { listeners[type] = listener; },
    skipWaiting: async () => {},
    registration: { showNotification: async (title, options) => { shown.push({ title, options }); } },
    clients: {
      claim: async () => {},
      matchAll: async () => windows,
      openWindow: async url => { opened.push(url); }
    }
  };
  runInNewContext(source, { self, URL });
  return {
    shown,
    opened,
    async dispatch(type, event) {
      let work = Promise.resolve();
      listeners[type]({ ...event, waitUntil: promise => { work = promise; } });
      await work;
    }
  };
}

const page = path => {
  const window = { url: `${origin}${path}`, focused: 0, messages: [], focus: async () => { window.focused++; }, postMessage: message => window.messages.push(message) };
  return window;
};
const payload = text => ({ data: { json: () => JSON.parse(text) } });

test("a push shows one notification that names the application", async () => {
  const phone = worker();
  await phone.dispatch("push", payload('{"application":"Nómina"}'));
  assert.equal(phone.shown.length, 1);
  assert.equal(phone.shown[0].title, "¿Estás iniciando sesión?");
  assert.equal(phone.shown[0].options.tag, "sign-in");
  assert.match(phone.shown[0].options.body, /Nómina/);
});

// A push that shows nothing makes the browser withdraw the permission.
test("an empty or malformed payload still shows the notification", async () => {
  for (const event of [{ data: null }, payload("not json"), payload("null"), payload('{"application":5}')]) {
    const phone = worker();
    await phone.dispatch("push", event);
    assert.equal(phone.shown.length, 1);
    assert.equal(phone.shown[0].title, "¿Estás iniciando sesión?");
    assert.ok(phone.shown[0].options.body);
  }
});

test("a push refreshes the page that is already open", async () => {
  const open = page("/device");
  await worker([open]).dispatch("push", payload("{}"));
  assert.equal(open.messages.length, 1);
});

test("a click focuses the open page", async () => {
  const other = page("/portal");
  const open = page("/device");
  const phone = worker([other, open]);
  let closed = false;
  await phone.dispatch("notificationclick", { notification: { close: () => { closed = true; } } });
  assert.ok(closed);
  assert.equal(open.focused, 1);
  assert.equal(other.focused, 0);
  assert.deepEqual(phone.opened, []);
});

test("a click opens the page when none is, never an address from the payload", async () => {
  const phone = worker([page("/portal")]);
  await phone.dispatch("push", payload('{"application":"Nómina","url":"https://evil.example/"}'));
  await phone.dispatch("notificationclick", { notification: { ...phone.shown[0].options, close() {} } });
  assert.deepEqual(phone.opened, ["/device"]);
});

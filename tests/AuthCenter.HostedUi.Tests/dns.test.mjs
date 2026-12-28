import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createSocket } from "node:dgram";
import { Resolver } from "node:dns/promises";
import { once } from "node:events";
import { createServer } from "node:net";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";

// The DNS of the browser tests, asked by a real client.

let dns;
let port;
let records;
const resolver = new Resolver({ timeout: 2_000, tries: 1 });

before(async () => {
  const free = createServer().listen(0, "127.0.0.1");
  await once(free, "listening");
  ({ port } = free.address());
  await new Promise(resolve => free.close(resolve));
  records = `http://127.0.0.1:${port}/records`;
  dns = spawn(process.execPath, [fileURLToPath(new URL("dns.mjs", import.meta.url)), String(port)], { stdio: ["pipe", "inherit", "inherit"] });
  while (!(await fetch(records).catch(() => null))?.ok) {
    assert.equal(dns.exitCode, null, "it ended before it started to listen");
    await new Promise(resolve => setTimeout(resolve, 50));
  }
  resolver.setServers([`127.0.0.1:${port}`]);
});

after(() => dns?.kill());

const change = async (method, name, value) => assert.equal((await fetch(records, { method, body: JSON.stringify({ name, value }) })).status, 204);
const publish = (name, value) => change("PUT", name, value);
const txt = async name => (await resolver.resolveTxt(name)).map(pieces => pieces.join(""));

test("answers what was published, whatever the case of the name", async () => {
  await publish("_authcenter.acme.test", "one value");
  await publish("_authcenter.acme.test", "another value");
  await publish("_authcenter.acme.test", "one value");

  assert.deepEqual(await txt("_authcenter.acme.test"), ["one value", "another value"]);
  assert.deepEqual(await txt("_AuthCenter.ACME.test"), ["one value", "another value"]);
});

test("a name that was not published, or no longer is, does not exist", async () => {
  await assert.rejects(txt("_authcenter.nobody.test"), { code: "ENOTFOUND" });
  await publish("_authcenter.former.test", "one value");
  await publish("_authcenter.former.test", "another value");

  await change("DELETE", "_authcenter.former.test", "one value");
  assert.deepEqual(await txt("_authcenter.former.test"), ["another value"]);
  await change("DELETE", "_authcenter.former.test", "another value");
  await assert.rejects(txt("_authcenter.former.test"), { code: "ENOTFOUND" });
});

test("a published name has only TXT records", async () => {
  await publish("_authcenter.text.test", "one value");

  await assert.rejects(resolver.resolve4("_authcenter.text.test"), { code: "ENODATA" });
});

test("the longest name and a value of several pieces fit", async () => {
  const name = ["_authcenter", ...Array(3).fill("a".repeat(60)), "b".repeat(48), "test"].join(".");
  const value = "word ".repeat(80);
  await publish(name, value);

  assert.deepEqual(await txt(name), [value]);
});

test("goes on after what is not a question", async () => {
  const socket = createSocket("udp4");
  for (const packet of ["", "short", "\0\0\0\0\0\x01\0\0\0\0\0\0\x3f"]) await new Promise(resolve => socket.send(Buffer.from(packet, "latin1"), port, "127.0.0.1", resolve));
  socket.close();

  await publish("_authcenter.still.test", "one value");
  assert.deepEqual(await txt("_authcenter.still.test"), ["one value"]);
});

test("ends when whoever started it does", async () => {
  dns.stdin.end();

  assert.deepEqual(await once(dns, "exit"), [0, null]);
});

import { createSocket } from "node:dgram";
import { once } from "node:events";
import { createServer } from "node:http";
import { text } from "node:stream/consumers";

// The DNS of the browser tests: `node dns.mjs <port>`. It answers the TXT records that the tests
// publish at http://127.0.0.1:<port>/records, by UDP on the same port, and says that no other name
// exists. PUT publishes { name, value }, DELETE takes it back and GET says that it is listening.

const TXT = 16;
const NAME_ERROR = 3;
const port = Number(process.argv[2]);
/** The values of each name, in lower case. */
const published = new Map();

const server = createSocket("udp4");
server.on("message", (query, client) => {
  const answer = answerTo(query);
  if (answer) server.send(answer, client.port, client.address);
});
server.bind(port, "127.0.0.1");
await once(server, "listening");

createServer(async (request, response) => {
  if (request.url !== "/records") return response.writeHead(404).end();
  if (request.method === "GET") return response.writeHead(200).end();
  const { name, value } = JSON.parse(await text(request));
  const key = name.toLowerCase();
  const values = published.get(key) ?? new Set();
  if (request.method === "PUT") values.add(value);
  else values.delete(value);
  if (values.size) published.set(key, values);
  else published.delete(key);
  response.writeHead(204).end();
}).listen(port, "127.0.0.1");

// Whoever started it holds the other end: it does not outlive them, however they end.
process.stdin.resume().on("end", () => process.exit());

/** The message with the records of what was asked (RFC 1035); null if it is not a question. */
function answerTo(query) {
  const labels = [];
  let end = 12;
  while (query[end]) {
    labels.push(query.toString("latin1", end + 1, end + 1 + query[end]));
    end += query[end] + 1;
  }
  // After the name come its end, the type and the class.
  const question = query.subarray(12, end + 5);
  if (query.length < end + 5) return null;

  const values = published.get(labels.join(".").toLowerCase());
  const records = question.readUInt16BE(question.length - 4) === TXT ? [...values ?? []] : [];
  const header = Buffer.alloc(12);
  query.copy(header, 0, 0, 2);
  // An answer with authority to one question, with recursion as it was asked for and available.
  header.writeUInt16BE(0x8480 | (query.readUInt16BE(2) & 0x0100) | (values ? 0 : NAME_ERROR), 2);
  header.writeUInt16BE(1, 4);
  header.writeUInt16BE(records.length, 6);
  return Buffer.concat([header, question, ...records.map(record)]);
}

function record(value) {
  // In pieces of up to 255 bytes, each after its length.
  const bytes = Buffer.from(value);
  const pieces = [];
  for (let start = 0; start < bytes.length; start += 255) {
    const piece = bytes.subarray(start, start + 255);
    pieces.push(Buffer.from([piece.length]), piece);
  }
  const data = Buffer.concat(pieces);
  const head = Buffer.alloc(12);
  // The name of the question, which starts at byte 12; the type, the class, no time to keep it and the length.
  head.writeUInt16BE(0xc00c, 0);
  head.writeUInt16BE(TXT, 2);
  head.writeUInt16BE(1, 4);
  head.writeUInt16BE(data.length, 10);
  return Buffer.concat([head, data]);
}

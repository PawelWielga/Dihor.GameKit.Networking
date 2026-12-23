import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import {
  LocalStorageIdentityStore,
  MemoryIdentityStore,
  ConnectionRejectedError,
  ConnectionReplacedError,
  PartyGameClient,
  createMessage,
  messageTypes,
  parseConnectionDescriptorJson,
  parseConnectionDescriptorUri,
  parseMessage,
  serializeConnectionDescriptorJson,
  serializeConnectionDescriptorUri,
  serializeMessage,
  type ApplicationMessagePayload,
  type ConnectRequestPayload,
  type ResumeRequestPayload,
  type WebSocketLike,
} from "../src/index.js";

const fixturesDir = resolve(process.cwd(), "../../protocol/fixtures");
const fixture = (name: string): string => readFileSync(resolve(fixturesDir, name), "utf8").trim();

const canonicalMessages: Record<string, string> = {
  "v2-connect-request.json": messageTypes.connectRequest,
  "v2-resume-request.json": messageTypes.resumeRequest,
  "v2-heartbeat.json": messageTypes.heartbeat,
  "v2-application-message.json": messageTypes.applicationMessage,
};

test("TypeScript protocol consumes the canonical neutral v2 fixtures", () => {
  for (const [name, type] of Object.entries(canonicalMessages)) {
    const message = parseMessage(fixture(name), type);
    assert.equal(message.protocolVersion, 2, name);
    assert.equal(message.type, type, name);
    assert.ok(message.messageId.length > 0, name);
  }
});

test("connection descriptor JSON and URI stay canonical across languages", () => {
  const canonical = fixture("v2-connection-descriptor.json");
  const descriptor = parseConnectionDescriptorJson(canonical);
  assert.equal(serializeConnectionDescriptorJson(descriptor), canonical);

  const uri = serializeConnectionDescriptorUri(descriptor);
  assert.equal(
    uri,
    "partygamekit://connect?protocolVersion=2&transport=lan-websocket&endpoint=ws%3A%2F%2F192.168.1.10%3A45678%2Fpartygamekit&channelId=channel-a",
  );
  assert.deepEqual(parseConnectionDescriptorUri(uri), descriptor);
});

test("default local storage identity keys remain compatible across package rename", () => {
  const values = new Map<string, string>([
    ["partygamekit.client.peerId", "legacy-peer"],
    [
      "partygamekit.client.resume.lan-websocket%3Achannel%3Alegacy",
      JSON.stringify({
        scope: "lan-websocket:channel:legacy",
        peerId: "legacy-peer",
        resumeToken: "legacy-resume-token",
      }),
    ],
  ]);
  const storage = {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => { values.set(key, value); },
    removeItem: (key: string) => { values.delete(key); },
  };

  const identity = new LocalStorageIdentityStore(storage);

  assert.equal(identity.getPeerId(), "legacy-peer");
  assert.deepEqual(identity.getResumeCredential("lan-websocket:channel:legacy"), {
    scope: "lan-websocket:channel:legacy",
    peerId: "legacy-peer",
    resumeToken: "legacy-resume-token",
  });

  identity.setPeerId("next-peer");
  assert.equal(values.get("partygamekit.client.peerId"), "next-peer");
  assert.equal(values.has("dihor-gamekit-networking.client.peerId"), false);
});

test("generic peer connects, exchanges application messages and resumes without product roles", async (t) => {
  const sockets: FakeWebSocket[] = [];
  const identityStore = new MemoryIdentityStore();
  const ids = ["connect-1", "app-1", "resume-1", "app-2", "disconnect-1"];
  const client = new PartyGameClient({
    peerId: "peer-a",
    identityStore,
    autoReconnect: false,
    heartbeatIntervalMs: 60_000,
    messageIdFactory: () => ids.shift() ?? "fallback-id",
    webSocketFactory: (url) => {
      const socket = new FakeWebSocket(url);
      sockets.push(socket);
      return socket;
    },
  });
  t.after(() => client.disconnect("test-cleanup"));

  const descriptor = parseConnectionDescriptorJson(fixture("v2-connection-descriptor.json"));
  const connectPromise = client.connect(descriptor);
  sockets[0].open();

  const connect = parseMessage<ConnectRequestPayload>(sockets[0].sent[0], messageTypes.connectRequest);
  assert.equal(connect.payload.peerId, "peer-a");
  assert.equal("role" in (connect.payload as object), false);
  assert.equal("playerId" in (connect.payload as object), false);

  sockets[0].receive(serializeMessage(createMessage(
    messageTypes.connectAccepted,
    "accepted-1",
    { connectionId: "connection-1", peerId: "peer-a", resumeToken: "resume-001" },
    connect.messageId,
  )));
  const connected = await connectPromise;
  assert.equal(connected.connectionId, "connection-1");
  assert.equal(connected.peerId, "peer-a");
  assert.equal(client.stablePeerId, "peer-a");

  client.send("sample.echo", { value: 42 });
  const outgoing = parseMessage<ApplicationMessagePayload<{ value: number }>>(
    sockets[0].sent[1],
    messageTypes.applicationMessage,
  );
  assert.equal(outgoing.payload.applicationType, "sample.echo");
  assert.deepEqual(outgoing.payload.data, { value: 42 });

  const incomingPromise = new Promise<ApplicationMessagePayload>((resolveMessage) => {
    const unsubscribe = client.on("applicationMessage", (message) => {
      unsubscribe();
      resolveMessage(message);
    });
  });
  sockets[0].receive(serializeMessage(createMessage(
    messageTypes.applicationMessage,
    "server-app-1",
    { applicationType: "sample.reply", data: { ok: true } },
  )));
  const incoming = await incomingPromise;
  assert.equal(incoming.applicationType, "sample.reply");
  assert.deepEqual(incoming.data, { ok: true });

  sockets[0].remoteClose(1006, "network-lost");
  const resumePromise = client.reconnect();
  sockets[1].open();
  const resume = parseMessage<ResumeRequestPayload>(sockets[1].sent[0], messageTypes.resumeRequest);
  assert.equal(resume.payload.peerId, "peer-a");
  assert.equal(resume.payload.resumeToken, "resume-001");

  sockets[1].receive(serializeMessage(createMessage(
    messageTypes.resumeAccepted,
    "resumed-1",
    { connectionId: "connection-2", peerId: "peer-a", resumeToken: "resume-002" },
    resume.messageId,
  )));
  const resumed = await resumePromise;
  assert.equal(resumed.connectionId, "connection-2");
  assert.equal(resumed.peerId, "peer-a");
  assert.equal(resumed.resumeToken, "resume-002");

  client.disconnect("test-complete");
});

test("anonymous connection does not acquire player or role semantics", async (t) => {
  const socket = new FakeWebSocket("ws://unused");
  const client = new PartyGameClient({
    peerId: null,
    autoReconnect: false,
    heartbeatIntervalMs: 60_000,
    messageIdFactory: () => "connect-anonymous",
    webSocketFactory: () => socket,
  });
  t.after(() => client.disconnect("test-cleanup"));

  const descriptor = parseConnectionDescriptorJson(fixture("v2-connection-descriptor.json"));
  const promise = client.connect(descriptor);
  socket.open();
  const request = parseMessage<ConnectRequestPayload>(socket.sent[0], messageTypes.connectRequest);
  assert.deepEqual(request.payload, {});

  socket.receive(serializeMessage(createMessage(
    messageTypes.connectAccepted,
    "accepted-anonymous",
    { connectionId: "connection-anonymous" },
    request.messageId,
  )));
  const connection = await promise;
  assert.equal(connection.connectionId, "connection-anonymous");
  assert.equal(connection.peerId, undefined);
  assert.equal(client.stablePeerId, null);
  client.disconnect();
});

const descriptorFixture = () => parseConnectionDescriptorJson(fixture("v2-connection-descriptor.json"));
const credentialScope = "lan-websocket:channel:channel-a";
const tick = (ms = 0): Promise<void> => new Promise((done) => { setTimeout(done, ms); });

function createHarness(identityStore: MemoryIdentityStore, reconnectDelayMs = 0) {
  const sockets: FakeWebSocket[] = [];
  const errors: Error[] = [];
  const client = new PartyGameClient({
    peerId: "peer-a",
    identityStore,
    reconnectDelayMs,
    heartbeatIntervalMs: 60_000,
    webSocketFactory: (url) => {
      const socket = new FakeWebSocket(url);
      sockets.push(socket);
      return socket;
    },
  });
  client.on("error", (error) => errors.push(error));
  return { client, sockets, errors };
}

function accept(socket: FakeWebSocket, resumeToken: string, type: string = messageTypes.resumeAccepted): void {
  socket.receive(serializeMessage(createMessage(type, `accepted-${resumeToken}`, {
    connectionId: `connection-${resumeToken}`,
    peerId: "peer-a",
    resumeToken,
  })));
}

function rejectResume(socket: FakeWebSocket, code: string): void {
  socket.receive(serializeMessage(createMessage(messageTypes.resumeRejected, "rejected", { peerId: "peer-a", code })));
}

function storeWithToken(resumeToken: string): MemoryIdentityStore {
  const store = new MemoryIdentityStore();
  store.setResumeCredential({ scope: credentialScope, peerId: "peer-a", resumeToken });
  return store;
}

test("peer-already-connected keeps the resume credential and closes with a browser-allowed code", async (t) => {
  const store = storeWithToken("token-1");
  const { client, sockets, errors } = createHarness(store);
  t.after(() => client.disconnect());

  const rejected = client.connect(descriptorFixture());
  sockets[0].open();
  rejectResume(sockets[0], "peer-already-connected");
  await assert.rejects(() => rejected, /peer-already-connected/);
  await tick();

  assert.deepEqual(errors.map((error) => error.name), ["ConnectionRejectedError"]);
  assert.ok(errors[0] instanceof ConnectionRejectedError);
  assert.equal(client.state, "closed");
  assert.equal(sockets[0].readyState, 3);
  assert.equal(store.getResumeCredential(credentialScope)?.resumeToken, "token-1");

  const retried = client.connect(descriptorFixture());
  sockets[1].open();
  const resume = parseMessage<ResumeRequestPayload>(sockets[1].sent[0], messageTypes.resumeRequest);
  assert.equal(resume.payload.resumeToken, "token-1");
  accept(sockets[1], "token-2");
  assert.equal((await retried).resumeToken, "token-2");
});

test("invalid credential is cleared unless another client already rotated it", async (t) => {
  const store = storeWithToken("token-1");
  const { client, sockets } = createHarness(store);
  t.after(() => client.disconnect());

  const first = client.connect(descriptorFixture());
  sockets[0].open();
  store.setResumeCredential({ scope: credentialScope, peerId: "peer-a", resumeToken: "token-2" });
  rejectResume(sockets[0], "invalid-resume-credential");
  await assert.rejects(() => first, /invalid-resume-credential/);
  assert.equal(store.getResumeCredential(credentialScope)?.resumeToken, "token-2");

  const second = client.connect(descriptorFixture());
  sockets[1].open();
  rejectResume(sockets[1], "invalid-resume-credential");
  await assert.rejects(() => second, /invalid-resume-credential/);
  assert.equal(store.getResumeCredential(credentialScope), null);
});

for (const [name, code, reason] of [
  ["the host reports the replacement", 1000, "replaced"],
  ["the close frame was lost", 1006, ""],
] as const) {
  test(`two clients sharing one identity do not steal the connection in a loop when ${name}`, async (t) => {
    const store = new MemoryIdentityStore();
    const first = createHarness(store);
    const second = createHarness(store);
    t.after(() => { first.client.disconnect(); second.client.disconnect(); });

    const firstConnected = first.client.connect(descriptorFixture());
    first.sockets[0].open();
    accept(first.sockets[0], "token-1", messageTypes.connectAccepted);
    await firstConnected;
    const secondConnected = second.client.connect(descriptorFixture());
    second.sockets[0].open();
    accept(second.sockets[0], "token-2");
    await secondConnected;

    first.sockets[0].remoteClose(code, reason);
    await tick(20);

    assert.equal(first.sockets.length, 1);
    assert.equal(first.client.state, "closed");
    assert.ok(first.errors.some((error) => error instanceof ConnectionReplacedError));
    assert.equal(second.client.state, "connected");
    assert.equal(store.getResumeCredential(credentialScope)?.resumeToken, "token-2");
  });
}

test("ordinary connection loss still resumes automatically", async (t) => {
  const { client, sockets } = createHarness(new MemoryIdentityStore());
  t.after(() => client.disconnect());
  const connected = client.connect(descriptorFixture());
  sockets[0].open();
  accept(sockets[0], "token-1", messageTypes.connectAccepted);
  await connected;

  sockets[0].remoteClose(1006, "");
  await tick(20);

  assert.equal(sockets.length, 2);
  sockets[1].open();
  parseMessage(sockets[1].sent[0], messageTypes.resumeRequest);
  accept(sockets[1], "token-2");
  await tick();
  assert.equal(client.state, "connected");
});

test("late close of an abandoned socket does not affect its replacement", async (t) => {
  const { client, sockets } = createHarness(new MemoryIdentityStore());
  t.after(() => client.disconnect());
  const connected = client.connect(descriptorFixture());
  sockets[0].open();
  accept(sockets[0], "token-1", messageTypes.connectAccepted);
  await connected;

  // Browsers report onclose asynchronously, long after close() on a dead network.
  sockets[0].deferClose = true;
  client.disconnect();
  const resumed = client.connect(descriptorFixture());
  sockets[1].open();
  accept(sockets[1], "token-2");
  await resumed;
  sockets[0].remoteClose(1006, "");

  assert.equal(client.state, "connected");
  assert.equal(client.activeConnection?.resumeToken, "token-2");
});

test("disconnect during the handshake rejects the pending connect", async () => {
  const { client, sockets } = createHarness(new MemoryIdentityStore());
  const pending = client.connect(descriptorFixture());
  sockets[0].deferClose = true;
  client.disconnect();
  await assert.rejects(() => pending, /closed before connection completed/);
});

class FakeWebSocket implements WebSocketLike {
  public readyState = 0;
  public binaryType: BinaryType = "blob";
  public onopen: ((event: Event) => void) | null = null;
  public onmessage: ((event: MessageEvent) => void) | null = null;
  public onclose: ((event: CloseEvent) => void) | null = null;
  public onerror: ((event: Event) => void) | null = null;
  public readonly sent: string[] = [];
  public deferClose = false;

  public constructor(public readonly url: string) {}

  public send(data: string | ArrayBufferLike | Blob | ArrayBufferView): void {
    assert.equal(this.readyState, 1, "socket must be open before send");
    assert.equal(typeof data, "string", "protocol tests send JSON text frames");
    this.sent.push(data as string);
  }

  public close(code = 1000, reason = ""): void {
    // Same rule as the browser WebSocket API.
    if (code !== 1000 && (code < 3000 || code > 4999)) {
      throw new DOMException(`The close code ${code} is not allowed`, "InvalidAccessError");
    }
    this.readyState = this.deferClose ? 2 : 3;
    if (this.deferClose) return;
    this.onclose?.({ code, reason } as CloseEvent);
  }

  public open(): void {
    this.readyState = 1;
    this.onopen?.(new Event("open"));
  }

  public receive(data: string): void {
    assert.equal(this.readyState, 1);
    this.onmessage?.({ data } as MessageEvent);
  }

  public remoteClose(code: number, reason: string): void {
    this.readyState = 3;
    this.onclose?.({ code, reason } as CloseEvent);
  }
}

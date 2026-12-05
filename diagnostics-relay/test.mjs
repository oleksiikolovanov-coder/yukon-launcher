import assert from "node:assert/strict";
import worker from "./src/index.js";

const calls = [];
globalThis.fetch = async (url, options) => {
  calls.push({ url, options });
  return new Response(JSON.stringify({ ok: true }), { status: 200 });
};

const env = {
  INGEST_KEY: "test-key-with-enough-entropy",
  TELEGRAM_BOT_TOKEN: "test-token",
  TELEGRAM_CHAT_ID: "-100123",
  LAUNCHER_THREAD_ID: "22",
  CLIENT_THREAD_ID: "33",
};

async function send(source, eventType, title) {
  const request = new Request("https://relay.test/report", {
    method: "POST",
    headers: { "content-type": "application/json", "X-Yukon-Key": env.INGEST_KEY },
    body: JSON.stringify({
      source, eventType, title, details: "debug", reportId: "abc", installationId: "install",
      occurredAtUtc: "2026-12-05T12:00:00Z", launcherVersion: "1.0.8",
    }),
  });
  const response = await worker.fetch(request, env);
  assert.equal(response.status, 200);
  return JSON.parse(calls.at(-1).options.body);
}

const launcher = await send("launcher", "launcher_crash", "ignored");
assert.equal(launcher.message_thread_id, 22);
assert.match(launcher.text, /^Лаунчер крашнувся:\n\ndebug/);

const client = await send("client", "client_hang", "ignored");
assert.equal(client.message_thread_id, 33);
assert.match(client.text, /^Клієнт завис:\n\ndebug/);

const unauthorized = await worker.fetch(new Request("https://relay.test/report", { method: "POST", body: "{}" }), env);
assert.equal(unauthorized.status, 401);

console.log("relay routing and plain-text formatting: OK");

const buckets = new Map();

export default {
  async fetch(request, env) {
    if (request.method !== "POST") return new Response("Not found", { status: 404 });
    if (!constantTimeEqual(request.headers.get("X-Yukon-Key") || "", env.INGEST_KEY || ""))
      return new Response("Unauthorized", { status: 401 });

    const ip = request.headers.get("CF-Connecting-IP") || "unknown";
    if (!takeRateLimit(ip)) return new Response("Too many requests", { status: 429 });
    const size = Number(request.headers.get("content-length") || 0);
    if (size > 3_500_000) return new Response("Payload too large", { status: 413 });

    let report;
    try { report = await request.json(); }
    catch { return new Response("Invalid JSON", { status: 400 }); }
    if (!report || !["launcher", "client"].includes(report.source))
      return new Response("Invalid source", { status: 400 });

    // Durable platform-side limits survive isolate restarts. installationId is anonymous and
    // stable per PC; the global bucket protects Telegram even if an attacker rotates fake IDs.
    if (env.INSTALL_RATE_LIMITER) {
      const installKey = clean(report.installationId, 64) || ip;
      const decision = await env.INSTALL_RATE_LIMITER.limit({ key: installKey });
      if (!decision.success) return new Response("Too many reports for this installation", { status: 429 });
    }
    if (env.GLOBAL_RATE_LIMITER) {
      const decision = await env.GLOBAL_RATE_LIMITER.limit({ key: "telegram" });
      if (!decision.success) return new Response("Global report limit reached", { status: 429 });
    }

    const chatId = env.TELEGRAM_CHAT_ID;
    const threadId = report.source === "launcher" ? env.LAUNCHER_THREAD_ID : env.CLIENT_THREAD_ID;
    if (!env.TELEGRAM_BOT_TOKEN || !chatId || !threadId)
      return new Response("Relay is not configured", { status: 503 });

    const text = formatReport(report);
    const sent = await telegram(env, "sendMessage", {
      chat_id: chatId,
      message_thread_id: Number(threadId),
      text,
      disable_web_page_preview: true,
    });
    if (!sent.ok) return new Response("Telegram send failed", { status: 502 });

    for (const file of Array.isArray(report.files) ? report.files.slice(0, 4) : []) {
      if (!file?.name || !file?.contentBase64) continue;
      const bytes = decodeBase64(file.contentBase64);
      if (!bytes || bytes.byteLength > 900_000) continue;
      const form = new FormData();
      form.set("chat_id", chatId);
      form.set("message_thread_id", String(threadId));
      form.set("caption", `${clean(report.title, 120)}\nReport: ${clean(report.reportId, 64)}`);
      form.set("document", new File([bytes], safeFileName(file.name), { type: "application/octet-stream" }));
      await telegramForm(env, "sendDocument", form);
    }
    return Response.json({ ok: true, reportId: report.reportId });
  },
};

function formatReport(r) {
  const heading = {
    launcher_update_failed: "Лаунчер не завантажив файл",
    client_manifest_failed: "Лаунчер не завантажив файл",
    client_manifest_invalid: "Лаунчер не завантажив файл",
    client_hash_mismatch: "Лаунчер не завантажив файл",
    client_file_download_failed: "Лаунчер не завантажив файл",
    client_update_unhandled: "Лаунчер не завантажив файл",
    client_executable_missing: "Лаунчер не завантажив файл",
    launcher_crash: "Лаунчер крашнувся",
    client_hang: "Клієнт завис",
    client_crash: "Краш клієнта",
  }[r.eventType] || clean(r.title, 200) || "Помилка YukonRP";

  const lines = [
    `${heading}:`,
    "",
    clean(r.details, 2800) || "debug",
    "",
    `Тип: ${clean(r.eventType, 80)}`,
    `Час UTC: ${clean(r.occurredAtUtc, 40)}`,
    `Report: ${clean(r.reportId, 64)}`,
    `Install: ${clean(r.installationId, 64)}`,
    `Launcher: ${clean(r.launcherVersion, 32)}`,
    `OS: ${clean(r.os, 160)}`,
    `x64 OS/process: ${Boolean(r.is64BitOs)}/${Boolean(r.is64BitProcess)}`,
    `CPU threads/RAM MB: ${Number(r.processorCount) || 0}/${Number(r.memoryMb) || 0}`,
  ];
  return lines.join("\n").slice(0, 4096);
}

async function telegram(env, method, payload) {
  return fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/${method}`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(payload),
  });
}

async function telegramForm(env, method, form) {
  return fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/${method}`, { method: "POST", body: form });
}

function clean(value, max) {
  return String(value ?? "").replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f]/g, "").slice(0, max);
}

function safeFileName(value) {
  return clean(value, 100).replace(/[\\/:*?"<>|]/g, "_") || "debug.txt";
}

function decodeBase64(value) {
  try {
    const raw = atob(value);
    const bytes = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  } catch { return null; }
}

function constantTimeEqual(a, b) {
  if (!a || !b || a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

function takeRateLimit(ip) {
  const now = Date.now();
  const state = buckets.get(ip) || { start: now, count: 0 };
  if (now - state.start > 60_000) { state.start = now; state.count = 0; }
  state.count++;
  buckets.set(ip, state);
  if (buckets.size > 5000) buckets.clear();
  return state.count <= 12;
}

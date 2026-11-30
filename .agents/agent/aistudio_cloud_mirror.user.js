// ==UserScript==
// @name         Cavernize AI Studio Cloud Mirror (E2E Zero-Token)
// @namespace    https://github.com/guumachadooo/Cavern
// @version      1.3.2
// @description  Zero-token E2E encrypted AI Studio chat & live Thinking recorder (collapse-immune) to Cloudflare DO + 1-click sanitized Spike S2 X-Ray
// @author       Cavernize Ecosystem
// @match        https://aistudio.google.com/*
// @run-at       document-start
// @grant        unsafeWindow
// @grant        GM_xmlhttpRequest
// @grant        GM_getValue
// @grant        GM_setValue
// @grant        GM_registerMenuCommand
// @connect      workers.dev
// ==/UserScript==

/* global globalThis, Buffer, CompressionStream, DecompressionStream, module, unsafeWindow, GM_xmlhttpRequest, GM_getValue, GM_setValue, GM_registerMenuCommand */

(function () {
  "use strict";

  const SCRIPT_VERSION = "1.3.2";
  const DEFAULT_RELAY_URL = "https://cavernize-diag-relay.gustavomponciano2.workers.dev";
  // Non-secret double-hashed public knockId from .agents/bridge_profile.json (catches pasting wrong 64-hex keys!)
  const EXPECTED_PUBLIC_KNOCK_ID = "b10baa8d4d41d4a3086c283be66e96c7e7e1006e004ddaf637dc31b301d0009c";
  const DEBOUNCE_MS = 2000;
  const LIVE_HARVEST_THROTTLE_MS = 150; // Capture streaming thoughts within 150ms before DOM collapse
  const LIVE_FLUSH_MAX_WAIT_MS = 3500; // Continuously back up active thoughts to DO every 3.5s
  const MAX_XRAY_JSON_BYTES = 7800; // Strict <8 KB Spike S2 budget
  const MAX_NET_SAMPLES = 16;
  const MAX_NET_BODY_BYTES = 262144; // 256 KB cap per passive clone read
  const MAX_THINKING_CHARS = 120000;
  const STORAGE_KEY_CFG = "cavern_tm_mirror_cfg_v1";
  const STORAGE_KEY_THOUGHTS = "cavern_tm_thoughts_v1";

  const encoder = new TextEncoder();
  const decoder = new TextDecoder();

  // ==================== PURE CRYPTO: BIT-FOR-BIT PARITY WITH omni_protocol.py v4 ====================

  function getSubtle() {
    const c = (typeof globalThis !== "undefined" && globalThis.crypto) || (typeof window !== "undefined" && window.crypto);
    if (!c || !c.subtle) {
      throw new Error("WebCrypto subtle API unavailable.");
    }
    return c;
  }

  function normalizePairSecretHex(rawSecret) {
    let s = String(rawSecret || "").trim();
    s = s.replace(/^(?:CAVPAIR|OMNIPAIR|PAIR)[-_:]?/i, "");
    s = s.replace(/[\s\-_]/g, "").toLowerCase();
    if (s.length !== 64 || !/^[0-9a-f]{64}$/.test(s)) {
      throw new Error("Pairing secret must be 64 hexadecimal characters (256-bit key).");
    }
    return s;
  }

  function hexToBytes(hex) {
    const out = new Uint8Array(hex.length / 2);
    for (let i = 0; i < out.length; i++) out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
    return out;
  }

  function bytesToHex(bytes) {
    let out = "";
    for (let i = 0; i < bytes.length; i++) out += bytes[i].toString(16).padStart(2, "0");
    return out;
  }

  function bytesToBase64(bytes) {
    if (typeof Buffer !== "undefined") return Buffer.from(bytes).toString("base64");
    let bin = "";
    for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
    return btoa(bin);
  }

  function base64ToBytes(b64) {
    if (typeof Buffer !== "undefined") return new Uint8Array(Buffer.from(String(b64 || ""), "base64"));
    const bin = atob(String(b64 || ""));
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  function concatBytes(...arrays) {
    let total = 0;
    for (const a of arrays) total += a.length;
    const out = new Uint8Array(total);
    let offset = 0;
    for (const a of arrays) { out.set(a, offset); offset += a.length; }
    return out;
  }

  async function sha256Bytes(data) {
    return new Uint8Array(await getSubtle().subtle.digest("SHA-256", data));
  }

  async function sha256Hex(textOrBytes) {
    const bytes = typeof textOrBytes === "string" ? encoder.encode(textOrBytes) : textOrBytes;
    return bytesToHex(await sha256Bytes(bytes));
  }

  async function hmacSha256Bytes(keyBytes, msgBytes) {
    const c = getSubtle();
    const cryptoKey = await c.subtle.importKey("raw", keyBytes, { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
    return new Uint8Array(await c.subtle.sign("HMAC", cryptoKey, msgBytes));
  }

  async function computeDeviceHash(pairSecretHex) {
    return await sha256Hex(`wake-channel-v2:${normalizePairSecretHex(pairSecretHex)}`);
  }

  async function computePublicKnockId(pairSecretHex) {
    const devHash = await computeDeviceHash(pairSecretHex);
    return await sha256Hex(`knock-channel-v5:${devHash}`);
  }

  async function verifyPairSecretMatchesPublicProfile(pairSecretHex, expectedKnockId = EXPECTED_PUBLIC_KNOCK_ID) {
    const clean = normalizePairSecretHex(pairSecretHex);
    if (!expectedKnockId) return { ok: true, knockId: "" };
    const actualKnockId = await computePublicKnockId(clean);
    if (actualKnockId !== expectedKnockId.toLowerCase()) {
      const preview = `${clean.slice(0, 4)}...${clean.slice(-4)}`;
      throw new Error(
        `Chave 64-hex incorreta (${preview} != CAVERN_BRIDGE_PAIR_SECRET; knockId ${actualKnockId.slice(0, 8)} != ${expectedKnockId.slice(0, 8)}). Cole o CAVERN_BRIDGE_PAIR_SECRET (0e40...8cac) do OmniAgent.`
      );
    }
    return { ok: true, knockId: actualKnockId };
  }

  async function computeAgentKey(pairSecretHex) {
    return await sha256Hex(`agent-access-v4:${normalizePairSecretHex(pairSecretHex)}`);
  }

  async function ctrKeystream(encKey, nonce, length) {
    const out = new Uint8Array(length);
    const blockInput = new Uint8Array(encKey.length + nonce.length + 4);
    blockInput.set(encKey, 0);
    blockInput.set(nonce, encKey.length);
    const view = new DataView(blockInput.buffer);
    let offset = 0;
    let counter = 0;
    while (offset < length) {
      view.setUint32(encKey.length + nonce.length, counter >>> 0, false);
      const digest = await sha256Bytes(blockInput);
      const take = Math.min(digest.length, length - offset);
      out.set(digest.subarray(0, take), offset);
      offset += take;
      counter += 1;
    }
    return out;
  }

  async function maybeGzipCompress(rawBytes) {
    if (rawBytes.length < 256 || typeof CompressionStream === "undefined") {
      return { bytes: rawBytes, gz: false };
    }
    try {
      const cs = new CompressionStream("gzip");
      const writer = cs.writable.getWriter();
      writer.write(rawBytes);
      writer.close();
      const resp = new Response(cs.readable);
      const compressed = new Uint8Array(await resp.arrayBuffer());
      if (compressed.length > 0 && compressed.length < rawBytes.length) {
        return { bytes: compressed, gz: true };
      }
    } catch (_err) {
      // Fallback to uncompressed v4 envelope (100% supported by omni_protocol.py)
    }
    return { bytes: rawBytes, gz: false };
  }

  async function maybeGzipDecompress(gzBytes) {
    if (typeof DecompressionStream === "undefined") {
      throw new Error("DecompressionStream unavailable for gz envelope.");
    }
    const ds = new DecompressionStream("gzip");
    const writer = ds.writable.getWriter();
    writer.write(gzBytes);
    writer.close();
    const resp = new Response(ds.readable);
    return new Uint8Array(await resp.arrayBuffer());
  }

  async function encryptEnvelopeV4(pairSecretHex, contextId, payloadObj, opts = {}) {
    const key = hexToBytes(normalizePairSecretHex(pairSecretHex));
    const c = getSubtle();
    const iv = opts.nonce instanceof Uint8Array ? opts.nonce : c.getRandomValues(new Uint8Array(16));
    if (iv.length !== 16) {
      throw new Error("Nonce must be 16 bytes.");
    }
    const encKey = await hmacSha256Bytes(key, concatBytes(encoder.encode("omni-enc-v4:"), iv));
    const macKey = await hmacSha256Bytes(key, concatBytes(encoder.encode("omni-mac-v4:"), iv));
    const rawPlain = encoder.encode(JSON.stringify(payloadObj));
    const { bytes: plain, gz: useGz } =
      opts.forceGz === false ? { bytes: rawPlain, gz: false } : await maybeGzipCompress(rawPlain);
    const ks = await ctrKeystream(encKey, iv, plain.length);
    const ct = new Uint8Array(plain.length);
    for (let i = 0; i < plain.length; i++) {
      ct[i] = plain[i] ^ ks[i];
    }
    const gzFlag = useGz ? "1" : "0";
    const macInput = concatBytes(
      encoder.encode(`omni-v4|${String(contextId)}|${gzFlag}|`),
      iv,
      ct
    );
    const tag = await hmacSha256Bytes(macKey, macInput);
    return {
      v: 4,
      gz: useGz,
      nonce: bytesToBase64(iv),
      ct: bytesToBase64(ct),
      tag: bytesToBase64(tag),
    };
  }

  async function decryptEnvelopeV4(pairSecretHex, contextId, envelope) {
    if (!envelope || typeof envelope !== "object" || Number(envelope.v) !== 4) {
      throw new Error("Unsupported envelope version (expected v4).");
    }
    const key = hexToBytes(normalizePairSecretHex(pairSecretHex));
    const iv = base64ToBytes(envelope.nonce);
    const ct = base64ToBytes(envelope.ct);
    const tag = base64ToBytes(envelope.tag);
    const useGz = Boolean(envelope.gz);
    const gzFlag = useGz ? "1" : "0";
    const macKey = await hmacSha256Bytes(key, concatBytes(encoder.encode("omni-mac-v4:"), iv));
    const macInput = concatBytes(
      encoder.encode(`omni-v4|${String(contextId)}|${gzFlag}|`),
      iv,
      ct
    );
    const expectedTag = await hmacSha256Bytes(macKey, macInput);
    if (tag.length !== expectedTag.length) {
      throw new Error("Envelope HMAC verification failed.");
    }
    let diff = 0;
    for (let i = 0; i < tag.length; i++) diff |= tag[i] ^ expectedTag[i];
    if (diff !== 0) {
      throw new Error("Envelope HMAC verification failed.");
    }
    const encKey = await hmacSha256Bytes(key, concatBytes(encoder.encode("omni-enc-v4:"), iv));
    const ks = await ctrKeystream(encKey, iv, ct.length);
    const plain = new Uint8Array(ct.length);
    for (let i = 0; i < ct.length; i++) {
      plain[i] = ct[i] ^ ks[i];
    }
    const outBytes = useGz ? await maybeGzipDecompress(plain) : plain;
    return JSON.parse(decoder.decode(outBytes));
  }

  // ==================== CLIENT-SIDE SECRET REDACTION & X-RAY SCRUBBING ====================

  const SECRET_PATTERNS = [
    { re: /\bAIza[0-9A-Za-z\-_]{25,}\b/g, keepGroups: false },
    { re: /\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b/g, keepGroups: false },
    { re: /\bgithub_pat_[A-Za-z0-9_]{20,}\b/g, keepGroups: false },
    { re: /\bsk-[A-Za-z0-9\-_]{20,}\b/g, keepGroups: false },
    { re: /\b(?:CAVPAIR|OMNIPAIR|PAIR)[-_:]?[0-9a-fA-F\-_\s]{32,}\b/gi, keepGroups: false },
    { re: /\bBearer\s+[A-Za-z0-9._\-+/=]{16,}\b/gi, keepGroups: false },
    { re: /\beyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{8,}\b/g, keepGroups: false },
    {
      re: /((?:CLOUDFLARE_API_TOKEN|GITHUB_TOKEN|CAVERN_BRIDGE_PAIR_SECRET|CAVERNIZE_ADMIN_KEY|GEMINI_API_KEY|X-Vault-Token|X-Agent-Key|X-Admin-Key|Authorization)\s*[:=]\s*[\x22\x27]?)[A-Za-z0-9._\-+/=]{10,}([\x22\x27]?)/gi,
      keepGroups: true,
    },
  ];

  function redactSecrets(text, activePairSecretHex = "") {
    let s = String(text || "");
    if (!s) return "";
    for (const rule of SECRET_PATTERNS) {
      s = rule.keepGroups
        ? s.replace(rule.re, (_match, p1, p2) => `${p1}[REDACTED]${p2 || ""}`)
        : s.replace(rule.re, "[REDACTED]");
    }
    if (activePairSecretHex && activePairSecretHex.length >= 32) {
      const cleanHex = activePairSecretHex.toLowerCase();
      if (s.toLowerCase().includes(cleanHex)) {
        s = s.replace(new RegExp(cleanHex, "gi"), "[REDACTED_PAIR]");
      }
    }
    return s;
  }

  function scrubTextToken(val) {
    const s = String(val == null ? "" : val);
    return `<TEXT:${s.length}>`;
  }

  function scrubValueForXray(val, depth = 0) {
    if (val === null || val === undefined) return val;
    if (typeof val === "string") return scrubTextToken(val);
    if (typeof val === "number") return Number.isFinite(val) ? (Math.abs(val) <= 10000 ? val : "<NUM>") : "<NUM>";
    if (typeof val === "boolean") return val;
    if (depth >= 5) return Array.isArray(val) ? `[<ARR:${val.length}>]` : "{<OBJ>}";
    if (Array.isArray(val)) {
      const sample = val.slice(0, 4).map((item) => scrubValueForXray(item, depth + 1));
      if (val.length > 4) sample.push(`<+${val.length - 4} more>`);
      return sample;
    }
    if (typeof val === "object") {
      const out = {};
      const keys = Object.keys(val).slice(0, 18);
      for (const k of keys) {
        out[k.slice(0, 48)] = scrubValueForXray(val[k], depth + 1);
      }
      if (Object.keys(val).length > 18) {
        out.__moreKeys = Object.keys(val).length - 18;
      }
      return out;
    }
    return `<${typeof val}>`;
  }

  function sanitizeUrlPath(rawUrl) {
    try {
      const u = new URL(String(rawUrl || ""), "https://aistudio.google.com");
      const cleanPath = u.pathname
        .replace(/\/[A-Za-z0-9_-]{24,}/g, "/<ID>")
        .replace(/[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+/g, "<EMAIL>");
      return `${u.host}${cleanPath}`.slice(0, 140);
    } catch (_err) {
      return "<URL>";
    }
  }

  function extractConvIdFromUrl(rawUrl) {
    try {
      const u = new URL(String(rawUrl || ""), "https://aistudio.google.com");
      const patterns = [
        /\/(?:u\/\d+\/)?(?:app\/)?prompts\/(?!new_chat(?:\/|$))([A-Za-z0-9_-]{3,64})/,
        /\/(?:u\/\d+\/)?apps\/drive\/([A-Za-z0-9_-]{3,64})/,
        /\/(?:u\/\d+\/)?apps\/bundled\/([A-Za-z0-9_-]{3,64})/,
        /\/(?:u\/\d+\/)?apps\/(?!drive(?:\/|$)|bundled(?:\/|$))([A-Za-z0-9_-]{6,64})/,
        /\/(?:u\/\d+\/)?chat\/([A-Za-z0-9_-]{3,64})/,
        /\/(?:u\/\d+\/)?build\/([A-Za-z0-9_-]{3,64})/,
      ];
      for (const re of patterns) {
        const m = u.pathname.match(re);
        if (m && m[1]) {
          return `ais_${m[1].replace(/[^A-Za-z0-9_-]/g, "").slice(0, 56)}`;
        }
      }
      const slug = u.pathname.replace(/[^A-Za-z0-9]+/g, "_").replace(/^_+|_+$/g, "").slice(0, 40) || "home";
      return `ais_path_${slug}`;
    } catch (_err) {
      return "ais_unknown";
    }
  }

  function isGalleryOrIndexPage(rawUrl) {
    try {
      const u = new URL(String(rawUrl || ""), "https://aistudio.google.com");
      const p = u.pathname.replace(/\/+$/, "") || "/";
      return /^(?:\/u\/\d+)?(?:\/|\/apps|\/prompts|\/app|\/library|\/gallery|\/apikey)?$/i.test(p);
    } catch (_err) {
      return false;
    }
  }

  // ==================== NETWORK SHAPE & THINKING EXTRACTOR ====================

  function tryParseJsonLoose(rawText) {
    let t = String(rawText || "").trim();
    if (!t) return null;
    if (t.startsWith(")]}'")) {
      const nl = t.indexOf("\n");
      t = nl >= 0 ? t.slice(nl + 1).trim() : t.slice(4).trim();
    }
    try {
      return JSON.parse(t);
    } catch (_err) {
      return null;
    }
  }

  function extractThinkingAndTextFromJson(obj, out = { texts: [], thoughts: [], tools: [] }, depth = 0) {
    if (!obj || depth > 10) return out;
    if (Array.isArray(obj)) {
      for (let i = 0; i < Math.min(obj.length, 64); i++) {
        extractThinkingAndTextFromJson(obj[i], out, depth + 1);
      }
      return out;
    }
    if (typeof obj !== "object") return out;

    // Gemini / MakerSuite standard part shape: { text: "...", thought: true }
    if (typeof obj.text === "string" && obj.text.trim()) {
      const isThought =
        obj.thought === true ||
        obj.isThought === true ||
        obj.is_thought === true ||
        String(obj.role || "").toLowerCase().includes("thought") ||
        String(obj.type || "").toLowerCase().includes("thought");
      if (isThought) {
        out.thoughts.push(obj.text);
      } else {
        out.texts.push(obj.text);
      }
    }
    if (typeof obj.thought === "string" && obj.thought.trim()) {
      out.thoughts.push(obj.thought);
    }
    if (typeof obj.thinking === "string" && obj.thinking.trim()) {
      out.thoughts.push(obj.thinking);
    }
    if (obj.functionCall && typeof obj.functionCall === "object") {
      out.tools.push(String(obj.functionCall.name || "tool"));
    }
    for (const k of Object.keys(obj)) {
      if (k === "text" || k === "thought" || k === "thinking") continue;
      const v = obj[k];
      if (v && typeof v === "object") {
        extractThinkingAndTextFromJson(v, out, depth + 1);
      }
    }
    return out;
  }

  function parseNetworkPayload(rawText) {
    const text = String(rawText || "").slice(0, MAX_NET_BODY_BYTES);
    const out = { texts: [], thoughts: [], tools: [], scrubbedShape: null, isSse: false };
    if (!text.trim()) return out;

    // 1. Direct JSON or XSSI-prefixed Google RPC JSON
    const direct = tryParseJsonLoose(text);
    if (direct !== null) {
      extractThinkingAndTextFromJson(direct, out);
      out.scrubbedShape = scrubValueForXray(direct, 0);
      return out;
    }

    // 2. SSE (`data: {...}`) or line-delimited JSON chunks
    const lines = text.split(/\r?\n/);
    const shapes = [];
    for (const rawLine of lines) {
      const line = rawLine.trim();
      if (!line) continue;
      let candidate = line;
      if (line.startsWith("data:")) {
        out.isSse = true;
        candidate = line.slice(5).trim();
      }
      if (!candidate || candidate === "[DONE]") continue;
      const parsed = tryParseJsonLoose(candidate);
      if (parsed !== null) {
        extractThinkingAndTextFromJson(parsed, out);
        if (shapes.length < 3) {
          shapes.push(scrubValueForXray(parsed, 0));
        }
      }
    }
    if (shapes.length > 0) {
      out.scrubbedShape = shapes.length === 1 ? shapes[0] : shapes;
    } else {
      out.scrubbedShape = scrubTextToken(text);
    }
    return out;
  }

  function buildDomSkeleton(rootEl, maxNodes = 90) {
    if (!rootEl || typeof rootEl.querySelectorAll !== "function") return [];
    const interestingSelectors = [
      "ms-chat-turn",
      "ms-prompt-chunk",
      "ms-thought-chunk",
      "ms-thinking-chunk",
      "ms-reasoning-chunk",
      "ms-text-chunk",
      "ms-cmark-node",
      "ms-autosize-textarea",
      "mat-expansion-panel",
      "[data-turn-role]",
      "[data-message-author-role]",
      "[data-testid*='thought']",
      "[data-testid*='think']",
      "[aria-expanded]",
      "[role='log']",
      "[role='article']",
      "[role='listitem']",
      "[class*='turn']",
      "[class*='thought']",
      "[class*='think']",
      "[class*='reason']",
      "[class*='message']",
      "[class*='chat']",
      "details",
      "main",
    ];
    const seen = new Set();
    const nodes = [];
    for (const sel of interestingSelectors) {
      let found = [];
      try {
        found = Array.from(rootEl.querySelectorAll(sel));
      } catch (_err) {
        continue;
      }
      for (const el of found) {
        if (nodes.length >= maxNodes) break;
        if (seen.has(el)) continue;
        if (isInsideMirrorHost(el)) continue;
        seen.add(el);
        const tag = String(el.tagName || "").toLowerCase();
        const cls = typeof el.className === "string"
          ? el.className.trim().split(/\s+/).filter(Boolean).slice(0, 4).join(".")
          : "";
        const attrs = {};
        if (el.attributes) {
          for (let i = 0; i < el.attributes.length; i++) {
            const a = el.attributes[i];
            if (!a) continue;
            const n = a.name.toLowerCase();
            if (n === "role" || n.startsWith("data-") || n === "aria-expanded" || n === "aria-label") {
              attrs[n] = n === "aria-label" ? scrubTextToken(a.value) : String(a.value || "").slice(0, 32);
            }
          }
        }
        const txt = String(el.innerText || el.textContent || "").trim();
        nodes.push({
          tag,
          cls: cls.slice(0, 72),
          attrs: Object.keys(attrs).length ? attrs : undefined,
          textLen: txt.length,
          childCount: el.children ? el.children.length : 0,
        });
      }
      if (nodes.length >= maxNodes) break;
    }
    return nodes;
  }

  function buildXrayReport(urlStr, netSamples, domNodes, extra = null) {
    const base = {
      schemaVersion: 2,
      scriptVersion: SCRIPT_VERSION,
      capturedAtUtc: new Date().toISOString(),
      urlPath: sanitizeUrlPath(urlStr),
      convId: extractConvIdFromUrl(urlStr),
      netSampleCount: netSamples.length,
      thinkingObservedInNet: netSamples.some((s) => Boolean(s.hasThoughts)),
      liveThoughtsCapturedTurns: extra && Number.isFinite(extra.liveTurns) ? extra.liveTurns : 0,
      liveThoughtsCapturedChars: extra && Number.isFinite(extra.liveChars) ? extra.liveChars : 0,
      netSamples: netSamples.slice(-10),
      domNodeCount: domNodes.length,
      domSkeleton: domNodes.slice(0, 60),
    };
    let jsonStr = JSON.stringify(base);
    while (jsonStr.length > MAX_XRAY_JSON_BYTES && base.domSkeleton.length > 10) {
      base.domSkeleton.pop();
      jsonStr = JSON.stringify(base);
    }
    while (jsonStr.length > MAX_XRAY_JSON_BYTES && base.netSamples.length > 2) {
      base.netSamples.shift();
      jsonStr = JSON.stringify(base);
    }
    return base;
  }

  // ==================== COLLAPSE-IMMUNE LIVE THOUGHT VAULT & DOM EXTRACTOR ====================

  const THOUGHT_SELECTORS = [
    "ms-thought-chunk",
    "ms-thinking-chunk",
    "ms-reasoning-chunk",
    "[data-testid*='thought']",
    "[data-testid*='think']",
    "[data-testid*='reason']",
    "[aria-label*='Thought' i]",
    "[aria-label*='Thinking' i]",
    "[aria-label*='Pensamento' i]",
    "[class*='thought']",
    "[class*='thinking']",
    "[class*='reasoning']",
    "mat-expansion-panel",
    "details",
  ];
  const THOUGHT_SELECTOR_JOINED = THOUGHT_SELECTORS.join(", ");

  const COLLAPSED_THOUGHT_LINE_RE =
    /^(?:thought(?:\s+for)?\s+\d+(?:\.\d+)?\s*(?:s|sec|secs|second|seconds|m|min|mins|minute|minutes)?|pensou(?:\s+por)?\s+\d+(?:\.\d+)?\s*(?:s|seg|segs|segundo|segundos|m|min|minuto|minutos)?|razon[oó](?:\s+durante)?\s+\d+(?:\.\d+)?\s*(?:s|seg|segundos)?|thinking(?:\s+process)?\.{0,3}|pensando\.{0,3}|thoughts?|pensamentos?|processo\s+de\s+pensamento|racioc[ií]nio|show\s+thinking|hide\s+thinking|show\s+thoughts|hide\s+thoughts|mostrar\s+pensamentos?|ocultar\s+pensamentos?|expand\s+to\s+view\s+model\s+thoughts?|chevron_right|expand_more|expand_less|keyboard_arrow_down|keyboard_arrow_up)$/i;

  function isInsideMirrorHost(el) {
    let cur = el;
    let guard = 0;
    while (cur && guard < 24) {
      if (cur.id === "cavern-tm-mirror-host") return true;
      cur = cur.parentNode || cur.parentElement || null;
      guard++;
    }
    return false;
  }

  function isCollapsedThoughtPlaceholder(rawText) {
    const t = String(rawText || "").replace(/\r\n/g, "\n").trim();
    if (!t) return true;
    const lines = t
      .split("\n")
      .map((l) => l.trim())
      .filter(Boolean);
    if (lines.length === 0) return true;
    if (lines.every((l) => COLLAPSED_THOUGHT_LINE_RE.test(l))) {
      return true;
    }
    // Single short line like "Thought for 14 seconds" or "Pensou por 28 segundos (mostrar)"
    if (
      lines.length === 1 &&
      t.length <= 96 &&
      /^(?:thought\s+for\s+\d|pensou\s+por\s+\d|razon[oó]\s+durante\s+\d|expand\s+to\s+view\s+model\s+thoughts|show\s+thinking|mostrar\s+pensamentos|thinking\.{0,3}$|pensando\.{0,3}$)/i.test(
        t
      )
    ) {
      return true;
    }
    return false;
  }

  function normalizeThoughtText(rawText) {
    const raw = String(rawText || "").replace(/\r\n/g, "\n").trim();
    if (!raw) return "";
    const lines = raw.split("\n");
    // Strip UI chrome lines (toggle buttons, "Pensou por X segundos", Material icon names)
    const cleaned = [];
    for (const line of lines) {
      const trimmed = line.trim();
      if (!trimmed) {
        if (cleaned.length > 0 && cleaned[cleaned.length - 1] !== "") {
          cleaned.push("");
        }
        continue;
      }
      if (COLLAPSED_THOUGHT_LINE_RE.test(trimmed)) {
        continue;
      }
      cleaned.push(trimmed);
    }
    while (cleaned.length > 0 && cleaned[cleaned.length - 1] === "") {
      cleaned.pop();
    }
    const out = cleaned.join("\n").replace(/\n{3,}/g, "\n\n").trim();
    if (!out || isCollapsedThoughtPlaceholder(out)) return "";
    return out;
  }

  function commonPrefixLength(a, b) {
    const max = Math.min(a.length, b.length);
    let i = 0;
    while (i < max && a.charCodeAt(i) === b.charCodeAt(i)) i++;
    return i;
  }

  function mergeCapturedThinking(existingRaw, incomingRaw) {
    const existing = normalizeThoughtText(existingRaw);
    const incoming = normalizeThoughtText(incomingRaw);
    if (!incoming) return existing.slice(0, MAX_THINKING_CHARS);
    if (!existing) return incoming.slice(0, MAX_THINKING_CHARS);
    if (incoming === existing || existing.includes(incoming)) {
      return existing.slice(0, MAX_THINKING_CHARS);
    }
    if (incoming.includes(existing)) {
      return incoming.slice(0, MAX_THINKING_CHARS);
    }

    // Check if incoming is a live streaming extension/refinement of the last captured segment
    const sep = "\n\n";
    const segments = existing.split(sep).filter(Boolean);
    const lastSeg = segments[segments.length - 1] || "";
    const sharedPrefix = commonPrefixLength(lastSeg, incoming);
    const minLen = Math.min(lastSeg.length, incoming.length);
    if (sharedPrefix >= 24 || (minLen >= 10 && sharedPrefix >= Math.floor(minLen * 0.6))) {
      if (incoming.length >= lastSeg.length) {
        segments[segments.length - 1] = incoming;
        return segments.join(sep).slice(0, MAX_THINKING_CHARS);
      }
      return existing.slice(0, MAX_THINKING_CHARS);
    }

    // Check line/paragraph deduplication when AI Studio Build transitions between live thinking steps
    const stripMd = (s) => s.replace(/[*_\x60~#]+/g, "").replace(/\s+/g, " ").trim().toLowerCase();
    const existingPlain = stripMd(existing);
    const existingNormSet = new Set(segments.map((s) => stripMd(s)));
    const incomingParas = incoming
      .split(/\n{2,}/)
      .map((p) => p.trim())
      .filter((p) => {
        if (!p) return false;
        const pPlain = stripMd(p);
        if (!pPlain || existingNormSet.has(pPlain)) return false;
        if (pPlain.length >= 24 && existingPlain.includes(pPlain)) return false;
        return !existing.includes(p);
      });
    if (incomingParas.length === 0) {
      return existing.slice(0, MAX_THINKING_CHARS);
    }
    return `${existing}${sep}${incomingParas.join(sep)}`.slice(0, MAX_THINKING_CHARS);
  }

  function extractThoughtElementsFromRoot(rootEl) {
    if (!rootEl || typeof rootEl.querySelectorAll !== "function") return [];
    let rawEls = [];
    try {
      rawEls = Array.from(rootEl.querySelectorAll(THOUGHT_SELECTOR_JOINED));
    } catch (_err) {
      // Fallback per-selector if older browser rejects case-insensitive attr modifier
      const seen = new Set();
      for (const sel of THOUGHT_SELECTORS) {
        try {
          for (const el of rootEl.querySelectorAll(sel)) {
            if (!seen.has(el)) {
              seen.add(el);
              rawEls.push(el);
            }
          }
        } catch (_e2) {
          // ignore
        }
      }
    }
    return rawEls.filter((el) => el && !isInsideMirrorHost(el));
  }

  function elementMatchesThought(el) {
    if (!el || el.nodeType !== 1 || isInsideMirrorHost(el)) return false;
    const tag = String(el.tagName || "").toLowerCase();
    if (tag.includes("thought") || tag.includes("think") || tag.includes("reason") || tag === "mat-expansion-panel" || tag === "details") {
      return true;
    }
    const cls = typeof el.className === "string" ? el.className.toLowerCase() : "";
    if (cls.includes("thought") || cls.includes("think") || cls.includes("reason")) return true;
    const tid = String((el.getAttribute && (el.getAttribute("data-testid") || el.getAttribute("aria-label"))) || "").toLowerCase();
    return tid.includes("thought") || tid.includes("think") || tid.includes("pensamento") || tid.includes("reason");
  }

  function extractThoughtTextFromElements(thoughtEls) {
    let merged = "";
    const rawParts = [];
    for (const te of thoughtEls) {
      const raw = String(te.innerText || te.textContent || "").trim();
      if (!raw) continue;
      rawParts.push(raw);
      merged = mergeCapturedThinking(merged, raw);
    }
    return { merged, rawParts };
  }

  function extractDomTurns(doc, thoughtVaultForConv = null) {
    if (!doc || typeof doc.querySelectorAll !== "function") return [];
    const turnSelectors = [
      "ms-chat-turn",
      "[data-turn-role]",
      "[data-message-author-role]",
      "article[data-turn-id]",
      "[class*='chat-turn']",
      "[class*='turn-container']",
      "[class*='chat-message']",
      "[class*='message-container']",
    ];
    let elements = [];
    for (const sel of turnSelectors) {
      try {
        const found = Array.from(doc.querySelectorAll(sel)).filter((el) => !isInsideMirrorHost(el));
        if (found.length > 0) {
          elements = found;
          break;
        }
      } catch (_err) {
        continue;
      }
    }
    const matchedThoughtEls = new Set();
    const turns = [];
    for (let idx = 0; idx < elements.length; idx++) {
      const el = elements[idx];
      const roleAttr = (
        (el.getAttribute && el.getAttribute("data-turn-role")) ||
        (el.getAttribute && el.getAttribute("data-message-author-role")) ||
        (el.getAttribute && el.getAttribute("data-author")) ||
        ""
      ).toLowerCase();
      const cls = String(el.className || "").toLowerCase();
      let role = "model";
      if (roleAttr.includes("user") || cls.includes("user") || (el.querySelector && el.querySelector("[data-turn-role='user']"))) {
        role = "user";
      } else if (roleAttr.includes("model") || roleAttr.includes("assistant") || cls.includes("model")) {
        role = "model";
      } else if (idx % 2 === 0 && (!el.querySelector || !el.querySelector("ms-thought-chunk, [class*='thought'], [class*='think']"))) {
        role = "user";
      }

      const thoughtEls = extractThoughtElementsFromRoot(el);
      for (const te of thoughtEls) matchedThoughtEls.add(te);
      const { merged: domThinking, rawParts } = extractThoughtTextFromElements(thoughtEls);

      let fullText = String(el.innerText || el.textContent || "").trim();
      for (const tp of rawParts) {
        if (tp.length > 4 && fullText.includes(tp)) {
          fullText = fullText.replace(tp, "").trim();
        }
      }

      const rawId = (el.getAttribute && el.getAttribute("data-turn-id")) || el.id || `dom_turn_${idx}`;
      const eventId = String(rawId).replace(/[^A-Za-z0-9_-]/g, "_").slice(0, 48) || `dom_turn_${idx}`;

      let finalThinking = domThinking;
      if (thoughtVaultForConv && typeof thoughtVaultForConv === "object") {
        finalThinking = mergeCapturedThinking(thoughtVaultForConv[eventId] || "", domThinking);
        if (finalThinking) {
          thoughtVaultForConv[eventId] = finalThinking;
        }
      }

      if (!fullText && !finalThinking) continue;

      turns.push({
        eventId,
        index: idx,
        role,
        kind: finalThinking && !fullText ? "thinking" : "turn",
        text: fullText.slice(0, 32000),
        thinking: finalThinking.slice(0, MAX_THINKING_CHARS),
        source: "dom",
      });
    }

    // Standalone live thought fallback (captures AI Studio Build streaming thought cards outside matched turn wrappers)
    const allDocThoughtEls = extractThoughtElementsFromRoot(doc.body || doc.documentElement || doc);
    const orphanThoughtEls = allDocThoughtEls.filter((te) => !matchedThoughtEls.has(te));
    if (orphanThoughtEls.length > 0) {
      const { merged: orphanThinking } = extractThoughtTextFromElements(orphanThoughtEls);
      if (orphanThinking) {
        let targetTurn = null;
        for (let i = turns.length - 1; i >= 0; i--) {
          if (turns[i].role === "model") {
            targetTurn = turns[i];
            break;
          }
        }
        if (targetTurn) {
          const prevVault = (thoughtVaultForConv && thoughtVaultForConv[targetTurn.eventId]) || targetTurn.thinking;
          const combinedThinking = mergeCapturedThinking(prevVault, orphanThinking);
          targetTurn.thinking = combinedThinking;
          if (thoughtVaultForConv) thoughtVaultForConv[targetTurn.eventId] = combinedThinking;
        } else {
          const liveId = "live_stream_thinking";
          const prevVault = (thoughtVaultForConv && thoughtVaultForConv[liveId]) || "";
          const combinedThinking = mergeCapturedThinking(prevVault, orphanThinking);
          if (thoughtVaultForConv && combinedThinking) thoughtVaultForConv[liveId] = combinedThinking;
          if (combinedThinking) {
            turns.push({
              eventId: liveId,
              index: turns.length,
              role: "model",
              kind: "thinking",
              text: "",
              thinking: combinedThinking.slice(0, MAX_THINKING_CHARS),
              source: "dom_live",
            });
          }
        }
      }
    }

    return turns;
  }

  function harvestThinkingFromNodes(nodes, targetEventId, thoughtVaultForConv) {
    if (!nodes || !thoughtVaultForConv) return 0;
    let addedChars = 0;
    const key = String(targetEventId || "live_stream_thinking");
    const list = Array.isArray(nodes) ? nodes : Array.from(nodes);
    for (const node of list) {
      if (!node || node.nodeType !== 1 || isInsideMirrorHost(node)) continue;
      let candidateText = "";
      if (elementMatchesThought(node)) {
        candidateText = String(node.innerText || node.textContent || "").trim();
      } else if (typeof node.querySelectorAll === "function") {
        const inner = extractThoughtElementsFromRoot(node);
        if (inner.length > 0) {
          candidateText = extractThoughtTextFromElements(inner).merged;
        }
      }
      if (!candidateText) continue;
      const before = thoughtVaultForConv[key] || "";
      const after = mergeCapturedThinking(before, candidateText);
      if (after.length > before.length) {
        thoughtVaultForConv[key] = after;
        addedChars += after.length - before.length;
      }
    }
    return addedChars;
  }

  // Export pure core for Node.js unit & Python-interop tests
  const TEST_EXPORTS = {
    SCRIPT_VERSION,
    normalizePairSecretHex,
    computeDeviceHash,
    computePublicKnockId,
    verifyPairSecretMatchesPublicProfile,
    computeAgentKey,
    encryptEnvelopeV4,
    decryptEnvelopeV4,
    redactSecrets,
    scrubTextToken,
    scrubValueForXray,
    sanitizeUrlPath,
    extractConvIdFromUrl,
    isGalleryOrIndexPage,
    parseNetworkPayload,
    buildDomSkeleton,
    buildXrayReport,
    isCollapsedThoughtPlaceholder,
    normalizeThoughtText,
    mergeCapturedThinking,
    extractDomTurns,
    harvestThinkingFromNodes,
  };
  if (typeof globalThis !== "undefined") {
    globalThis.__CAVERN_TM_EXPORTS__ = TEST_EXPORTS;
  }
  if (typeof module !== "undefined" && module.exports) {
    module.exports = TEST_EXPORTS;
  }

  // Stop here when running headless in Node.js unit tests
  if (typeof window === "undefined" || typeof document === "undefined") {
    return;
  }
  // Never run inside nested iframes (prevents preview *.run.app iframe from duplicating UI or clobbering X-Ray)
  try {
    if (window.self !== window.top) {
      return;
    }
  } catch (_err) {
    return;
  }

  // ==================== BROWSER RUNTIME STATE & CONFIG ====================

  const state = {
    relayUrl: DEFAULT_RELAY_URL,
    pairSecret: "",
    paused: false,
    status: "unconfigured", // unconfigured | syncing | synced | error | paused
    lastError: "",
    lastSyncUtc: "",
    syncedTurns: 0,
    syncedThoughts: 0,
    xrayUploadedUtc: "",
    xrayAutoSent: false,
    sentHashes: new Map(), // `${convId}:${eventId}` -> sha256
    sentThinkingLens: new Map(), // `${convId}:${eventId}` -> thinkingChars sent
    thoughtVault: {}, // { [convId]: { [eventId]: mergedThinkingText } }
    hydratedConvs: new Set(),
    lastActiveModelEventId: "live_stream_thinking",
    liveCapturingUntilMs: 0,
    vaultDirty: false,
    vaultPersistTimer: null,
    harvestTimer: null,
    lastHarvestMs: 0,
    liveFlushTimer: null,
    netSamples: [],
    netTurnsBuffer: [],
    syncTimer: null,
    syncingNow: false,
    uiPanelOpen: false,
    uiConfigOpen: false,
  };

  function readStoredJson() {
    try {
      if (typeof GM_getValue === "function") {
        const raw = GM_getValue(STORAGE_KEY_CFG, "");
        if (raw) return typeof raw === "string" ? JSON.parse(raw) : raw;
      }
    } catch (_err) {
      // fallback to localStorage
    }
    try {
      if (typeof localStorage !== "undefined") {
        const raw = localStorage.getItem(STORAGE_KEY_CFG);
        if (raw) return JSON.parse(raw);
      }
    } catch (_err) {
      // ignore
    }
    return null;
  }

  function writeStoredJson(obj) {
    const serialized = JSON.stringify(obj);
    try {
      if (typeof GM_setValue === "function") {
        GM_setValue(STORAGE_KEY_CFG, serialized);
      }
    } catch (_err) {
      // ignore
    }
    try {
      if (typeof localStorage !== "undefined") {
        localStorage.setItem(STORAGE_KEY_CFG, serialized);
      }
    } catch (_err) {
      // ignore
    }
  }

  function tryAutoPairFromUrlHash() {
    try {
      const h = String((window.location && window.location.hash) || "");
      const m = h.match(/(?:^|[#&?])cavern_pair=([0-9a-fA-F]{64})(?:&|$)/);
      if (!m) return false;
      const secretHex = normalizePairSecretHex(m[1]);
      const urlMatch = h.match(/(?:^|[#&?])cavern_relay=(https%3A%2F%2F[^&]+|https:\/\/[^&]+)/i);
      const relay = urlMatch ? decodeURIComponent(urlMatch[1]).replace(/\/+$/, "") : state.relayUrl || DEFAULT_RELAY_URL;
      state.relayUrl = relay;
      state.pairSecret = secretHex;
      state.paused = false;
      state.status = "synced";
      writeStoredJson({ relayUrl: relay, pairSecret: secretHex, paused: false });
      if (window.history && typeof window.history.replaceState === "function") {
        const cleanUrl = window.location.pathname + window.location.search;
        window.history.replaceState(null, "", cleanUrl);
      }
      return true;
    } catch (_err) {
      return false;
    }
  }

  function loadConfig() {
    const parsed = readStoredJson();
    if (parsed && typeof parsed === "object") {
      state.relayUrl = String(parsed.relayUrl || DEFAULT_RELAY_URL).trim().replace(/\/+$/, "");
      state.pairSecret = String(parsed.pairSecret || "").trim();
      state.paused = Boolean(parsed.paused);
    }
    if (!state.relayUrl) state.relayUrl = DEFAULT_RELAY_URL;
    tryAutoPairFromUrlHash();
    if (state.relayUrl && state.pairSecret) {
      state.status = state.paused ? "paused" : "synced";
      verifyPairSecretMatchesPublicProfile(state.pairSecret).catch((err) => {
        state.lastError = String(err && err.message ? err.message : err);
        state.status = "error";
        state.uiPanelOpen = true;
        state.uiConfigOpen = true;
        updateUi();
      });
    } else {
      state.status = "unconfigured";
    }
  }

  function saveConfig(relayUrl, pairSecret, paused = state.paused) {
    const cleanUrl = String(relayUrl || DEFAULT_RELAY_URL).trim().replace(/\/+$/, "");
    const cleanSecret = normalizePairSecretHex(pairSecret);
    if (!/^https:\/\/[a-z0-9.-]+/i.test(cleanUrl)) {
      throw new Error("Relay URL must start with https://");
    }
    state.relayUrl = cleanUrl;
    state.pairSecret = cleanSecret;
    state.paused = Boolean(paused);
    state.lastError = "";
    state.status = state.paused ? "paused" : "synced";
    writeStoredJson({ relayUrl: cleanUrl, pairSecret: cleanSecret, paused: state.paused });
    updateUi();
  }

  function gmPostOrGet(method, url, headers, bodyObj) {
    return new Promise((resolve, reject) => {
      if (typeof GM_xmlhttpRequest !== "function") {
        reject(new Error("GM_xmlhttpRequest not granted."));
        return;
      }
      GM_xmlhttpRequest({
        method,
        url,
        headers: {
          ...headers,
          ...(bodyObj !== undefined ? { "Content-Type": "application/json; charset=utf-8" } : {}),
        },
        data: bodyObj !== undefined ? JSON.stringify(bodyObj) : undefined,
        timeout: 20000,
        onload(resp) {
          let parsed = null;
          try {
            parsed = resp.responseText ? JSON.parse(resp.responseText) : {};
          } catch (_err) {
            parsed = { ok: false, error: resp.responseText || `HTTP ${resp.status}` };
          }
          resolve({ status: resp.status, json: parsed });
        },
        onerror() {
          reject(new Error("Network error contacting Cloudflare relay."));
        },
        ontimeout() {
          reject(new Error("Timeout contacting Cloudflare relay."));
        },
      });
    });
  }

  async function buildAuthHeaders() {
    await verifyPairSecretMatchesPublicProfile(state.pairSecret);
    return {
      Accept: "application/json",
      "X-Device-Hash": await computeDeviceHash(state.pairSecret),
      "X-Agent-Key": await computeAgentKey(state.pairSecret),
      "X-Agent-Channel": "browser",
    };
  }

  // ==================== LOCAL & CLOUD THOUGHT VAULT PERSISTENCE ====================

  function getConvThoughtVault(convId) {
    if (!state.thoughtVault[convId] || typeof state.thoughtVault[convId] !== "object") {
      state.thoughtVault[convId] = {};
    }
    return state.thoughtVault[convId];
  }

  function getConvVaultStats(convId) {
    const v = state.thoughtVault[convId];
    if (!v || typeof v !== "object") return { liveTurns: 0, liveChars: 0 };
    let liveTurns = 0;
    let liveChars = 0;
    for (const val of Object.values(v)) {
      if (typeof val === "string" && val.length > 0) {
        liveTurns++;
        liveChars += val.length;
      }
    }
    return { liveTurns, liveChars };
  }

  function loadThoughtVaultFromStorage() {
    try {
      let raw = "";
      if (typeof GM_getValue === "function") {
        raw = GM_getValue(STORAGE_KEY_THOUGHTS, "");
      }
      if (!raw && typeof localStorage !== "undefined") {
        raw = localStorage.getItem(STORAGE_KEY_THOUGHTS) || "";
      }
      if (!raw) return;
      const parsed = typeof raw === "string" ? JSON.parse(raw) : raw;
      if (parsed && typeof parsed === "object") {
        state.thoughtVault = parsed;
      }
    } catch (_err) {
      // ignore corrupted storage
    }
  }

  function schedulePersistThoughtVault() {
    if (state.vaultPersistTimer) return;
    state.vaultPersistTimer = setTimeout(() => {
      state.vaultPersistTimer = null;
      try {
        // Keep only the latest 8 conversations to stay lightweight
        const keys = Object.keys(state.thoughtVault);
        while (keys.length > 8) {
          const oldest = keys.shift();
          delete state.thoughtVault[oldest];
        }
        const serialized = JSON.stringify(state.thoughtVault);
        if (serialized.length <= 240000) {
          if (typeof GM_setValue === "function") GM_setValue(STORAGE_KEY_THOUGHTS, serialized);
          if (typeof localStorage !== "undefined") localStorage.setItem(STORAGE_KEY_THOUGHTS, serialized);
        }
      } catch (_err) {
        // ignore quota errors
      }
    }, 800);
  }

  async function hydrateThoughtVaultFromCloud(convId, force = false) {
    if (!state.relayUrl || !state.pairSecret || !convId) return;
    if (!force && state.hydratedConvs.has(convId)) return;
    state.hydratedConvs.add(convId);
    try {
      const headers = await buildAuthHeaders();
      const res = await gmPostOrGet(
        "GET",
        `${state.relayUrl}/v1/transcript/pull?convId=${encodeURIComponent(convId)}&afterSeq=0&limit=200`,
        headers
      );
      if (res.status !== 200 || !res.json || !res.json.ok || !Array.isArray(res.json.events)) {
        return;
      }
      const vault = getConvThoughtVault(convId);
      let hydratedAny = false;
      for (const ev of res.json.events) {
        if (!ev || !ev.eventId || !ev.envelope) continue;
        try {
          const dec = await decryptEnvelopeV4(state.pairSecret, `tr:${convId}:${ev.eventId}`, ev.envelope);
          if (dec && typeof dec.thinking === "string" && dec.thinking.trim()) {
            const merged = mergeCapturedThinking(vault[ev.eventId] || "", dec.thinking);
            if (merged && merged !== vault[ev.eventId]) {
              vault[ev.eventId] = merged;
              hydratedAny = true;
            }
            const sentLenKey = `${convId}:${ev.eventId}`;
            const prevLen = state.sentThinkingLens.get(sentLenKey) || 0;
            if (merged.length > prevLen) {
              state.sentThinkingLens.set(sentLenKey, merged.length);
            }
          }
        } catch (_decErr) {
          // skip unreadable legacy event
        }
      }
      if (hydratedAny) {
        schedulePersistThoughtVault();
        updateUi();
      }
    } catch (_err) {
      // non-fatal
    }
  }

  function markLiveThoughtsCaptured() {
    state.liveCapturingUntilMs = Date.now() + 4500;
    state.vaultDirty = true;
    schedulePersistThoughtVault();
    scheduleLiveFlush();
    updateUi();
  }

  function harvestLiveDomThoughtsNow() {
    if (state.paused) return 0;
    state.lastHarvestMs = Date.now();
    try {
      const convId = extractConvIdFromUrl(window.location.href);
      const vault = getConvThoughtVault(convId);
      const beforeChars = getConvVaultStats(convId).liveChars;
      const turns = extractDomTurns(document, vault);
      for (let i = turns.length - 1; i >= 0; i--) {
        if (turns[i].role === "model") {
          state.lastActiveModelEventId = turns[i].eventId;
          break;
        }
      }
      const afterChars = getConvVaultStats(convId).liveChars;
      if (afterChars > beforeChars) {
        markLiveThoughtsCaptured();
        return afterChars - beforeChars;
      }
    } catch (_err) {
      // Never break host page
    }
    return 0;
  }

  function scheduleLiveHarvest() {
    if (state.paused) return;
    const elapsed = Date.now() - state.lastHarvestMs;
    if (elapsed >= LIVE_HARVEST_THROTTLE_MS) {
      harvestLiveDomThoughtsNow();
      return;
    }
    if (state.harvestTimer) return;
    state.harvestTimer = setTimeout(() => {
      state.harvestTimer = null;
      harvestLiveDomThoughtsNow();
    }, Math.max(20, LIVE_HARVEST_THROTTLE_MS - elapsed));
  }

  function scheduleLiveFlush() {
    if (state.paused || state.liveFlushTimer) return;
    state.liveFlushTimer = setTimeout(() => {
      state.liveFlushTimer = null;
      if (state.vaultDirty && !state.paused && state.relayUrl && state.pairSecret) {
        syncNow(false);
      }
    }, LIVE_FLUSH_MAX_WAIT_MS);
  }

  // ==================== PASSIVE NETWORK INTERCEPTION (DOCUMENT-START, STREAMING) ====================

  function isInterestingNetworkUrl(urlStr) {
    const u = String(urlStr || "").toLowerCase();
    if (!u || u.includes("workers.dev")) return false;
    return (
      u.includes("aistudio.google.com") ||
      u.includes("alkalimakersuite") ||
      u.includes("generativelanguage.googleapis.com") ||
      u.includes("clients6.google.com")
    );
  }

  function recordPassiveNetworkSample(method, urlStr, status, contentType, rawText, isChunk = false) {
    try {
      const parsed = parseNetworkPayload(rawText);
      if (!isChunk || parsed.thoughts.length > 0 || parsed.texts.length > 0) {
        const sample = {
          method: String(method || "GET").slice(0, 8),
          urlPath: sanitizeUrlPath(urlStr),
          status: Number(status) || 0,
          contentType: String(contentType || "").split(";")[0].slice(0, 48),
          isSse: parsed.isSse,
          textParts: parsed.texts.length,
          thoughtParts: parsed.thoughts.length,
          hasThoughts: parsed.thoughts.length > 0,
          tools: parsed.tools.slice(0, 6),
          shape: parsed.scrubbedShape,
        };
        state.netSamples.push(sample);
        if (state.netSamples.length > MAX_NET_SAMPLES) {
          state.netSamples.shift();
        }
      }
      if (parsed.texts.length > 0 || parsed.thoughts.length > 0) {
        const mergedText = parsed.texts.join("").trim();
        const mergedThinking = parsed.thoughts.join("").trim();
        if (mergedThinking.length >= 2) {
          const convId = extractConvIdFromUrl(window.location.href);
          const vault = getConvThoughtVault(convId);
          const key = state.lastActiveModelEventId || "live_stream_thinking";
          const prev = vault[key] || "";
          const next = mergeCapturedThinking(prev, mergedThinking);
          if (next.length > prev.length) {
            vault[key] = next;
            markLiveThoughtsCaptured();
          }
        }
        if (mergedText.length >= 2 || mergedThinking.length >= 2) {
          state.netTurnsBuffer.push({
            tsMs: Date.now(),
            role: "model",
            kind: mergedThinking && !mergedText ? "thinking" : "turn",
            text: mergedText.slice(0, 32000),
            thinking: mergedThinking.slice(0, MAX_THINKING_CHARS),
            tools: parsed.tools.slice(0, 12),
            source: isChunk ? "network_stream" : "network",
          });
          if (state.netTurnsBuffer.length > 20) state.netTurnsBuffer.shift();
          scheduleSync();
        }
      }
    } catch (_err) {
      // Never interfere with host page
    }
  }

  function installPassiveNetworkHooks() {
    const pageWin = typeof unsafeWindow !== "undefined" ? unsafeWindow : window;

    // 1. Passive streaming fetch wrapper (reads cloned ReadableStream live while AI Studio thinks!)
    if (typeof pageWin.fetch === "function" && !pageWin.__cavernFetchHooked) {
      const origFetch = pageWin.fetch.bind(pageWin);
      pageWin.__cavernFetchHooked = true;
      pageWin.fetch = function (input, init) {
        const urlStr = typeof input === "string" ? input : (input && input.url) || "";
        const method = (init && init.method) || (input && input.method) || "GET";
        const promise = origFetch(input, init);
        if (isInterestingNetworkUrl(urlStr)) {
          promise
            .then((resp) => {
              try {
                if (!resp || !resp.ok || typeof resp.clone !== "function") return;
                const ct = String(resp.headers && resp.headers.get ? resp.headers.get("content-type") || "" : "");
                if (!/(json|text|event-stream|protobuf|octet|javascript)/i.test(ct) && ct !== "") return;
                const cloned = resp.clone();
                if (cloned.body && typeof cloned.body.getReader === "function") {
                  const reader = cloned.body.getReader();
                  const streamDec = new TextDecoder();
                  let fullBuf = "";
                  const pump = () => {
                    reader
                      .read()
                      .then(({ done, value }) => {
                        if (value && value.byteLength > 0) {
                          const chunkTxt = streamDec.decode(value, { stream: !done });
                          if (fullBuf.length < MAX_NET_BODY_BYTES) {
                            fullBuf += chunkTxt;
                          }
                          if (chunkTxt.trim()) {
                            recordPassiveNetworkSample(method, urlStr, resp.status, ct, chunkTxt, true);
                          }
                        }
                        if (done) {
                          if (fullBuf.trim()) {
                            recordPassiveNetworkSample(method, urlStr, resp.status, ct, fullBuf, false);
                          }
                          return;
                        }
                        pump();
                      })
                      .catch(() => {});
                  };
                  pump();
                } else {
                  cloned
                    .text()
                    .then((txt) => {
                      if (txt && txt.length > 0) {
                        recordPassiveNetworkSample(method, urlStr, resp.status, ct, txt, false);
                      }
                    })
                    .catch(() => {});
                }
              } catch (_err) {
                // ignore
              }
            })
            .catch(() => {});
        }
        return promise;
      };
    }

    // 2. Passive streaming XHR wrapper (captures incremental progress chunks + final load)
    const XHR = pageWin.XMLHttpRequest;
    if (XHR && XHR.prototype && !XHR.prototype.__cavernXhrHooked) {
      XHR.prototype.__cavernXhrHooked = true;
      const origOpen = XHR.prototype.open;
      const origSend = XHR.prototype.send;
      XHR.prototype.open = function (method, url) {
        this.__cavernMeta = { method: String(method || "GET"), url: String(url || ""), lastLen: 0 };
        return origOpen.apply(this, arguments);
      };
      XHR.prototype.send = function () {
        const meta = this.__cavernMeta;
        if (meta && isInterestingNetworkUrl(meta.url)) {
          this.addEventListener("progress", () => {
            try {
              if (this.responseType === "" || this.responseType === "text") {
                const txt = String(this.responseText || "");
                if (txt.length > meta.lastLen) {
                  const delta = txt.slice(meta.lastLen);
                  meta.lastLen = txt.length;
                  const ct = this.getResponseHeader("content-type") || "";
                  if (delta.trim()) {
                    recordPassiveNetworkSample(meta.method, meta.url, this.status || 200, ct, delta, true);
                  }
                }
              }
            } catch (_err) {
              // ignore
            }
          });
          this.addEventListener("load", () => {
            try {
              if (this.responseType === "" || this.responseType === "text") {
                const ct = this.getResponseHeader("content-type") || "";
                const txt = String(this.responseText || "");
                if (txt) {
                  recordPassiveNetworkSample(meta.method, meta.url, this.status, ct, txt, false);
                }
              }
            } catch (_err) {
              // ignore
            }
          });
        }
        return origSend.apply(this, arguments);
      };
    }
  }

  // ==================== SYNC & X-RAY UPLOAD ====================

  function tryAutoSavePendingSecretInput() {
    if (!uiRefs || !uiRefs.inSecret) return;
    const rawSecret = String(uiRefs.inSecret.value || "").trim();
    if (!rawSecret) return;
    const rawUrl = String((uiRefs.inUrl && uiRefs.inUrl.value) || state.relayUrl || DEFAULT_RELAY_URL).trim();
    saveConfig(rawUrl, rawSecret, false);
    uiRefs.inSecret.value = "";
    state.uiConfigOpen = false;
  }

  async function uploadXrayNow() {
    try {
      tryAutoSavePendingSecretInput();
    } catch (cfgErr) {
      state.lastError = String(cfgErr && cfgErr.message ? cfgErr.message : cfgErr);
      state.status = "error";
      updateUi();
      return { ok: false, error: state.lastError };
    }
    if (!state.relayUrl || !state.pairSecret) {
      state.lastError = "Configure Relay URL & Pair Secret first.";
      state.status = "unconfigured";
      updateUi();
      return { ok: false, error: state.lastError };
    }
    state.status = "syncing";
    updateUi();
    try {
      harvestLiveDomThoughtsNow();
      const convId = extractConvIdFromUrl(window.location.href);
      const vaultStats = getConvVaultStats(convId);
      const domNodes = buildDomSkeleton(document.body || document.documentElement, 80);
      const report = buildXrayReport(window.location.href, state.netSamples, domNodes, vaultStats);
      const envelope = await encryptEnvelopeV4(state.pairSecret, "transcript:xray", report);
      const headers = await buildAuthHeaders();
      const res = await gmPostOrGet("POST", `${state.relayUrl}/v1/transcript/xray`, headers, {
        source: `tampermonkey/${SCRIPT_VERSION}`,
        schemaVersion: 2,
        envelope,
      });
      if (res.status >= 400 || !res.json || !res.json.ok) {
        throw new Error((res.json && res.json.error) || `HTTP ${res.status}`);
      }
      state.xrayUploadedUtc = res.json.updatedAtUtc || new Date().toISOString();
      state.xrayAutoSent = true;
      state.lastError = "";
      state.status = state.paused ? "paused" : "synced";
      updateUi();
      return { ok: true, bytes: res.json.bytes, report };
    } catch (err) {
      state.lastError = String(err && err.message ? err.message : err);
      state.status = "error";
      updateUi();
      return { ok: false, error: state.lastError };
    }
  }

  async function syncNow(forceAll = false, retryAfterHydrate = true) {
    if (state.paused || state.syncingNow) return;
    try {
      tryAutoSavePendingSecretInput();
    } catch (cfgErr) {
      state.lastError = String(cfgErr && cfgErr.message ? cfgErr.message : cfgErr);
      state.status = "error";
      updateUi();
      return;
    }
    if (!state.relayUrl || !state.pairSecret) {
      state.status = "unconfigured";
      updateUi();
      return;
    }
    if (!forceAll && isGalleryOrIndexPage(window.location.href)) {
      state.status = state.paused ? "paused" : "synced";
      updateUi();
      return;
    }
    state.syncingNow = true;
    state.status = "syncing";
    updateUi();

    try {
      const convId = extractConvIdFromUrl(window.location.href);
      await hydrateThoughtVaultFromCloud(convId, false);
      const vault = getConvThoughtVault(convId);
      const domTurns = extractDomTurns(document, vault);
      for (let i = domTurns.length - 1; i >= 0; i--) {
        if (domTurns[i].role === "model") {
          state.lastActiveModelEventId = domTurns[i].eventId;
          break;
        }
      }
      const combined = [...domTurns];

      // Attach any network-captured model turns/thoughts not yet matched in DOM
      while (state.netTurnsBuffer.length > 0) {
        const nt = state.netTurnsBuffer.shift();
        const nid = `net_${nt.tsMs.toString(36)}`;
        combined.push({
          eventId: nid,
          index: combined.length,
          role: nt.role,
          kind: nt.kind,
          text: nt.text,
          thinking: nt.thinking,
          tools: nt.tools || [],
          source: nt.source || "network",
        });
      }

      const eventsToSend = [];
      let thoughtDelta = 0;
      for (const turn of combined) {
        const mergedThinking = mergeCapturedThinking(vault[turn.eventId] || "", turn.thinking || "");
        if (mergedThinking) {
          vault[turn.eventId] = mergedThinking;
        }
        const cleanText = redactSecrets(turn.text || "", state.pairSecret);
        const cleanThinking = redactSecrets(mergedThinking || "", state.pairSecret);
        const cacheKey = `${convId}:${turn.eventId}`;
        const prevSentThinkingLen = state.sentThinkingLens.get(cacheKey) || 0;
        // Client-side collapse guard: never overwrite previously sent richer thinking with a shorter/collapsed payload
        if (prevSentThinkingLen > 0 && cleanThinking.length < prevSentThinkingLen) {
          continue;
        }
        const payload = {
          v: 1,
          convId,
          eventId: turn.eventId,
          index: turn.index,
          role: turn.role,
          kind: turn.kind,
          source: turn.source,
          text: cleanText,
          thinking: cleanThinking,
          tools: Array.isArray(turn.tools) ? turn.tools : [],
          tsMs: Date.now(),
        };
        const cHash = await sha256Hex(`${turn.role}|${turn.kind}|${cleanText}|${cleanThinking}`);
        if (!forceAll && state.sentHashes.get(cacheKey) === cHash) {
          continue;
        }
        const env = await encryptEnvelopeV4(state.pairSecret, `tr:${convId}:${turn.eventId}`, payload);
        eventsToSend.push({
          eventId: turn.eventId,
          kind: turn.kind,
          contentHash: cHash,
          tsMs: payload.tsMs,
          thinkingChars: cleanThinking.length,
          textChars: cleanText.length,
          replace: true,
          envelope: env,
          _cacheKey: cacheKey,
          _hasThinking: Boolean(cleanThinking),
        });
        if (cleanThinking) thoughtDelta += 1;
      }

      let totalSkippedDowngrades = 0;
      if (eventsToSend.length > 0) {
        const cleanTitle = redactSecrets(document.title || "AI Studio Chat", state.pairSecret).slice(0, 120);
        const metaPayload = {
          title: cleanTitle,
          urlPath: sanitizeUrlPath(window.location.href),
          capturedBy: `tampermonkey/${SCRIPT_VERSION}`,
          updatedAtUtc: new Date().toISOString(),
        };
        const metaEnvelope = await encryptEnvelopeV4(state.pairSecret, `tr:${convId}:meta`, metaPayload);
        const headers = await buildAuthHeaders();
        // Send in batches of <= 25 to stay well under Worker body limits
        for (let i = 0; i < eventsToSend.length; i += 25) {
          const batch = eventsToSend.slice(i, i + 25);
          const wireEvents = batch.map(({ _cacheKey, _hasThinking, ...rest }) => rest);
          const res = await gmPostOrGet("POST", `${state.relayUrl}/v1/transcript/append`, headers, {
            convId,
            metaEnvelope: i === 0 ? metaEnvelope : undefined,
            events: wireEvents,
          });
          if (res.status >= 400 || !res.json || !res.json.ok) {
            throw new Error((res.json && res.json.error) || `HTTP ${res.status}`);
          }
          totalSkippedDowngrades += Number(res.json.skippedDowngrades) || 0;
          for (const item of batch) {
            state.sentHashes.set(item._cacheKey, item.contentHash);
            const prevLen = state.sentThinkingLens.get(item._cacheKey) || 0;
            if (item.thinkingChars > prevLen) {
              state.sentThinkingLens.set(item._cacheKey, item.thinkingChars);
            }
          }
        }
        state.syncedTurns += eventsToSend.length;
        state.syncedThoughts += thoughtDelta;
        state.lastSyncUtc = new Date().toISOString();
      }
      state.vaultDirty = false;
      schedulePersistThoughtVault();

      // If Worker protected a richer cloud thought from another tab/reload, hydrate & re-merge once
      if (totalSkippedDowngrades > 0 && retryAfterHydrate) {
        state.syncingNow = false;
        await hydrateThoughtVaultFromCloud(convId, true);
        return await syncNow(true, false);
      }

      // Automatically send 1 sanitized Spike S2 X-Ray once per page session after SPA settles
      if (!state.xrayAutoSent && (state.netSamples.length > 0 || domTurns.length > 0)) {
        await uploadXrayNow();
      }

      state.lastError = "";
      state.status = state.paused ? "paused" : "synced";
    } catch (err) {
      state.lastError = String(err && err.message ? err.message : err);
      state.status = "error";
    } finally {
      state.syncingNow = false;
      updateUi();
    }
  }

  function scheduleSync() {
    if (state.paused) return;
    if (state.syncTimer) clearTimeout(state.syncTimer);
    state.syncTimer = setTimeout(() => {
      state.syncTimer = null;
      syncNow(false);
    }, DEBOUNCE_MS);
  }

  // ==================== SHADOW DOM FLOATING STATUS DOT + MINI PANEL ====================

  let uiRefs = null;

  function statusColor(st) {
    if (st === "synced") return "#10b981";
    if (st === "syncing") return "#f59e0b";
    if (st === "error") return "#ef4444";
    if (st === "paused") return "#6366f1";
    return "#f59e0b";
  }

  function applyStyles(el, stylesObj) {
    for (const [k, v] of Object.entries(stylesObj)) {
      el.style.setProperty(k, String(v), "important");
    }
    return el;
  }

  function makeEl(tag, stylesObj, text) {
    const el = document.createElement(tag);
    if (stylesObj) applyStyles(el, stylesObj);
    if (text !== undefined && text !== null) el.textContent = String(text);
    return el;
  }

  function promptQuickPairFallback() {
    try {
      const current = state.pairSecret ? `${state.pairSecret.slice(0, 6)}...${state.pairSecret.slice(-6)}` : "nao configurado";
      const val = window.prompt(
        `Cavernize AI Studio Mirror v${SCRIPT_VERSION}\nStatus: ${state.status} (secret: ${current})\n\nCole seu CAVERN_BRIDGE_PAIR_SECRET (64 hex) ou deixe em branco para rodar X-Ray + Sync agora:`,
        ""
      );
      if (val === null) return;
      const trimmed = String(val || "").trim();
      if (trimmed) {
        saveConfig(state.relayUrl || DEFAULT_RELAY_URL, trimmed, false);
      }
      if (state.pairSecret) {
        uploadXrayNow();
        syncNow(true);
      }
    } catch (_err) {
      // ignore
    }
  }

  function mountUi() {
    const rootTarget = document.body || document.documentElement;
    if (!rootTarget) return;
    if (uiRefs && uiRefs.host && uiRefs.host.isConnected) return;
    uiRefs = null;

    // 100% CSP-immune light-DOM construction (zero innerHTML, zero <style>, zero inline style attributes!)
    const host = makeEl("div", {
      position: "fixed", right: "10px", top: "56px", "z-index": "2147483647",
      display: "flex", "flex-direction": "column", "align-items": "flex-end", gap: "8px",
      "font-family": "system-ui, -apple-system, sans-serif", "pointer-events": "auto",
    });
    host.id = "cavern-tm-mirror-host";

    const dot = makeEl("button", {
      display: "inline-flex", "align-items": "center", gap: "6px", height: "30px", padding: "0 11px",
      "border-radius": "999px", background: "#0f172a", color: "#f8fafc", border: "1.5px solid #475569",
      cursor: "pointer", "box-shadow": "0 4px 14px rgba(0,0,0,0.65)", "font-size": "11.5px", "font-weight": "700", "line-height": "1",
    });
    dot.type = "button";
    const dotLed = makeEl("span", { width: "9px", height: "9px", "border-radius": "999px", background: "#f59e0b", display: "inline-block" });
    const dotTxt = makeEl("span", { color: "#f8fafc", "font-size": "11.5px" }, "Cavern");
    dot.appendChild(dotLed);
    dot.appendChild(dotTxt);

    const panel = makeEl("div", {
      display: "none", width: "290px", "max-width": "calc(100vw - 24px)", background: "#0f172a", color: "#e2e8f0",
      border: "1.5px solid #475569", "border-radius": "14px", padding: "12px",
      "box-shadow": "0 14px 36px rgba(0,0,0,0.75)", "font-size": "12px", "line-height": "1.4",
    });

    const hdr = makeEl("div", {
      display: "flex", "justify-content": "space-between", "align-items": "center",
      "margin-bottom": "6px", "font-weight": "700", "font-size": "12.5px", color: "#f8fafc",
    });
    hdr.appendChild(makeEl("span", null, "Cavernize E2E Mirror"));
    hdr.appendChild(makeEl("span", { "font-size": "10.5px", color: "#94a3b8" }, `v${SCRIPT_VERSION}`));
    panel.appendChild(hdr);

    const meta = makeEl("div", { color: "#cbd5e1", "font-size": "11px", "margin-bottom": "8px", "white-space": "pre-line", "word-break": "break-word" }, "Status: unconfigured");
    const err = makeEl("div", { color: "#fca5a5", "font-size": "11px", "margin-bottom": "8px", display: "none", "word-break": "break-word" }, "");
    panel.appendChild(meta);
    panel.appendChild(err);

    const btnStyle = {
      flex: "1", "min-width": "80px", background: "#334155", color: "#f8fafc", border: "1px solid #64748b",
      "border-radius": "8px", padding: "7px 9px", "font-size": "11.5px", cursor: "pointer", "font-weight": "600",
    };
    const priBtnStyle = { ...btnStyle, background: "#2563eb", border: "1px solid #60a5fa" };

    const row1 = makeEl("div", { display: "flex", gap: "6px", "margin-bottom": "6px" });
    const btnXray = makeEl("button", priBtnStyle, "Run X-Ray (S2)");
    btnXray.type = "button";
    const btnSync = makeEl("button", btnStyle, "Sync Now");
    btnSync.type = "button";
    row1.appendChild(btnXray);
    row1.appendChild(btnSync);
    panel.appendChild(row1);

    const row2 = makeEl("div", { display: "flex", gap: "6px", "margin-bottom": "6px" });
    const btnPause = makeEl("button", btnStyle, "Pause");
    btnPause.type = "button";
    const btnCfg = makeEl("button", btnStyle, "Configure");
    btnCfg.type = "button";
    row2.appendChild(btnPause);
    row2.appendChild(btnCfg);
    panel.appendChild(row2);

    const cfg = makeEl("div", { display: "none", "margin-top": "8px", "padding-top": "8px", "border-top": "1px solid #334155" });
    const lblStyle = { display: "block", color: "#94a3b8", "font-size": "10.5px", "margin-bottom": "3px" };
    const inStyle = {
      width: "100%", "box-sizing": "border-box", background: "#020617", color: "#f8fafc", border: "1px solid #475569",
      "border-radius": "7px", padding: "7px 8px", "font-size": "11.5px", "margin-bottom": "6px", "font-family": "ui-monospace, monospace",
    };

    cfg.appendChild(makeEl("label", lblStyle, "Pair Secret (64 hex CAVERN_BRIDGE_PAIR_SECRET):"));
    const inSecret = makeEl("input", inStyle);
    inSecret.type = "password";
    inSecret.placeholder = "Cole aqui seu CAVERN_BRIDGE_PAIR_SECRET";
    cfg.appendChild(inSecret);

    cfg.appendChild(makeEl("label", lblStyle, "Relay URL:"));
    const inUrl = makeEl("input", inStyle);
    inUrl.type = "text";
    inUrl.value = state.relayUrl || DEFAULT_RELAY_URL;
    cfg.appendChild(inUrl);

    const inJson = makeEl("textarea", { ...inStyle, display: "none" });
    cfg.appendChild(inJson);

    const btnSave = makeEl("button", { ...priBtnStyle, width: "100%" }, "Save & Test X-Ray");
    btnSave.type = "button";
    cfg.appendChild(btnSave);
    panel.appendChild(cfg);

    host.appendChild(dot);
    host.appendChild(panel);
    rootTarget.appendChild(host);

    uiRefs = { host, dot, dotLed, dotTxt, panel, meta, err, cfg, btnXray, btnSync, btnPause, btnCfg, btnSave, inJson, inUrl, inSecret };

    uiRefs.dot.addEventListener("click", () => {
      state.uiPanelOpen = !state.uiPanelOpen;
      if (state.uiPanelOpen && state.status === "unconfigured") {
        state.uiConfigOpen = true;
        uiRefs.inUrl.value = state.relayUrl || DEFAULT_RELAY_URL;
      }
      updateUi();
    });
    uiRefs.btnXray.addEventListener("click", () => { uploadXrayNow(); });
    uiRefs.btnSync.addEventListener("click", () => { syncNow(true); });
    uiRefs.btnPause.addEventListener("click", () => {
      state.paused = !state.paused;
      if (state.relayUrl && state.pairSecret) {
        try { saveConfig(state.relayUrl, state.pairSecret, state.paused); } catch (_err) { /* ignore */ }
      }
      updateUi();
    });
    uiRefs.btnCfg.addEventListener("click", () => {
      state.uiConfigOpen = !state.uiConfigOpen;
      if (state.uiConfigOpen) {
        uiRefs.inUrl.value = state.relayUrl || DEFAULT_RELAY_URL;
        uiRefs.inSecret.value = "";
      }
      updateUi();
    });
    uiRefs.btnSave.addEventListener("click", async () => {
      try {
        const u = uiRefs.inUrl.value.trim() || DEFAULT_RELAY_URL;
        let s = uiRefs.inSecret.value.trim();
        if (!s && state.pairSecret) s = state.pairSecret;
        await verifyPairSecretMatchesPublicProfile(s);
        saveConfig(u, s, false);
        uiRefs.inSecret.value = "";
        state.uiConfigOpen = false;
        updateUi();
        await uploadXrayNow();
        await syncNow(true);
      } catch (err) {
        state.lastError = String(err && err.message ? err.message : err);
        state.status = "error";
        updateUi();
      }
    });

    updateUi();
  }

  function updateUi() {
    if (!uiRefs) return;
    const isLiveRec = Date.now() < state.liveCapturingUntilMs && !state.paused;
    uiRefs.dotLed.style.setProperty("background", isLiveRec ? "#ef4444" : statusColor(state.status), "important");
    uiRefs.dotTxt.textContent =
      state.status === "unconfigured"
        ? "Cavern (Setup)"
        : isLiveRec
        ? "Cavern · Rec"
        : state.status === "synced"
        ? `Cavern (${state.syncedTurns})`
        : `Cavern (${state.status})`;
    uiRefs.panel.style.setProperty("display", state.uiPanelOpen ? "block" : "none", "important");
    uiRefs.cfg.style.setProperty("display", state.uiConfigOpen ? "block" : "none", "important");
    uiRefs.btnPause.textContent = state.paused ? "Resume" : "Pause";
    const convId = extractConvIdFromUrl(window.location.href);
    const vaultStats = getConvVaultStats(convId);
    const xrayLabel = state.xrayUploadedUtc ? "X-Ray OK" : "X-Ray pending";
    const recLabel = isLiveRec ? " · REC LIVE" : "";
    const keyPreview = state.pairSecret ? `${state.pairSecret.slice(0, 4)}...${state.pairSecret.slice(-4)}` : "none";
    uiRefs.meta.textContent =
      `Status: ${state.status}${recLabel} · ${xrayLabel} (key: ${keyPreview})\n` +
      `Conv: ${convId}\n` +
      `Vault: ${vaultStats.liveTurns} turns · ${vaultStats.liveChars} thought chars\n` +
      `Mirrored: ${state.syncedTurns} turns · ${state.syncedThoughts} thoughts · ${state.netSamples.length} net`;
    if (state.lastError) {
      uiRefs.err.style.setProperty("display", "block", "important");
      uiRefs.err.textContent = state.lastError;
    } else {
      uiRefs.err.style.setProperty("display", "none", "important");
      uiRefs.err.textContent = "";
    }
  }

  // ==================== BOOT ====================

  loadConfig();
  loadThoughtVaultFromStorage();
  installPassiveNetworkHooks();
  window.addEventListener("hashchange", () => {
    if (tryAutoPairFromUrlHash()) {
      updateUi();
      uploadXrayNow();
      syncNow(true);
    }
  });

  if (typeof GM_registerMenuCommand === "function") {
    GM_registerMenuCommand("Cavernize Mirror: Open Panel / Configure", () => {
      mountUi();
      state.uiPanelOpen = true;
      state.uiConfigOpen = true;
      updateUi();
      promptQuickPairFallback();
    });
    GM_registerMenuCommand("Cavernize Mirror: Run Sanitized X-Ray (Spike S2)", () => {
      mountUi();
      if (!state.pairSecret) { promptQuickPairFallback(); return; }
      uploadXrayNow();
    });
    GM_registerMenuCommand("Cavernize Mirror: Force Sync Now", () => {
      mountUi();
      if (!state.pairSecret) { promptQuickPairFallback(); return; }
      syncNow(true);
    });
  }

  function findThoughtAncestor(node) {
    let cur = node && node.nodeType === 1 ? node : (node && node.parentNode) || null;
    let depth = 0;
    while (cur && depth < 7) {
      if (elementMatchesThought(cur)) return cur;
      cur = cur.parentNode || null;
      depth++;
    }
    return null;
  }

  function startDomObserver() {
    mountUi();
    const target = document.body || document.documentElement;
    if (!target) return;
    const obs = new MutationObserver((mutations) => {
      if (!uiRefs || !uiRefs.host || !uiRefs.host.isConnected) {
        mountUi();
      }
      if (state.paused || !Array.isArray(mutations) || mutations.length === 0) return;
      const convId = extractConvIdFromUrl(window.location.href);
      const vault = getConvThoughtVault(convId);
      let sawExternalMutation = false;
      let capturedChars = 0;
      for (const m of mutations) {
        if (m.target && isInsideMirrorHost(m.target)) continue;
        sawExternalMutation = true;
        if (m.removedNodes && m.removedNodes.length > 0) {
          capturedChars += harvestThinkingFromNodes(m.removedNodes, state.lastActiveModelEventId, vault);
        }
        if (m.addedNodes && m.addedNodes.length > 0) {
          capturedChars += harvestThinkingFromNodes(m.addedNodes, state.lastActiveModelEventId, vault);
        }
        if (m.type === "characterData" && m.target) {
          const anc = findThoughtAncestor(m.target);
          if (anc) {
            capturedChars += harvestThinkingFromNodes([anc], state.lastActiveModelEventId, vault);
          }
        }
      }
      if (!sawExternalMutation) return;
      if (capturedChars > 0) {
        markLiveThoughtsCaptured();
      }
      scheduleLiveHarvest();
      scheduleSync();
    });
    obs.observe(target, { childList: true, subtree: true, characterData: true });
    // Continuous 1.5s watchdog ensures button stays mounted & harvests live thoughts even during quiet frames
    setInterval(() => {
      if (!uiRefs || !uiRefs.host || !uiRefs.host.isConnected) {
        mountUi();
      }
      if (!state.paused) {
        harvestLiveDomThoughtsNow();
      }
      if (state.liveCapturingUntilMs > 0 && Date.now() >= state.liveCapturingUntilMs) {
        state.liveCapturingUntilMs = 0;
        updateUi();
      }
    }, 1500);
    setTimeout(() => {
      mountUi();
      if (state.relayUrl && state.pairSecret && !state.paused) {
        harvestLiveDomThoughtsNow();
        uploadXrayNow();
        syncNow(false);
      }
    }, 2000);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", startDomObserver, { once: true });
  } else {
    startDomObserver();
  }
})();

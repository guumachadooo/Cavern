/* global chrome */
(function () {
  "use strict";

  const ALLOWED_DOMAIN_SUFFIXES = [
    "google.com",
    "aistudio.google.com",
    "accounts.google.com",
    "clients6.google.com",
    "apis.google.com",
    "google.com.br",
  ];

  const statusBox = document.getElementById("statusBox");
  const btnCopy = document.getElementById("btnCopySession");
  const btnOpenQuad = document.getElementById("btnOpenQuad");

  function setStatus(text, kind) {
    if (!statusBox) return;
    statusBox.textContent = String(text || "");
    statusBox.className = kind ? `status ${kind}` : "status";
  }

  function isAllowedGoogleCookieDomain(rawDomain) {
    const d = String(rawDomain || "").trim().toLowerCase().replace(/^\.+/, "");
    if (!d) return false;
    return ALLOWED_DOMAIN_SUFFIXES.some((sfx) => d === sfx || d.endsWith(`.${sfx}`));
  }

  function mapSameSite(raw) {
    const s = String(raw || "").toLowerCase();
    if (s === "no_restriction" || s === "none") return "None";
    if (s === "strict") return "Strict";
    if (s === "lax") return "Lax";
    return "";
  }

  async function copyTextSafe(text) {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
      try {
        await navigator.clipboard.writeText(text);
        return true;
      } catch (_err) {
        // Fallback below for mobile Edge popup focus restrictions
      }
    }
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.setAttribute("readonly", "readonly");
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.focus();
    ta.select();
    let ok = false;
    try {
      ok = document.execCommand("copy");
    } catch (_err) {
      ok = false;
    }
    document.body.removeChild(ta);
    return ok;
  }

  function getAllCookiesForQuery(query) {
    return new Promise((resolve) => {
      try {
        chrome.cookies.getAll(query, (list) => {
          if (chrome.runtime && chrome.runtime.lastError) {
            resolve([]);
            return;
          }
          resolve(Array.isArray(list) ? list : []);
        });
      } catch (_err) {
        resolve([]);
      }
    });
  }

  async function handleCopySession() {
    if (!btnCopy) return;
    btnCopy.disabled = true;
    setStatus("Lendo cookies de sessao do Google (incluindo HttpOnly e accounts.google.com)...", "");
    try {
      const queries = [
        { url: "https://aistudio.google.com/" },
        { url: "https://accounts.google.com/" },
        { url: "https://www.google.com/" },
        { url: "https://clients6.google.com/" },
        { url: "https://apis.google.com/" },
        { url: "https://www.google.com.br/" },
        { domain: "google.com" },
        { domain: "aistudio.google.com" },
        { domain: "accounts.google.com" },
        { domain: "clients6.google.com" },
        { domain: "apis.google.com" },
        { domain: "google.com.br" },
      ];
      const lists = await Promise.all(queries.map((q) => getAllCookiesForQuery(q)));
      const merged = lists.flat();
      const nowSec = Math.floor(Date.now() / 1000);
      const dedup = new Map();
      for (const c of merged) {
        if (!c || !c.name || !isAllowedGoogleCookieDomain(c.domain)) continue;
        const exp = typeof c.expirationDate === "number" ? Math.floor(c.expirationDate) : null;
        if (exp !== null && exp > 0 && exp <= nowSec) continue;
        const key = `${c.domain}|${c.path || "/"}|${c.name}`;
        const existing = dedup.get(key);
        if (!existing || (!existing.value && c.value)) {
          dedup.set(key, {
            name: String(c.name),
            value: String(c.value || ""),
            domain: String(c.domain || ""),
            path: String(c.path || "/"),
            secure: Boolean(c.secure),
            httpOnly: Boolean(c.httpOnly),
            hostOnly: Boolean(c.hostOnly),
            sameSite: mapSameSite(c.sameSite),
            expirationDate: exp,
          });
        }
      }
      const cookies = Array.from(dedup.values());
      if (cookies.length === 0) {
        setStatus("Nenhum cookie do Google encontrado. Abra aistudio.google.com neste perfil primeiro.", "err");
        return;
      }
      const hasGoogleSid = cookies.some((c) => /^(?:SID|HSID|SSID|__Secure-1PSID|__Secure-3PSID)$/i.test(c.name));
      const hasAccountsAuth = cookies.some(
        (c) =>
          /^(?:LSID|__Host-1PLSID|__Host-3PLSID|__Host-GAPS|ACCOUNT_CHOOSER)$/i.test(c.name) ||
          String(c.domain || "").toLowerCase().replace(/^\.+/, "") === "accounts.google.com"
      );
      const hasAiStudioAuth = cookies.some((c) => /^(?:OSID|__Secure-OSID)$/i.test(c.name));
      const hasAuth = hasGoogleSid || hasAccountsAuth || hasAiStudioAuth;
      const bundle = {
        format: "cavern_cookie_bundle_v1",
        exportedAtUtc: new Date().toISOString(),
        source: "cavern-edge-unframe-ext/1.0.2",
        cookieCount: cookies.length,
        hasAuth,
        hasGoogleSid,
        hasAccountsAuth,
        hasAiStudioAuth,
        cookies,
      };
      const copied = await copyTextSafe(JSON.stringify(bundle));
      if (!copied) {
        setStatus("Nao foi possivel acessar a area de transferencia neste popup.", "err");
        return;
      }
      let authNote = "sessao Google completa (SID+LSID OK)";
      if (!hasAuth) {
        authNote = "aviso: faca login no AI Studio antes";
      } else if (!hasAccountsAuth) {
        authNote = "aviso: faltou cookie de accounts.google.com (use Login Google no OmniAgent se voltar ao login)";
      }
      setStatus(`Copiado! ${cookies.length} cookies (${authNote}). Abra o OmniAgent -> Quad 2x2 -> Colar Sessao.`, hasAccountsAuth ? "ok" : "");
    } catch (err) {
      setStatus(`Erro: ${err && err.message ? err.message : String(err)}`, "err");
    } finally {
      btnCopy.disabled = false;
    }
  }

  function handleOpenQuad() {
    const targetUrl = "https://aistudio.google.com/apps?cavern_quad_host=1&cavern_direct=1";
    try {
      chrome.tabs.create({ url: targetUrl, active: true });
    } catch (_err) {
      window.open(targetUrl, "_blank");
    }
  }

  if (btnCopy) btnCopy.addEventListener("click", handleCopySession);
  if (btnOpenQuad) btnOpenQuad.addEventListener("click", handleOpenQuad);
})();

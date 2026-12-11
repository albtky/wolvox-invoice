"use strict";
// Telefonla QR ile giriş: telefondaki onay sayfası (qr.php?t=…). Oturumu açık kullanıcı, bilgisayarın giriş ekranındaki
// 2 haneli numarayı seçerek o bilgisayarda kendi hesabıyla oturum açılmasını onaylar. Yanlış numara isteği iptal eder.
(() => {
  const $ = (id) => document.getElementById(id);
  const meta = (name, def) => document.querySelector(`meta[name="${name}"]`)?.content || def;
  const API = meta("kf-api", "/web/api"), HOME = meta("kf-home", "./"), LOGIN = meta("kf-login", "login.html");
  const apiUrl = (route) => API.endsWith("=") ? API + encodeURIComponent(route) : API + route;
  const token = new URLSearchParams(location.search).get("t") || "";
  let csrf = null, tick = null, done = false;

  $("qa-home").href = HOME;

  function finish(kind, message) {
    done = true;
    clearInterval(tick);
    $("qa-pick").hidden = true;
    $("qa-reject").hidden = true;
    $("qa-warn").hidden = true;
    $("qa-sub").hidden = true;
    $("qa-error").hidden = kind !== "error";
    $("qa-ok").hidden = kind !== "ok";
    $(kind === "ok" ? "qa-ok" : "qa-error").textContent = message;
    $("qa-home").hidden = false;
    history.replaceState(null, "", location.pathname);   // tek kullanımlık belirteç adres çubuğunda / geçmişte kalmasın
  }

  /** Kullanıcıya gösterilecek kısa tarayıcı / işletim sistemi adı. */
  function browserName(ua) {
    const b = /Edg\//.test(ua) ? "Edge" : /OPR\//.test(ua) ? "Opera" : /Firefox\//.test(ua) ? "Firefox"
      : /Chrome\//.test(ua) ? "Chrome" : /Safari\//.test(ua) ? "Safari" : "";
    const os = /Windows/.test(ua) ? "Windows" : /Android/.test(ua) ? "Android" : /iPhone|iPad/.test(ua) ? "iOS"
      : /Mac OS X/.test(ua) ? "macOS" : /Linux/.test(ua) ? "Linux" : "";
    return [b, os].filter(Boolean).join(" · ") || (ua ? ua.slice(0, 80) : "bilinmiyor");
  }

  async function getCsrf() {
    const r = await fetch(apiUrl("/csrf"), { credentials: "same-origin" });
    csrf = (await r.json()).token;
  }

  async function post(route, body) {
    if (!csrf) await getCsrf();
    const r = await fetch(apiUrl(route), {
      method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": csrf }, body: JSON.stringify(body),
    });
    const j = await r.json().catch(() => ({}));
    return { r, j };
  }

  const loginAgain = () => location.replace(LOGIN + "?qr=" + encodeURIComponent(token));

  async function approve(code, btn) {
    for (const b of document.querySelectorAll("#qa-choices button")) b.disabled = true;
    btn.classList.add("btn-primary");
    try {
      const { r, j } = await post("/qr/approve", { t: token, code });
      if (r.status === 401) { loginAgain(); return; }
      if (r.ok && j.ok) { finish("ok", "Onaylandı. Bilgisayarda oturumunuz birkaç saniye içinde açılır; bu sayfayı kapatabilirsiniz."); return; }
      finish("error", (j.errors && j.errors[0]) || "Giriş onaylanamadı.");
    } catch {
      finish("error", "Sunucuya ulaşılamadı. Bilgisayarda yeni QR kodu açıp tekrar deneyin.");
    }
  }

  $("qa-reject").addEventListener("click", async () => {
    $("qa-reject").disabled = true;
    try { await post("/qr/reject", { t: token }); } catch { /* süre zaten dolacak */ }
    finish("ok", "Giriş isteği reddedildi; bilgisayarda oturum açılmadı.");
  });

  async function load() {
    if (!/^[A-Za-z0-9_-]{43}$/.test(token)) { finish("error", "QR kodu geçersiz. Bilgisayardaki giriş ekranında yeni QR kodu açıp tekrar okutun."); return; }
    let r, j;
    try {
      const url = apiUrl("/qr/info");
      r = await fetch(url + (url.includes("?") ? "&" : "?") + "t=" + encodeURIComponent(token), { credentials: "same-origin" });
      j = await r.json().catch(() => ({}));
    } catch {
      finish("error", "Sunucuya ulaşılamadı.");
      return;
    }
    if (r.status === 401) { loginAgain(); return; }
    if (!r.ok) { finish("error", (j.errors && j.errors[0]) || "Giriş isteği bulunamadı."); return; }

    $("qa-sub").textContent = "Bir bilgisayar sizin hesabınızla oturum açmak istiyor. Bu siz misiniz?";
    $("qa-user").textContent = j.display_name ? j.display_name + " (" + j.username + ")" : j.username;
    $("qa-ip").textContent = j.ip || "bilinmiyor";
    $("qa-ua").textContent = browserName(j.user_agent || "");
    const until = Date.now() + (j.expires_in || 0) * 1000;
    const update = () => {
      if (done) return;
      const left = Math.ceil((until - Date.now()) / 1000);
      if (left <= 0) { finish("error", "Bu QR kodunun süresi doldu. Bilgisayarda yeni QR kodu açıp tekrar okutun."); return; }
      $("qa-left").textContent = left + " sn";
    };
    update();
    tick = setInterval(update, 1000);

    const box = $("qa-choices");
    box.replaceChildren();
    for (const c of j.choices || []) {
      const b = document.createElement("button");
      b.type = "button";
      b.className = "btn btn-ghost";
      b.textContent = c;
      b.addEventListener("click", () => approve(c, b));
      box.append(b);
    }
    $("qa-request").hidden = false;
    $("qa-pick").hidden = false;
    $("qa-warn").hidden = false;
    $("qa-reject").hidden = false;
  }

  load();
})();

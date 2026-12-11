"use strict";
(() => {
  const $ = (id) => document.getElementById(id);
  const form = $("login-form");
  const err = $("login-error");
  const btn = $("login-btn");
  const otpBoxes = [...document.querySelectorAll("#otp-boxes .otp-box")];

  function syncOtp() {
    let val = "";
    for (const b of otpBoxes) {
      const d = b.value.replace(/\D/g, "").slice(0, 1);
      b.value = d;
      b.classList.toggle("filled", d !== "");
      val += d;
    }
    $("code").value = val;
    return val;
  }

  function clearOtp() {
    for (const b of otpBoxes) { b.value = ""; b.classList.remove("filled"); }
    $("code").value = "";
  }

  function focusOtp() {
    const empty = otpBoxes.find((b) => !b.value) || otpBoxes[0];
    if (empty) empty.focus();
  }

  function fillOtpFrom(startIdx, raw) {
    const digits = String(raw || "").replace(/\D/g, "");
    if (!digits) return;
    const base = digits.length >= otpBoxes.length ? 0 : startIdx;
    for (let i = 0; i < digits.length && base + i < otpBoxes.length; i++) {
      otpBoxes[base + i].value = digits[i];
    }
    syncOtp();
    const nextIdx = Math.min(otpBoxes.length - 1, base + digits.length);
    otpBoxes[nextIdx]?.focus();
  }

  otpBoxes.forEach((box, idx) => {
    box.addEventListener("focus", () => box.select());
    box.addEventListener("input", () => {
      const digits = box.value.replace(/\D/g, "");
      if (digits.length > 1) {
        fillOtpFrom(idx, digits);
        return;
      }
      box.value = digits;
      syncOtp();
      if (digits && idx < otpBoxes.length - 1) otpBoxes[idx + 1].focus();
    });
    box.addEventListener("keydown", (e) => {
      if (e.key === "Backspace" && !box.value && idx > 0) {
        e.preventDefault();
        otpBoxes[idx - 1].value = "";
        syncOtp();
        otpBoxes[idx - 1].focus();
      } else if (e.key === "ArrowLeft" && idx > 0) {
        e.preventDefault();
        otpBoxes[idx - 1].focus();
      } else if (e.key === "ArrowRight" && idx < otpBoxes.length - 1) {
        e.preventDefault();
        otpBoxes[idx + 1].focus();
      }
    });
    box.addEventListener("paste", (e) => {
      e.preventDefault();
      const text = (e.clipboardData || window.clipboardData)?.getData("text") || "";
      fillOtpFrom(idx, text);
    });
  });
  let csrf = null;
  let method = "totp";       // "totp" (Authenticator) | "whatsapp" | "email" (tek kullanımlık kod)
  // Tek kullanımlık kod kanalları: gönderim ucu ve ekran metinleri
  const CHANNELS = {
    whatsapp: { route: "/login/whatsapp", send: "Kodu WhatsApp'a gönder", hint: "Kodu WhatsApp'a gönderin; gelen 6 haneli kodu yazın.", target: (j) => j.phone + " numarasına" },
    email: { route: "/login/email", send: "Kodu e-postaya gönder", hint: "Kodu e-posta adresinize gönderin; gelen 6 haneli kodu yazın.", target: (j) => j.email + " adresine" },
  };
  let resendTimer = null;
  // İki adım: 1) kullanıcı adı + şifre → "Devam" 2) doğrulama kodu → "Giriş yap". Sunucu hepsini son adımda tek seferde doğrular
  // (ilk adımda sunucuya gidilmez: şifrenin doğruluğu koddan önce açığa çıkmaz, kodsuz deneme hatalı giriş sayılmaz).
  let step = 1;
  let needCode = true;       // sunucu 2FA istemiyorsa (/csrf → totp:false) kod adımı atlanır

  // Sunucu adresleri sayfadaki <meta> etiketlerinden (.NET "web/api", PHP "api.php?r=")
  const meta = (name, def) => document.querySelector(`meta[name="${name}"]`)?.content || def;
  const API = meta("kf-api", "/web/api"), HOME = meta("kf-home", "/");
  const apiUrl = (route) => API.endsWith("=") ? API + encodeURIComponent(route) : API + route;
  // Telefonla QR girişi: onay sayfası (PHP qr.php; .NET'te boş → özellik kapalı). Telefon QR'ı okutup oturumu kapalıysa buraya
  // login.php?qr=<belirteç> ile gelir: girişten sonra ana sayfa yerine onay sayfasına döner.
  const QR_PAGE = meta("kf-qr", "");
  const QR_TOKEN = /^[A-Za-z0-9_-]{43}$/;
  const qrParam = new URLSearchParams(location.search).get("qr");
  const AFTER_LOGIN = QR_PAGE && qrParam && QR_TOKEN.test(qrParam) ? QR_PAGE + "?t=" + encodeURIComponent(qrParam) : HOME;
  let qrEnabled = false;
  const SUB_TEXT = AFTER_LOGIN !== HOME
    ? "Bilgisayardaki girişi onaylamak için önce bu telefonda oturum açın."
    : "Hesabınız ve doğrulama kodunuzla devam edin.";
  if (AFTER_LOGIN !== HOME && $("login-sub")) $("login-sub").textContent = SUB_TEXT;

  async function token() {
    const r = await fetch(apiUrl("/csrf"), { credentials: "same-origin" });
    const j = await r.json();
    csrf = j.token;
    // WhatsApp / e-posta ile kod yalnızca sunucu açık bildirirse (PHP: WHATSAPP_API_URL, MAIL_FROM); .NET'te hiç görünmez
    const wa = j.whatsapp === true, mail = j.email === true;
    document.querySelector('#code-method [data-m="whatsapp"]').hidden = !wa;
    document.querySelector('#code-method [data-m="email"]').hidden = !mail;
    $("code-method").hidden = !wa && !mail;
    needCode = j.totp !== false;   // eski sunucu bildirmez → kod adımı gösterilir
    if (!needCode) $("login-btn").textContent = "Giriş yap";
    // Sıra: E-posta, WhatsApp, Authenticator; açık olan ilk kanal varsayılan (kod 2. adıma geçince kendiliğinden gönderilir)
    if (mail) setMethod("email"); else if (wa) setMethod("whatsapp");
    // QR ile giriş seçeneği: sunucu açıksa ve bu sayfa telefonun QR onayı için açılmadıysa
    qrEnabled = j.qr === true && !!QR_PAGE && AFTER_LOGIN === HOME;
    $("qr-alt").hidden = !qrEnabled || step !== 1;
  }

  function setStep(n) {
    step = n;
    const second = n === 2;
    $("field-username").hidden = second;
    $("field-password").hidden = second;
    $("step-code").hidden = !second;
    $("login-back").hidden = !second;
    for (const id of ["username", "password"]) $(id).readOnly = second;
    const sub = $("login-sub");
    if (sub) sub.textContent = second ? ($("username").value.trim() + " hesabı için doğrulama kodunu girin.") : SUB_TEXT;
    $("login-btn").textContent = second || !needCode ? "Giriş yap" : "Devam";
    $("qr-alt").hidden = !qrEnabled || second;
    if (second) {
      if (CHANNELS[method]) sendCode(); else focusOtp();
    } else {
      clearOtp();
      $("wa-status").textContent = "";
      clearInterval(resendTimer);
      for (const k of Object.keys(sent)) delete sent[k];   // geri dönüp yeniden girilirse kod yeniden gönderilir
    }
  }

  $("login-back").addEventListener("click", () => { err.hidden = true; setStep(1); $("password").focus(); });

  function showError(msg) { err.textContent = msg; err.hidden = false; }

  async function post(route, body) {
    if (!csrf) await token();
    const r = await fetch(apiUrl(route), {
      method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": csrf }, body: JSON.stringify(body),
    });
    const j = await r.json().catch(() => ({}));
    if (j.error_code === "CSRF") csrf = null;
    return { r, j };
  }

  // Kanal başına son gönderim: aynı kanala dönülünce süre dolmadan yeniden gönderilmez (sunucu da bekleme uygular)
  const sent = {};   // { email: { until: epoch ms, msg: string } }

  function setMethod(m) {
    method = m;
    for (const b of document.querySelectorAll("#code-method button")) b.classList.toggle("active", b.dataset.m === m);
    const ch = CHANNELS[m];
    $("wa-row").hidden = !ch;
    $("code-hint").textContent = ch ? ch.hint : "Authenticator uygulamasındaki 6 haneli kod";
    clearInterval(resendTimer);
    $("wa-send").hidden = true;
    $("wa-status").textContent = "";
    clearOtp();
    err.hidden = true;
    if (ch && step === 2) {
      const s = sent[m];
      if (s && s.until > Date.now()) cooldown(Math.ceil((s.until - Date.now()) / 1000), s.msg);   // süre dolmadı: yeniden gönderme
      else sendCode();                                                                           // kanala basınca kod kendiliğinden gönderilir
    } else if (step === 2) focusOtp();
  }

  // Gönderim sonrası: geri sayım metni; süre bitince "Kodu yeniden gönder" düğmesi çıkar
  function cooldown(seconds, msg) {
    const b = $("wa-send");
    clearInterval(resendTimer);
    b.hidden = true;
    let left = seconds;
    const tick = () => {
      if (left <= 0) { clearInterval(resendTimer); $("wa-status").textContent = msg + " Gelmediyse tekrar gönderebilirsiniz."; b.textContent = CHANNELS[method].send; b.hidden = false; b.disabled = false; return; }
      $("wa-status").textContent = msg + " Yeniden gönderme: " + left-- + " sn.";
    };
    tick();
    resendTimer = setInterval(tick, 1000);
  }

  async function sendCode() {
    err.hidden = true;
    const username = $("username").value.trim(), password = $("password").value;
    if (!username || !password) { showError("Önce kullanıcı adı ve şifreyi girin."); return; }
    const ch = CHANNELS[method], m = method;
    if (!ch) return;
    const b = $("wa-send");
    b.hidden = true;
    clearInterval(resendTimer);
    $("wa-status").textContent = "Kod gönderiliyor…";
    try {
      const { r, j } = await post(ch.route, { username, password });
      if (m !== method) return;   // gönderim sürerken başka kanala geçildi
      if (r.ok && j.sent) {
        const msg = "Kod " + ch.target(j) + " gönderildi (" + Math.round((j.expires_in || 300) / 60) + " dk geçerli).";
        const wait = j.resend_in || 60;
        sent[m] = { until: Date.now() + wait * 1000, msg };
        cooldown(wait, msg);
        focusOtp();
        return;
      }
      $("wa-status").textContent = "";
      showError((j.errors && j.errors[0]) || (r.status === 429 ? "Çok fazla deneme. Biraz sonra tekrar deneyin." : "Kod gönderilemedi."));
      if (r.status === 401) { $("password").value = ""; setStep(1); $("password").focus(); return; }
      b.textContent = ch.send; b.hidden = false; b.disabled = false;   // otomatik gönderim başarısızsa elle yeniden denenebilir
    } catch {
      if (m !== method) return;
      $("wa-status").textContent = "";
      showError("Sunucuya ulaşılamadı.");
      b.textContent = ch.send; b.hidden = false; b.disabled = false;
    }
  }

  $("wa-send").addEventListener("click", sendCode);
  for (const b of document.querySelectorAll("#code-method button")) b.addEventListener("click", () => setMethod(b.dataset.m));

  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    err.hidden = true;
    if (step === 1) {
      if (!$("username").value.trim() || !$("password").value) {
        showError("Kullanıcı adı ve şifreyi girin.");
        ($("username").value.trim() ? $("password") : $("username")).focus();
        return;
      }
      if (!csrf) await token().catch(() => {});
      if (needCode) { setStep(2); return; }
    } else if (!/^\d{6}$/.test(syncOtp())) {
      showError("6 haneli doğrulama kodunu eksiksiz girin.");
      focusOtp();
      return;
    }
    btn.disabled = true;
    try {
      const body = {
        username: $("username").value.trim(),
        password: $("password").value,
        code: $("code").value.trim() || null,
      };
      if (method !== "totp") body.method = method;   // .NET girişi yöntem alanını bilmez; yalnızca WhatsApp / e-postada gönderilir
      const { r, j } = await post("/login", body);
      if (r.ok) { location.replace(AFTER_LOGIN); return; }
      if (r.status === 429) showError("Çok fazla deneme. Birkaç dakika sonra tekrar deneyin.");
      else showError((j.errors && j.errors[0]) || "Giriş başarısız.");
      // Hangi alanın hatalı olduğu söylenmez: şifre ve kod yeniden istenir
      $("password").value = "";
      setStep(1);
      $("password").focus();
    } catch {
      showError("Sunucuya ulaşılamadı.");
    } finally {
      btn.disabled = false;
    }
  });

  // ----- Telefonla QR okutarak giriş -----
  // Bilgisayar bir istek açar (QR + 2 haneli numara), telefondaki oturum onaylar, bu sayfa yoklayıp onayı görünce ana sayfaya geçer.
  const SVG_NS = "http://www.w3.org/2000/svg";
  let qrPollTimer = null, qrTickTimer = null, qrRun = 0;

  function qrSvg(text) {
    const qr = qrcode(0, "M");
    qr.addData(text, "Byte");
    qr.make();
    const n = qr.getModuleCount(), margin = 4, size = n + margin * 2;
    let path = "";
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) if (qr.isDark(y, x)) path += "M" + (x + margin) + " " + (y + margin) + "h1v1h-1z";
    const svg = document.createElementNS(SVG_NS, "svg");
    svg.setAttribute("viewBox", "0 0 " + size + " " + size);
    svg.setAttribute("class", "qr-svg");
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", "Giriş QR kodu");
    svg.setAttribute("shape-rendering", "crispEdges");
    const bg = document.createElementNS(SVG_NS, "rect");
    for (const [k, v] of [["width", size], ["height", size], ["fill", "#ffffff"]]) bg.setAttribute(k, v);
    const dark = document.createElementNS(SVG_NS, "path");
    dark.setAttribute("d", path); dark.setAttribute("fill", "#000000");
    svg.append(bg, dark);
    return svg;
  }

  function qrStop() {
    qrRun++;   // süren yoklama yanıtları yok sayılır
    clearTimeout(qrPollTimer);
    clearInterval(qrTickTimer);
  }

  function qrShowPanel(show) {
    $("qr-panel").hidden = !show;
    form.hidden = show;
    $("qr-alt").hidden = show || !qrEnabled;
    const sub = $("login-sub");
    if (sub) sub.textContent = show ? "Telefonunuzla QR kodu okutarak bu bilgisayarda oturum açın." : SUB_TEXT;
    if (!show) { qrStop(); $("qr-frame").replaceChildren(); }
  }

  function qrEnd(message, isError) {
    qrStop();
    $("qr-frame").classList.add("expired");
    $("qr-code").textContent = "--";
    $("qr-status").textContent = isError ? "" : message;
    $("qr-error").textContent = message;
    $("qr-error").hidden = !isError;
    $("qr-refresh").hidden = false;
    $("qr-refresh").focus();
  }

  async function qrStart() {
    qrStop();
    const run = qrRun;
    qrShowPanel(true);
    $("qr-error").hidden = true;
    $("qr-refresh").hidden = true;
    $("qr-frame").classList.remove("expired");
    $("qr-frame").replaceChildren();
    $("qr-code").textContent = "--";
    $("qr-status").textContent = "QR kodu hazırlanıyor…";
    let res;
    try { res = await post("/login/qr/start", {}); } catch { res = null; }
    if (run !== qrRun) return;
    if (!res || !res.r.ok || !res.j.url) {
      qrEnd((res && res.j.errors && res.j.errors[0]) || "QR kodu hazırlanamadı; sunucuya ulaşılamadı.", true);
      return;
    }
    const j = res.j;
    try { $("qr-frame").replaceChildren(qrSvg(j.url)); } catch { qrEnd("QR kodu çizilemedi.", true); return; }
    $("qr-code").textContent = j.code;
    const until = Date.now() + (j.expires_in || 120) * 1000;
    const tick = () => {
      const left = Math.ceil((until - Date.now()) / 1000);
      if (left <= 0) { qrEnd("QR kodunun süresi doldu. Yeni kod alabilirsiniz.", false); return; }
      $("qr-status").textContent = "Telefonun onayı bekleniyor… (" + left + " sn)";
    };
    tick();
    qrTickTimer = setInterval(tick, 1000);
    const every = Math.max(1, j.poll_every || 2) * 1000;
    const poll = async () => {
      let r2;
      try { r2 = await post("/login/qr/poll", {}); } catch { r2 = null; }
      if (run !== qrRun) return;
      const st = r2 && r2.r.ok ? r2.j.status : null;
      if (st === "approved") {
        qrStop();
        $("qr-status").textContent = "Onaylandı, oturum açılıyor…";
        location.replace(HOME);
        return;
      }
      if (st === "rejected") { qrEnd("Giriş isteği telefonda reddedildi ya da yanlış numara seçildi.", true); return; }
      if (st === "expired") { qrEnd("QR kodunun süresi doldu. Yeni kod alabilirsiniz.", false); return; }
      qrPollTimer = setTimeout(poll, st === "pending" ? every : every * 2);   // ağ hatası / sınır: biraz daha seyrek dene
    };
    qrPollTimer = setTimeout(poll, every);
  }

  $("qr-open").addEventListener("click", () => { err.hidden = true; qrStart(); });
  $("qr-refresh").addEventListener("click", qrStart);
  $("qr-close").addEventListener("click", () => { qrShowPanel(false); $("username").focus(); });

  token().catch(() => {});
})();

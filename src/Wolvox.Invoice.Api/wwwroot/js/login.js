"use strict";
(() => {
  const form = document.getElementById("login-form");
  const err = document.getElementById("login-error");
  const btn = document.getElementById("login-btn");
  let csrf = null;

  // Sunucu adresleri sayfadaki <meta> etiketlerinden (.NET "web/api", PHP "api.php?r=")
  const meta = (name, def) => document.querySelector(`meta[name="${name}"]`)?.content || def;
  const API = meta("kf-api", "/web/api"), HOME = meta("kf-home", "/");
  const apiUrl = (route) => API.endsWith("=") ? API + encodeURIComponent(route) : API + route;

  async function token() {
    const r = await fetch(apiUrl("/csrf"), { credentials: "same-origin" });
    csrf = (await r.json()).token;
  }

  function showError(msg) { err.textContent = msg; err.hidden = false; }

  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    err.hidden = true;
    btn.disabled = true;
    try {
      if (!csrf) await token();
      const body = JSON.stringify({
        username: document.getElementById("username").value.trim(),
        password: document.getElementById("password").value,
        code: document.getElementById("code").value.trim() || null,
      });
      const r = await fetch(apiUrl("/login"), {
        method: "POST", credentials: "same-origin",
        headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": csrf }, body,
      });
      if (r.ok) { location.replace(HOME); return; }
      if (r.status === 429) showError("Çok fazla deneme. Birkaç dakika sonra tekrar deneyin.");
      else {
        const j = await r.json().catch(() => ({}));
        showError((j.errors && j.errors[0]) || "Giriş başarısız.");
        if (j.error_code === "CSRF") csrf = null;
      }
      document.getElementById("password").value = "";
      document.getElementById("code").value = "";
    } catch {
      showError("Sunucuya ulaşılamadı.");
    } finally {
      btn.disabled = false;
    }
  });

  token().catch(() => {});
})();

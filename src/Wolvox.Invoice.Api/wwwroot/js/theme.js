/* Kolay Fatura — tema: sayfa boyanmadan önce kayıtlı temayı uygular (<head> içinde, eşzamanlı yüklenir; yanıp sönme olmasın).
   Seçim tarayıcıda "kf-theme" anahtarında saklanır (Ayarlar → Görünüm). Varsayılan MİLA tema: kayıt yoksa ya da depolama
   kapalıysa Mila; açıkça "soft" veya "classic" kaydedilmişse o tema uygulanır. */
(function () {
  var saved = null;
  try { saved = localStorage.getItem("kf-theme"); } catch (e) { /* gizli pencere / depolama kapalı: varsayılan Mila */ }
  if (saved === "classic") return;
  document.documentElement.setAttribute("data-theme", saved === "soft" ? "soft" : "mila");
})();

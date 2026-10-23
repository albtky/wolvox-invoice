/* Kolay Fatura — tema: sayfa boyanmadan önce kayıtlı temayı uygular (<head> içinde, eşzamanlı yüklenir; yanıp sönme olmasın).
   Seçim tarayıcıda "kf-theme" anahtarında saklanır (Ayarlar → Görünüm). Bilinmeyen/boş değer: Klasik tema. */
(function () {
  try {
    if (localStorage.getItem("kf-theme") === "soft") document.documentElement.setAttribute("data-theme", "soft");
  } catch (e) { /* gizli pencere / depolama kapalı: Klasik */ }
})();

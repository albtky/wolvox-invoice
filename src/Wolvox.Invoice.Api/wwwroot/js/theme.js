/* Kolay Fatura — tema: sayfa boyanmadan önce kayıtlı temayı uygular (<head> içinde, eşzamanlı yüklenir; yanıp sönme olmasın).
   Seçim tarayıcıda "kf-theme" anahtarında saklanır (Ayarlar → Görünüm). Varsayılan SOFT tema (kullanıcı kararı 2026-10-25): kayıt yoksa ya da depolama
   kapalıysa Soft; yalnızca açıkça "classic" kaydedilmişse Klasik. */
(function () {
  var classic = false;
  try { classic = localStorage.getItem("kf-theme") === "classic"; } catch (e) { /* gizli pencere / depolama kapalı: varsayılan Soft */ }
  if (!classic) document.documentElement.setAttribute("data-theme", "soft");
})();

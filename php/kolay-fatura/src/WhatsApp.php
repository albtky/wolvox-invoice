<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * WhatsApp ile giriş kodu gönderimi (sağlayıcı: POST <WHATSAPP_API_URL>, Bearer token, JSON {deviceId, to, text}).
 * Token ve telefon numarası günlüğe yazılmaz. TLS sertifikası doğrulanır.
 */
final class WhatsApp
{
    public const CODE_TTL_SECONDS = 300;

    public function __construct(private readonly Config $config)
    {
    }

    /**
     * Numarayı sağlayıcının biçimine çevirir: yalnızca rakam, ülke koduyla (TR: 905xxxxxxxxx).
     * "0532 …", "532 …", "+90 532 …", "0090 532 …" kabul edilir. Geçersizse null.
     */
    public static function normalizePhone(string $raw): ?string
    {
        $d = preg_replace('/\D+/', '', $raw) ?? '';
        if (str_starts_with($d, '00')) {
            $d = substr($d, 2);
        }
        if (strlen($d) === 11 && $d[0] === '0') {
            $d = '9' . $d;                 // 05321234567 → 905321234567
        } elseif (strlen($d) === 10 && $d[0] === '5') {
            $d = '90' . $d;                // 5321234567 → 905321234567
        }
        if (str_starts_with($d, '90') && strlen($d) !== 12) {
            return null;                   // Türkiye numarası 90 + 10 hane
        }
        return preg_match('/^[1-9]\d{9,14}$/D', $d) ? $d : null;
    }

    /** Ekranda gösterim: +90 *** *** ** 67 */
    public static function mask(string $phone): string
    {
        return '+' . substr($phone, 0, 2) . ' ' . trim(chunk_split(str_repeat('*', max(0, strlen($phone) - 4)), 3, ' ')) . ' ' . substr($phone, -2);
    }

    public static function codeMessage(string $code): string
    {
        return "Kolay Fatura giriş kodunuz: $code\n"
            . 'Kod ' . intdiv(self::CODE_TTL_SECONDS, 60) . " dakika geçerlidir. Bu kodu kimseyle paylaşmayın; PRODOS sizden bu kodu istemez.";
    }

    /**
     * Mesajı gönderir. Başarıda null; başarısızlıkta kullanıcıya gösterilebilecek kısa neden (HTTP durumu, bağlantı hatası
     * ya da sağlayıcının mesajı; 6+ haneli rakam dizileri maskelenir, token yanıtta yer almaz).
     */
    public function send(string $to, string $text): ?string
    {
        $ch = curl_init($this->config->whatsappUrl);
        curl_setopt_array($ch, [
            CURLOPT_POST => true,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_FOLLOWLOCATION => false,
            CURLOPT_CONNECTTIMEOUT => 10,
            CURLOPT_TIMEOUT => 20,
            CURLOPT_SSL_VERIFYPEER => true,
            CURLOPT_SSL_VERIFYHOST => 2,
            CURLOPT_PROTOCOLS => CURLPROTO_HTTPS | CURLPROTO_HTTP,
            CURLOPT_HTTPHEADER => [
                'Authorization: Bearer ' . $this->config->whatsappToken,
                'Content-Type: application/json',
                'Accept: application/json',
            ],
            CURLOPT_POSTFIELDS => json_encode(
                ['deviceId' => $this->config->whatsappDeviceId, 'to' => $to, 'text' => $text],
                JSON_UNESCAPED_UNICODE | JSON_THROW_ON_ERROR,
            ),
        ]);
        $body = curl_exec($ch);
        $status = (int)curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
        $errno = curl_errno($ch);
        $error = curl_error($ch);
        unset($ch);
        if ($body === false || $status === 0) {
            $why = "bağlantı hatası (curl $errno: " . self::safe($error) . ')';
            error_log("Kolay Fatura: WhatsApp gönderilemedi: $why");
            return $why;
        }
        $json = json_decode((string)$body, true);
        $providerMessage = self::providerMessage($json, (string)$body);
        if ($status < 200 || $status >= 300) {
            $why = "HTTP $status" . ($providerMessage !== '' ? ": $providerMessage" : '');
            error_log("Kolay Fatura: WhatsApp gönderilemedi: $why");
            return $why;
        }
        if (is_array($json) && (($json['success'] ?? null) === false || ($json['ok'] ?? null) === false
            || (isset($json['error']) && $json['error'] !== false && $json['error'] !== ''))) {
            $why = 'sağlayıcı reddetti' . ($providerMessage !== '' ? ": $providerMessage" : '');
            error_log("Kolay Fatura: WhatsApp gönderilemedi: $why (HTTP $status)");
            return $why;
        }
        return null;
    }

    /** Sağlayıcı yanıtındaki hata metni (message/error/detail; yoksa gövdenin başı), kısaltılmış ve maskelenmiş. */
    private static function providerMessage(mixed $json, string $body): string
    {
        $m = '';
        if (is_array($json)) {
            foreach (['message', 'error', 'detail', 'msg', 'status'] as $k) {
                $v = $json[$k] ?? null;
                if (is_string($v) && $v !== '') { $m = $v; break; }
                if (is_array($v) && isset($v['message']) && is_string($v['message'])) { $m = $v['message']; break; }
            }
        } else {
            $m = trim(strip_tags($body));
        }
        return self::safe($m);
    }

    /** Günlüğe/ekrana: tek satır, en fazla 160 karakter, 6+ haneli rakam dizileri (telefon vb.) maskeli. */
    private static function safe(string $s): string
    {
        $s = preg_replace('/\s+/u', ' ', $s) ?? '';
        $s = preg_replace('/\d{6,}/', '******', $s) ?? '';
        return mb_substr(trim($s), 0, 160);
    }
}

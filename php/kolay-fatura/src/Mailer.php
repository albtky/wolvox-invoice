<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * E-posta ile giriş kodu (kullanıcı isteği 2026-10-10: gönderen fatura@prodos.com.tr). Ek kütüphane yok:
 *   - MAIL_TRANSPORT=smtp (varsayılan): kimlik doğrulamalı SMTP; 465 → doğrudan TLS, 587 → STARTTLS. Sunucu sertifikası doğrulanır.
 *   - MAIL_TRANSPORT=mail: PHP mail() (cPanel'in yerel posta sunucusu; şifre gerekmez, zarf göndereni -f ile MAIL_FROM).
 * SMTP şifresi, kod ve alıcı adresi günlüğe/hataya yazılmaz; hata yalnızca SMTP durum kodu ya da bağlantı nedeni döner.
 */
final class Mailer
{
    public const CODE_TTL_SECONDS = 300;
    private const TIMEOUT_SECONDS = 15;

    /** @var resource|null */
    private $sock = null;

    public function __construct(private readonly Config $config)
    {
    }

    /** Geçerli adresi küçük harfe çevirir; geçersizse null. */
    public static function normalizeEmail(string $raw): ?string
    {
        $e = strtolower(trim($raw));
        if (strlen($e) > 254 || preg_match('/[\r\n<>"\s]/', $e)) {
            return null;
        }
        return filter_var($e, FILTER_VALIDATE_EMAIL) !== false ? $e : null;
    }

    /** Ekranda gösterim: e***z@g***.com */
    public static function mask(string $email): string
    {
        [$local, $domain] = array_pad(explode('@', $email, 2), 2, '');
        $dot = strpos($domain, '.');   // ilk etiket maskelenir: prodos.com.tr → p***s.com.tr
        $host = $dot === false ? $domain : substr($domain, 0, $dot);
        $tld = $dot === false ? '' : substr($domain, $dot);
        $m = static fn(string $s): string => $s === '' ? '' : (strlen($s) <= 2 ? $s[0] . '*' : $s[0] . str_repeat('*', 3) . substr($s, -1));
        return $m($local) . '@' . $m($host) . $tld;
    }

    /** @return array{0: string, 1: string} konu, metin */
    public static function codeMessage(string $code): array
    {
        return [
            "Kolay Fatura giriş kodu: $code",
            "Kolay Fatura giriş kodunuz: $code\r\n\r\n"
            . 'Kod ' . intdiv(self::CODE_TTL_SECONDS, 60) . " dakika geçerlidir. Bu kodu kimseyle paylaşmayın; PRODOS sizden bu kodu istemez.\r\n"
            . "Bu girişi siz başlatmadıysanız şifrenizi değiştirin ve yöneticinize bildirin.\r\n\r\n"
            . "PRODOS Bilişim · Kolay Fatura\r\n",
        ];
    }

    /** Gönderir. Başarıda null; başarısızlıkta kısa neden (gizli değer içermez). */
    public function send(string $to, string $subject, string $text): ?string
    {
        if (self::normalizeEmail($to) === null) {
            return 'alıcı adresi geçersiz';
        }
        $message = $this->buildMessage($to, $subject, $text);
        if ($this->config->mailTransport === 'mail') {
            [$headers, $body] = explode("\r\n\r\n", $message, 2);
            $headers = preg_replace('/^(To|Subject): .*\r\n/m', '', $headers . "\r\n");
            $ok = @mail($to, self::encodeHeader($subject), $body, rtrim((string)$headers), '-f' . $this->config->mailFrom);
            return $ok ? null : 'mail() başarısız';
        }
        try {
            $this->smtp($to, $message);
            return null;
        } catch (\RuntimeException $e) {
            return $e->getMessage();
        } finally {
            if (is_resource($this->sock)) {
                @fclose($this->sock);
            }
            $this->sock = null;
        }
    }

    public function buildMessage(string $to, string $subject, string $text): string
    {
        $from = $this->config->mailFrom;
        $domain = substr(strrchr($from, '@') ?: '@localhost', 1);
        $name = $this->config->mailFromName !== '' ? self::encodeHeader($this->config->mailFromName) . ' ' : '';
        $headers = [
            'Date: ' . date(DATE_RFC2822),
            "From: {$name}<{$from}>",
            "To: <{$to}>",
            'Subject: ' . self::encodeHeader($subject),
            'Message-ID: <' . bin2hex(random_bytes(12)) . "@{$domain}>",
            'MIME-Version: 1.0',
            'Content-Type: text/plain; charset=UTF-8',
            'Content-Transfer-Encoding: base64',
            'Auto-Submitted: auto-generated',
        ];
        return implode("\r\n", $headers) . "\r\n\r\n" . rtrim(chunk_split(base64_encode($text), 76, "\r\n")) . "\r\n";
    }

    public static function encodeHeader(string $s): string
    {
        return preg_match('/[^\x20-\x7E]/', $s) ? '=?UTF-8?B?' . base64_encode($s) . '?=' : $s;
    }

    private function smtp(string $to, string $message): void
    {
        $c = $this->config;
        $implicitTls = $c->mailSmtpSecure === 'ssl';
        $startTls = $c->mailSmtpSecure === 'tls';   // 'none' yalnızca localhost (Config doğrular): yerel deneme
        $ctx = stream_context_create(['ssl' => [
            'verify_peer' => true, 'verify_peer_name' => true, 'peer_name' => $c->mailSmtpHost, 'SNI_enabled' => true,
        ]]);
        $errno = 0;
        $errstr = '';
        $sock = @stream_socket_client(($implicitTls ? 'ssl://' : 'tcp://') . $c->mailSmtpHost . ':' . $c->mailSmtpPort,
            $errno, $errstr, self::TIMEOUT_SECONDS, STREAM_CLIENT_CONNECT, $ctx);
        if ($sock === false) {
            throw new \RuntimeException("SMTP sunucusuna bağlanılamadı ($errno)");
        }
        $this->sock = $sock;
        stream_set_timeout($sock, self::TIMEOUT_SECONDS);
        $helo = preg_replace('/[^A-Za-z0-9.-]/', '', (string)($_SERVER['SERVER_NAME'] ?? gethostname() ?: 'localhost')) ?: 'localhost';

        $this->expect(220, 'karşılama');
        $this->cmd("EHLO $helo", 250, 'EHLO');
        if ($startTls) {
            $this->cmd('STARTTLS', 220, 'STARTTLS');
            if (!@stream_socket_enable_crypto($sock, true, STREAM_CRYPTO_METHOD_TLSv1_2_CLIENT | STREAM_CRYPTO_METHOD_TLSv1_3_CLIENT)) {
                throw new \RuntimeException('SMTP TLS kurulamadı (sertifika?)');
            }
            $this->cmd("EHLO $helo", 250, 'EHLO');
        }
        $this->cmd('AUTH LOGIN', 334, 'AUTH');
        $this->cmd(base64_encode($c->mailSmtpUser), 334, 'AUTH kullanıcı');
        $this->cmd(base64_encode($c->mailSmtpPassword), 235, 'AUTH şifre');
        $this->cmd('MAIL FROM:<' . $c->mailFrom . '>', 250, 'MAIL FROM');
        $this->cmd("RCPT TO:<$to>", [250, 251], 'RCPT TO');
        $this->cmd('DATA', 354, 'DATA');
        // Nokta ile başlayan satırlar ikilenir (base64 gövdede olmaz; başlıklar için güvence)
        $data = preg_replace('/^\./m', '..', $message);
        $this->cmd($data . "\r\n.", 250, 'gönderim');
        @fwrite($sock, "QUIT\r\n");
    }

    /** @param int|list<int> $want */
    private function cmd(string $line, int|array $want, string $step): void
    {
        if (@fwrite($this->sock, $line . "\r\n") === false) {
            throw new \RuntimeException("SMTP yazılamadı ($step)");
        }
        $this->expect($want, $step);
    }

    /** @param int|list<int> $want */
    private function expect(int|array $want, string $step): void
    {
        $code = 0;
        do {
            $l = fgets($this->sock, 1024);
            if ($l === false) {
                throw new \RuntimeException("SMTP yanıt vermedi ($step)");
            }
            $code = (int)substr($l, 0, 3);
        } while (isset($l[3]) && $l[3] === '-');   // çok satırlı yanıt
        if (!in_array($code, (array)$want, true)) {
            throw new \RuntimeException("SMTP $code ($step)");
        }
    }
}

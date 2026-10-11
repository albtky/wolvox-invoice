<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * WOLVOX sunucusundaki .NET servisinin PHP geçidi (/gateway/v1) istemcisi.
 * Anahtar (X-Gateway-Key) yalnızca bu sunucudan gider; tarayıcı geçidi hiç görmez. TLS sertifikası doğrulanır.
 */
final class Gateway
{
    public const PREFIX = '/gateway/v1';

    /** Şirket kodu (001, 007 …): geçide X-Company olarak gider. Boşsa geçit varsayılan şirketi kullanır. */
    public const COMPANY_PATTERN = '/^[A-Za-z0-9]{1,8}$/D';

    public function __construct(private readonly Config $config, private readonly ?string $company = null)
    {
    }

    /**
     * @param array<string, string>|null $query
     * @return array{0: int, 1: string, 2: array<string, string>} [HTTP durumu, ham gövde (JSON ya da PDF), küçük harfli yanıt başlıkları]
     * @throws GatewayUnavailable
     */
    public function request(string $method, string $path, string $user, string $clientIp, ?array $query = null, ?string $jsonBody = null): array
    {
        $responseHeaders = [];
        $url = $this->config->gatewayUrl . self::PREFIX . $path . ($query ? '?' . http_build_query($query, '', '&', PHP_QUERY_RFC3986) : '');
        $headers = [
            'Accept: application/json',
            'X-Gateway-Key: ' . $this->config->gatewayKey,
            'X-Web-User: ' . $user,
            'X-Web-Client-Ip: ' . $clientIp,
        ];
        if ($this->company !== null && $this->company !== '') {
            $headers[] = 'X-Company: ' . $this->company;
        }
        if ($this->config->cfAccessClientId !== null) {
            // Cloudflare Tunnel + Access: tünel adresine yalnızca bu service token'la girilir (geçit anahtarına ek kilit)
            $headers[] = 'CF-Access-Client-Id: ' . $this->config->cfAccessClientId;
            $headers[] = 'CF-Access-Client-Secret: ' . $this->config->cfAccessClientSecret;
        }
        $ch = curl_init($url);
        $options = [
            CURLOPT_CUSTOMREQUEST => $method,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_FOLLOWLOCATION => false,
            CURLOPT_CONNECTTIMEOUT => 10,
            CURLOPT_TIMEOUT => $this->config->gatewayTimeout,
            CURLOPT_SSL_VERIFYPEER => true,
            CURLOPT_SSL_VERIFYHOST => 2,
            CURLOPT_PROTOCOLS => CURLPROTO_HTTPS | CURLPROTO_HTTP,
            CURLOPT_HEADERFUNCTION => static function ($ch, string $line) use (&$responseHeaders): int {
                $p = strpos($line, ':');
                if ($p !== false) {
                    $responseHeaders[strtolower(trim(substr($line, 0, $p)))] = trim(substr($line, $p + 1));
                }
                return strlen($line);
            },
        ];
        if ($this->config->gatewayCaFile !== null) {
            $options[CURLOPT_CAINFO] = $this->config->gatewayCaFile;
        }
        if ($jsonBody !== null) {
            $headers[] = 'Content-Type: application/json';
            $options[CURLOPT_POSTFIELDS] = $jsonBody;
        }
        $options[CURLOPT_HTTPHEADER] = $headers;
        curl_setopt_array($ch, $options);
        $body = curl_exec($ch);
        $status = (int)curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
        $error = curl_error($ch);
        unset($ch);   // curl_close PHP 8.5'te kullanımdan kalktı
        if ($body === false || $status === 0) {
            // Ayrıntı yalnızca sunucu günlüğüne (adres ve anahtar yazılmaz)
            error_log('Kolay Fatura: geçide ulaşılamadı (' . $method . ' ' . $path . '): ' . $error);
            throw new GatewayUnavailable('Fatura servisine ulaşılamadı. Biraz sonra tekrar deneyin.');
        }
        return [$status, (string)$body, $responseHeaders];
    }
}

final class GatewayUnavailable extends \RuntimeException
{
}

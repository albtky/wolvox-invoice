<?php
declare(strict_types=1);

namespace KolayFatura;

/** .env okuyucu: ANAHTAR=değer; # yorum; değer çift/tek tırnaklı olabilir. Değerler hiçbir yere yazdırılmaz. */
final class Env
{
    /** @return array<string, string> */
    public static function load(string $path): array
    {
        if (!is_file($path)) {
            throw new \RuntimeException('.env bulunamadı (kolay-fatura klasörüne .env.example\'dan kopyalayın).');
        }
        return self::parse((string)file_get_contents($path));
    }

    /** @return array<string, string> */
    public static function parse(string $text): array
    {
        $text = preg_replace('/^\xEF\xBB\xBF/', '', $text) ?? $text;   // BOM
        $vars = [];
        foreach (preg_split('/\r\n|\n|\r/', $text) ?: [] as $line) {
            $line = trim($line);
            if ($line === '' || $line[0] === '#') {
                continue;
            }
            $eq = strpos($line, '=');
            if ($eq === false) {
                continue;
            }
            $key = trim(substr($line, 0, $eq));
            $value = trim(substr($line, $eq + 1));
            if (strlen($value) >= 2 && ($value[0] === '"' || $value[0] === "'") && $value[-1] === $value[0]) {
                $value = substr($value, 1, -1);
            }
            if (preg_match('/^[A-Z][A-Z0-9_]*$/D', $key)) {
                $vars[$key] = $value;
            }
        }
        return $vars;
    }
}

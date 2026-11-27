using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Bir modülün kayıtlı durumu (şirket başına: depo zaten şirkete özel). Kayıt yoksa modül AKTİF sayılır.</summary>
public sealed record ModuleSetting(string Key, bool IsActive, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>
/// Modül aktif / pasif ayarları (Ayarlar → Modül Ayarları). Şirket başına SQLite'ta (<c>submissions*.db</c>): ModuleSettings { şirket = depo, moduleKey, isActive, updatedAt, updatedBy }.
/// Pasif modülün VERİSİNE dokunulmaz (yalnızca erişim kapanır); yeniden aktif edilince her şey olduğu gibi döner. Durumlar bellekte önbelleklenir
/// (depo şirket başına tekildir): her istekte SQLite okunmaz, değişiklikte önbellek güncellenir.
/// </summary>
public sealed partial class SubmissionStore
{
    private Dictionary<string, ModuleSetting>? _moduleCache;

    private void InitModules()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS module_settings (
                module_key TEXT PRIMARY KEY,
                is_active  INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                updated_by TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS pos_state (
                k          TEXT PRIMARY KEY,
                v          TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                updated_by TEXT NOT NULL
            );
            """);
    }

    public string? GetPosJson(string key)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT v FROM pos_state WHERE k = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SavePosJson(IReadOnlyDictionary<string, string> kv, string user)
    {
        if (kv.Count == 0) return;
        lock (_gate)
        {
            var now = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            using var tx = _conn.BeginTransaction();
            try
            {
                foreach (var (k, v) in kv)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO pos_state(k, v, updated_at, updated_by) VALUES ($k, $v, $t, $u)
                        ON CONFLICT(k) DO UPDATE SET v = $v, updated_at = $t, updated_by = $u
                        """;
                    cmd.Parameters.AddWithValue("$k", k);
                    cmd.Parameters.AddWithValue("$v", v);
                    cmd.Parameters.AddWithValue("$t", now);
                    cmd.Parameters.AddWithValue("$u", user);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch { tx.Rollback(); throw; }
        }
    }

    /// <summary>Kayıtlı modül durumları (kaydı olmayan modül listede yoktur ⇒ aktif). Önbellekten döner.</summary>
    public IReadOnlyDictionary<string, ModuleSetting> GetModuleSettings()
    {
        lock (_gate)
        {
            if (_moduleCache is not null) return _moduleCache;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT module_key, is_active, updated_at, updated_by FROM module_settings";
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, ModuleSetting>(StringComparer.Ordinal);
            while (r.Read())
                map[r.GetString(0)] = new ModuleSetting(r.GetString(0), r.GetInt64(1) != 0,
                    DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture), r.GetString(3));
            return _moduleCache = map;
        }
    }

    /// <summary>Modül aktif mi? Kayıt yoksa (yeni modül dahil) aktif.</summary>
    public bool IsModuleActive(string key) => !(GetModuleSettings().TryGetValue(key, out var s) && !s.IsActive);

    /// <summary>
    /// Durumları TEK işlemde yazar (hepsi ya da hiçbiri) ve önbelleği günceller. Doğrulama (bağımlılık, çekirdek modül) çağıranın işidir.
    /// Değişmeyen durumlar yazılmaz.
    /// </summary>
    public int SetModuleStates(IReadOnlyDictionary<string, bool> states, string user)
    {
        lock (_gate)
        {
            var current = GetModuleSettings();
            var now = DateTimeOffset.Now;
            var changed = 0;
            using var tx = _conn.BeginTransaction();
            try
            {
                foreach (var (key, active) in states)
                {
                    var was = !(current.TryGetValue(key, out var s) && !s.IsActive);   // kayıt yoksa aktif
                    if (was == active) continue;                                          // değişmiyor (kayıtsız + aktif kalıyor dahil): yazılmaz
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO module_settings(module_key, is_active, updated_at, updated_by) VALUES ($k, $a, $t, $u)
                        ON CONFLICT(module_key) DO UPDATE SET is_active = $a, updated_at = $t, updated_by = $u
                        """;
                    cmd.Parameters.AddWithValue("$k", key);
                    cmd.Parameters.AddWithValue("$a", active ? 1 : 0);
                    cmd.Parameters.AddWithValue("$t", now.ToString("O", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("$u", user);
                    cmd.ExecuteNonQuery();
                    changed++;
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                _moduleCache = null;   // belirsiz durumda bir sonraki okuma veritabanından
                throw;
            }
            _moduleCache = null;       // bir sonraki okuma güncel hali yükler
            return changed;
        }
    }
}

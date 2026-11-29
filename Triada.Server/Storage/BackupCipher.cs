using System.Security.Cryptography;
using System.Text;

namespace Triada.Data;

/// <summary>
/// Шифрование внешней копии базы. Формат файла: "TRDENC1" + соль(16) + IV(16) + AES-256-CBC.
/// Ключ берётся из TRIADA_BACKUP_KEY (произвольная строка) и растягивается PBKDF2-SHA256.
/// Без ключа копия остаётся незашифрованной — это видно в состоянии копий.
/// </summary>
public static class BackupCipher
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TRDENC01");

    public static string? Key
    {
        get
        {
            var value = Db.Env("TRIADA_BACKUP_KEY", "");
            if (value.Length > 0) return value;
            // файл рядом с копиями: удобно для службы, но его нужно хранить отдельно от копий
            try
            {
                var dir = Db.Env("TRIADA_BACKUP_DIR", "");
                if (dir.Length == 0) return null;
                var path = Path.Combine(dir, "triada-backup.key");
                if (!File.Exists(path)) return null;
                var text = File.ReadAllText(path).Trim();
                return text.Length >= 16 ? text : null;
            }
            catch { return null; }
        }
    }

    public static bool Encrypt(string sourcePath, string destinationPath, string password, out string error)
    {
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var iv = RandomNumberGenerator.GetBytes(16);
            using var aes = Aes.Create();
            aes.Key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 120_000,
                HashAlgorithmName.SHA256, 32);
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            var temp = destinationPath + ".tmp";
            using (var output = File.Create(temp))
            {
                output.Write(Magic);
                output.Write(salt);
                output.Write(iv);
                using var crypto = new CryptoStream(output, aes.CreateEncryptor(), CryptoStreamMode.Write);
                using var input = File.OpenRead(sourcePath);
                input.CopyTo(crypto);
            }
            File.Move(temp, destinationPath, true);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDelete(destinationPath + ".tmp");
            return false;
        }
    }

    public static bool Decrypt(string sourcePath, string destinationPath, string password, out string error)
    {
        try
        {
            using var input = File.OpenRead(sourcePath);
            var header = new byte[Magic.Length];
            var read = input.Read(header, 0, header.Length);
            if (read != header.Length || !header.SequenceEqual(Magic))
            {
                error = "Неизвестный формат зашифрованной копии";
                return false;
            }
            var salt = new byte[16];
            var iv = new byte[16];
            if (input.Read(salt, 0, salt.Length) != salt.Length || input.Read(iv, 0, iv.Length) != iv.Length)
            {
                error = "Файл копии повреждён";
                return false;
            }
            using var aes = Aes.Create();
            aes.Key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 120_000,
                HashAlgorithmName.SHA256, 32);
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using (var crypto = new CryptoStream(input, aes.CreateDecryptor(), CryptoStreamMode.Read))
            using (var output = File.Create(destinationPath))
                crypto.CopyTo(output);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDelete(destinationPath);
            return false;
        }
    }

    public static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    public static string Fingerprint(string password)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToHexString(hash)[..12];
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

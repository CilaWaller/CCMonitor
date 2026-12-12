using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// 配置备份文件的口令加密层（4.6.48）。
///
/// 明文备份仍然是一份可读的 .conf；勾选加密后，整份明文被 AES-256-GCM
/// 封装成同样的 key=value 文本，头部只有 [ccmenc] 段和盐/nonce，没有
/// 任何可读的配置内容。口令是一句中文短语，用 PBKDF2-SHA256 派生密钥。
///
/// 之所以把密文 base64 写回文本而不是二进制：备份文件保持“一个文件、
/// 能直接看头、能用记事本打开”的性质，导入端也能靠 [ccmenc] 段自动
/// 识别是否需要口令。
/// </summary>
public static class ConfigArchiveCrypto
{
    public const string SectionName = "ccmenc";
    public const int FormatVersion = 1;

    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;
    private const string CipherName = "AES-256-GCM";
    private const string KdfName = "PBKDF2-SHA256";
    public const int MinPassphraseLength = 6;

    public static bool IsEncrypted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            if (IsArchiveSection(raw.Trim().TrimStart('\uFEFF'))) return true;
        }
        return false;
    }

    public static string Normalize(string? passphrase) =>
        (passphrase ?? string.Empty).Trim().Normalize(NormalizationForm.FormC);

    public static int PassphraseLength(string? passphrase) => Normalize(passphrase).Length;

    public static string Encrypt(string plain, string passphrase)
    {
        if (string.IsNullOrEmpty(plain))
            throw new InvalidDataException("备份内容为空。");

        var phrase = Normalize(passphrase);
        if (phrase.Length < MinPassphraseLength)
            throw new InvalidDataException($"口令至少 {MinPassphraseLength} 个字符（一句中文短语即可）。");

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            phrase, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        var plaintext = Encoding.UTF8.GetBytes(plain);
        byte[] tag = new byte[TagBytes];
        byte[] cipher = new byte[plaintext.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plaintext, cipher, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var sb = new StringBuilder();
        sb.AppendLine("# CCMonitor 配置备份（已加密：AES-256-GCM / PBKDF2-SHA256）");
        sb.AppendLine("# 口令是一句中文短语，遗失后无法恢复；导入时需要同一个口令。");
        sb.AppendLine();
        sb.AppendLine("[" + SectionName + "]");
        sb.AppendLine("version=" + FormatVersion.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("cipher=" + CipherName);
        sb.AppendLine("kdf=" + KdfName);
        sb.AppendLine("iterations=" + Iterations.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("salt=" + Convert.ToBase64String(salt));
        sb.AppendLine("nonce=" + Convert.ToBase64String(nonce));
        sb.AppendLine("tag=" + Convert.ToBase64String(tag));
        sb.AppendLine("data=" + Convert.ToBase64String(cipher));
        sb.AppendLine();
        return sb.ToString();
    }

    public static string Decrypt(string archive, string passphrase)
    {
        var section = ReadSection(archive);
        if (section.Count == 0)
            throw new InvalidDataException("这不是加密的备份文件（缺少 [ccmenc] 段）。");

        int version = Int(section, "version", 0);
        if (version != FormatVersion)
            throw new InvalidDataException($"不支持的加密备份版本：{version}（当前支持 {FormatVersion}）。");
        if (!Get(section, "cipher").Equals(CipherName, StringComparison.OrdinalIgnoreCase)
            || !Get(section, "kdf").Equals(KdfName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("备份使用了不支持的加密算法。");

        int iterations = Int(section, "iterations", 0);
        if (iterations < 10_000 || iterations > 5_000_000)
            throw new InvalidDataException("备份文件的密钥参数异常，已拒绝。");

        var phrase = Normalize(passphrase);
        if (phrase.Length == 0)
            throw new InvalidDataException("这份备份已加密，需要输入口令。");

        byte[] salt, nonce, tag, cipher;
        try
        {
            salt = Convert.FromBase64String(Get(section, "salt"));
            nonce = Convert.FromBase64String(Get(section, "nonce"));
            tag = Convert.FromBase64String(Get(section, "tag"));
            cipher = Convert.FromBase64String(Get(section, "data"));
        }
        catch (FormatException)
        {
            throw new InvalidDataException("备份文件的加密头损坏。");
        }

        if (salt.Length != SaltBytes || nonce.Length != NonceBytes || tag.Length != TagBytes || cipher.Length == 0)
            throw new InvalidDataException("备份文件的加密头不完整。");

        var key = Rfc2898DeriveBytes.Pbkdf2(
            phrase, salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
        byte[] plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain);
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException("口令不正确（或备份文件被改动过）。");
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("备份文件的加密头损坏。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>只读头部，用于界面提示；不接触密文。</summary>
    public static (bool encrypted, int version, int iterations) Peek(string archive)
    {
        var section = ReadSection(archive);
        if (section.Count == 0) return (false, 0, 0);
        return (true, Int(section, "version", 0), Int(section, "iterations", 0));
    }

    private static Dictionary<string, string> ReadSection(string archive)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inSection = false;
        using var reader = new StringReader(archive ?? string.Empty);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                inSection = IsArchiveSection(line);
                continue;
            }
            if (!inSection) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            result[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return result;
    }

    private static bool IsArchiveSection(string line) =>
        line.Length > 2 && line[0] == '[' && line[^1] == ']'
        && line[1..^1].Trim().Equals(SectionName, StringComparison.OrdinalIgnoreCase);

    private static string Get(Dictionary<string, string> section, string key) =>
        section.TryGetValue(key, out var value) && value.Length > 0
            ? value
            : throw new InvalidDataException($"备份文件的加密头缺少 {key}。");

    private static int Int(Dictionary<string, string> section, string key, int fallback) =>
        section.TryGetValue(key, out var value) && int.TryParse(value, out var n) ? n : fallback;
}

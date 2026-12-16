using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Updates;

namespace RevitGeoSuite.Core.Credentials;

/// <summary>Encrypts a secret so that only the same Windows user can read it back.</summary>
public interface ISecretProtector
{
    /// <summary>Written beside the protected bytes; a file protected another way is not read.</summary>
    string Scheme { get; }

    byte[] Protect(byte[] plaintext);

    /// <exception cref="CryptographicException">The bytes were protected for another user or were changed.</exception>
    byte[] Unprotect(byte[] protectedData);
}

/// <summary>
/// The user's Cesium ion access token, kept by the host under <c>%LOCALAPPDATA%\KanizuRevit</c> and protected for
/// the Windows user. The web page never holds it: it can only ask whether one is saved, save a new one or remove it.
/// </summary>
public sealed class CesiumIonTokenStore
{
    public const int MaxTokenLength = 4096;

    private readonly string _path;
    private readonly ISecretProtector _protector;

    public CesiumIonTokenStore()
        : this(DefaultPath, new WindowsUserSecretProtector())
    {
    }

    public CesiumIonTokenStore(string path, ISecretProtector protector)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public static string DefaultPath => Path.Combine(UpdateFolder.KanizuLocalAppData, "cesium-ion-token.json");

    /// <summary>The saved token, or null when none is saved or it cannot be read back by this user.</summary>
    public string? Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            Document? document = JsonConvert.DeserializeObject<Document>(File.ReadAllText(_path));
            if (document?.ProtectedToken is null || !string.Equals(document.Scheme, _protector.Scheme, StringComparison.Ordinal))
            {
                return null;
            }

            byte[] plaintext = _protector.Unprotect(Convert.FromBase64String(document.ProtectedToken));
            try
            {
                return Normalize(Encoding.UTF8.GetString(plaintext));
            }
            finally
            {
                Array.Clear(plaintext, 0, plaintext.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
            or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <exception cref="ArgumentException">The token is empty, too long or has spaces or control characters.</exception>
    public void Save(string token)
    {
        string normalized = Normalize(token)
            ?? throw new ArgumentException("A Cesium ion access token is one line of text with no spaces, at most " + MaxTokenLength + " characters.", nameof(token));

        byte[] plaintext = Encoding.UTF8.GetBytes(normalized);
        byte[] protectedToken;
        try
        {
            protectedToken = _protector.Protect(plaintext);
        }
        finally
        {
            Array.Clear(plaintext, 0, plaintext.Length);
        }

        var document = new Document
        {
            Scheme = _protector.Scheme,
            ProtectedToken = Convert.ToBase64String(protectedToken),
        };

        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonConvert.SerializeObject(document, Formatting.Indented));
        if (File.Exists(_path))
        {
            File.Replace(temporary, _path, null);
        }
        else
        {
            File.Move(temporary, _path);
        }
    }

    public void Clear()
    {
        foreach (string file in new[] { _path, _path + ".tmp" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private static string? Normalize(string? token)
    {
        string trimmed = token?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxTokenLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return null;
            }
        }

        return trimmed;
    }

    private sealed class Document
    {
        public string? Scheme { get; set; }

        public string? ProtectedToken { get; set; }
    }
}

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BG3ModpackTools.Core.Services.Sync;

public sealed class GoogleDriveAuthData
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime ExpiresAtUtc { get; set; }
    public string? AccountEmail { get; set; }
}

/// <summary>
/// Persists Google Drive OAuth client credentials and refresh/access tokens using
/// Windows DPAPI encryption (CryptProtectData / CryptUnprotectData) so secrets are never stored in plaintext.
/// </summary>
public static class GoogleDriveAuthStore
{
    private const string AuthFileName = "gdrive-auth.dat";
    private const int CryptProtectUiForbidden = 0x1;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string GetAuthFilePath(string dataDirectory)
        => Path.Combine(Path.GetFullPath(dataDirectory), AuthFileName);

    public static GoogleDriveAuthData? Load(string dataDirectory)
    {
        string path = GetAuthFilePath(dataDirectory);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] encrypted = File.ReadAllBytes(path);
        if (encrypted.Length == 0)
        {
            return null;
        }

        byte[] plain = UnprotectBytes(encrypted);
        string json = Utf8NoBom.GetString(plain);
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<GoogleDriveAuthData>(json, JsonOptions);
    }

    public static void Save(string dataDirectory, GoogleDriveAuthData auth)
    {
        string dir = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(auth, JsonOptions);
        byte[] plain = Utf8NoBom.GetBytes(json);
        byte[] protectedBytes = ProtectBytes(plain);

        string path = GetAuthFilePath(dir);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, protectedBytes);
        File.Move(tmp, path, overwrite: true);
    }

    public static void ClearTokensOnly(string dataDirectory)
    {
        GoogleDriveAuthData? existing = Load(dataDirectory);
        if (existing is null)
        {
            return;
        }

        existing.AccessToken = string.Empty;
        existing.RefreshToken = string.Empty;
        existing.ExpiresAtUtc = DateTime.MinValue;
        existing.AccountEmail = null;
        Save(dataDirectory, existing);
    }

    public static void DeleteAll(string dataDirectory)
    {
        string path = GetAuthFilePath(dataDirectory);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Parses Google Cloud Console downloaded OAuth Desktop ("installed" or "web") credentials JSON.
    /// </summary>
    public static (string ClientId, string ClientSecret) ParseOAuthClientJson(string jsonText)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText);
        JsonElement root = doc.RootElement;
        JsonElement section = root;

        if (root.TryGetProperty("installed", out JsonElement installedEl) && installedEl.ValueKind == JsonValueKind.Object)
        {
            section = installedEl;
        }
        else if (root.TryGetProperty("web", out JsonElement webEl) && webEl.ValueKind == JsonValueKind.Object)
        {
            section = webEl;
        }

        string? clientId = section.TryGetProperty("client_id", out JsonElement cid) ? cid.GetString() : null;
        string? clientSecret = section.TryGetProperty("client_secret", out JsonElement sec) ? sec.GetString() : null;

        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException("OAuth credentials JSON does not contain a valid 'client_id'.");
        }

        return (clientId.Trim(), clientSecret?.Trim() ?? string.Empty);
    }

    public static byte[] ProtectBytes(byte[] plainBytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI protection is only supported on Windows.");
        }

        if (plainBytes.Length == 0)
        {
            return Array.Empty<byte>();
        }

        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            if (!CryptProtectData(
                    ref inBlob,
                    "BG3ModpackTools Google Drive OAuth",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob))
            {
                throw new InvalidOperationException($"CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            byte[] output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            return output;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static byte[] UnprotectBytes(byte[] encryptedBytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI protection is only supported on Windows.");
        }

        if (encryptedBytes.Length == 0)
        {
            return Array.Empty<byte>();
        }

        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = encryptedBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(encryptedBytes.Length);
            Marshal.Copy(encryptedBytes, 0, inBlob.pbData, encryptedBytes.Length);

            if (!CryptUnprotectData(
                    ref inBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            byte[] output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            return output;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

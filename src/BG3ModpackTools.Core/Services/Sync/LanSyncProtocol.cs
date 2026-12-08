using System.Security.Cryptography;
using System.Text;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Shared constants, PIN generation, and constant-time verification for BG3 LAN modpack sync.
/// </summary>
public static class LanSyncProtocol
{
    public const int ProtocolVersion = 1;
    public const int DefaultTcpPort = 47832;
    public const int DefaultUdpPort = 47833;
    public const string PinHeaderName = "X-BG3Sync-Pin";
    public const string Sha256HeaderName = "X-File-Sha256";
    public const string BeaconSignature = "BG3MPM_LAN_SYNC_V1";

    public static string GenerateSixDigitPin()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static string NormalizePin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(pin.Length);
        foreach (char c in pin)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public static bool VerifyPinConstantTime(string expectedPin, string? suppliedPin)
    {
        string expected = NormalizePin(expectedPin);
        if (string.IsNullOrEmpty(expected))
        {
            return true;
        }

        string supplied = NormalizePin(suppliedPin);
        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(supplied);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}

public sealed record LanHostPublicInfo(
    int ProtocolVersion,
    string HostId,
    string MachineName,
    string ProfileName,
    string SyncPackId,
    int Revision,
    int ModCount,
    long TotalBytes,
    bool PinRequired);

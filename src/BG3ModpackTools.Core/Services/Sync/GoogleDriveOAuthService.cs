using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BG3ModpackTools.Core.Services.Sync;

/// <summary>
/// Handles Google Drive OAuth 2.0 PKCE desktop authentication over ephemeral loopback TCP,
/// token refresh, and Google Drive folder URL/ID parsing.
/// </summary>
public static partial class GoogleDriveOAuthService
{
    public const string DriveScope = "https://www.googleapis.com/auth/drive";
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string AboutUserUrl = "https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)";

    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    [GeneratedRegex(@"folders/([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex FolderPathRegex();

    [GeneratedRegex(@"[?&]id=([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex QueryIdRegex();

    /// <summary>
    /// Extracts a Google Drive folder ID from either a raw folder ID or a full Drive sharing URL.
    /// </summary>
    public static string ParseFolderIdFromInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string trimmed = input.Trim();
        Match folderMatch = FolderPathRegex().Match(trimmed);
        if (folderMatch.Success)
        {
            return folderMatch.Groups[1].Value;
        }

        Match queryMatch = QueryIdRegex().Match(trimmed);
        if (queryMatch.Success)
        {
            return queryMatch.Groups[1].Value;
        }

        if (!trimmed.Contains('/') && !trimmed.Contains('?') && !trimmed.Contains(' '))
        {
            return trimmed;
        }

        throw new InvalidOperationException($"Could not extract a Google Drive Folder ID from '{input}'. Paste a folder ID or a drive.google.com/drive/folders/... URL.");
    }

    public static async Task<GoogleDriveAuthData> SignInInteractiveAsync(
        string clientId,
        string clientSecret,
        string dataDirectory,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException("Google Drive OAuth Client ID is required.");
        }

        HttpClient client = httpClient ?? SharedHttpClient;

        byte[] verifierBytes = RandomNumberGenerator.GetBytes(32);
        string codeVerifier = Base64UrlEncode(verifierBytes);
        string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        string expectedState = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string redirectUri = $"http://127.0.0.1:{port}/callback";

        string authUrl = $"{AuthEndpoint}" +
                         $"?client_id={Uri.EscapeDataString(clientId.Trim())}" +
                         $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                         $"&response_type=code" +
                         $"&scope={Uri.EscapeDataString(DriveScope)}" +
                         $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
                         $"&code_challenge_method=S256" +
                         $"&access_type=offline" +
                         $"&prompt=consent" +
                         $"&state={Uri.EscapeDataString(expectedState)}";

        Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

        string authCode = await AwaitLoopbackAuthCodeAsync(listener, expectedState, cancellationToken).ConfigureAwait(false);

        using var tokenContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = authCode,
            ["client_id"] = clientId.Trim(),
            ["client_secret"] = clientSecret.Trim(),
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        });

        using HttpResponseMessage tokenResp = await client.PostAsync(TokenEndpoint, tokenContent, cancellationToken).ConfigureAwait(false);
        string tokenBody = await tokenResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!tokenResp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Google OAuth token exchange failed ({(int)tokenResp.StatusCode}): {tokenBody}");
        }

        using JsonDocument tokenDoc = JsonDocument.Parse(tokenBody);
        JsonElement root = tokenDoc.RootElement;
        string accessToken = root.GetProperty("access_token").GetString() ?? string.Empty;
        string refreshToken = root.TryGetProperty("refresh_token", out JsonElement rt) ? (rt.GetString() ?? string.Empty) : string.Empty;
        int expiresIn = root.TryGetProperty("expires_in", out JsonElement exp) ? exp.GetInt32() : 3600;

        string? email = await TryFetchAccountEmailAsync(client, accessToken, cancellationToken).ConfigureAwait(false);

        var authData = new GoogleDriveAuthData
        {
            ClientId = clientId.Trim(),
            ClientSecret = clientSecret.Trim(),
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 30)),
            AccountEmail = email
        };

        GoogleDriveAuthStore.Save(dataDirectory, authData);
        return authData;
    }

    public static async Task<string> GetValidAccessTokenAsync(
        string dataDirectory,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        GoogleDriveAuthData? auth = GoogleDriveAuthStore.Load(dataDirectory);
        if (auth is null || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            throw new InvalidOperationException("Not signed in to Google Drive API. Sign in from Sync & Share first.");
        }

        if (DateTime.UtcNow < auth.ExpiresAtUtc.AddMinutes(-2))
        {
            return auth.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(auth.RefreshToken) || string.IsNullOrWhiteSpace(auth.ClientId))
        {
            throw new InvalidOperationException("Google Drive OAuth token expired and no refresh token is available. Please sign in again.");
        }

        HttpClient client = httpClient ?? SharedHttpClient;
        using var refreshContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = auth.ClientId,
            ["client_secret"] = auth.ClientSecret,
            ["refresh_token"] = auth.RefreshToken,
            ["grant_type"] = "refresh_token"
        });

        using HttpResponseMessage resp = await client.PostAsync(TokenEndpoint, refreshContent, cancellationToken).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Google OAuth token refresh failed ({(int)resp.StatusCode}): {body}");
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        auth.AccessToken = doc.RootElement.GetProperty("access_token").GetString() ?? string.Empty;
        int expiresIn = doc.RootElement.TryGetProperty("expires_in", out JsonElement exp) ? exp.GetInt32() : 3600;
        auth.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 30));

        if (string.IsNullOrWhiteSpace(auth.AccountEmail))
        {
            auth.AccountEmail = await TryFetchAccountEmailAsync(client, auth.AccessToken, cancellationToken).ConfigureAwait(false);
        }

        GoogleDriveAuthStore.Save(dataDirectory, auth);
        return auth.AccessToken;
    }

    private static async Task<string?> TryFetchAccountEmailAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AboutUserUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using HttpResponseMessage resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("user", out JsonElement userEl) &&
                userEl.TryGetProperty("emailAddress", out JsonElement emailEl))
            {
                return emailEl.GetString();
            }
        }
        catch
        {
        }

        return null;
    }

    private static async Task<string> AwaitLoopbackAuthCodeAsync(TcpListener listener, string expectedState, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        using TcpClient client = await listener.AcceptTcpClientAsync(timeoutCts.Token).ConfigureAwait(false);
        await using NetworkStream stream = client.GetStream();

        byte[] buffer = new byte[8192];
        int bytesRead = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
        string requestText = Encoding.UTF8.GetString(buffer, 0, bytesRead);
        string firstLine = requestText.Split('\n')[0].Trim();
        string[] parts = firstLine.Split(' ');
        string rawTarget = parts.Length >= 2 ? parts[1] : "/";

        int qIdx = rawTarget.IndexOf('?');
        string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;
        Dictionary<string, string> queryParams = ParseQueryString(query);

        queryParams.TryGetValue("error", out string? oauthError);
        queryParams.TryGetValue("state", out string? state);
        queryParams.TryGetValue("code", out string? code);

        bool ok = string.IsNullOrWhiteSpace(oauthError) &&
                  string.Equals(state, expectedState, StringComparison.Ordinal) &&
                  !string.IsNullOrWhiteSpace(code);

        string html = ok
            ? "<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>BG3 Modpack Tools — Google Drive Connected</h2><p>You can close this browser tab and return to BG3 Modpack Tools.</p></body></html>"
            : $"<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>Authentication Failed</h2><p>{WebUtility.HtmlEncode(oauthError ?? "State mismatch or cancelled.")}</p></body></html>";

        byte[] htmlBytes = Encoding.UTF8.GetBytes(html);
        string responseHeader = $"HTTP/1.1 {(ok ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {htmlBytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHeader), CancellationToken.None).ConfigureAwait(false);
        await stream.WriteAsync(htmlBytes, CancellationToken.None).ConfigureAwait(false);
        await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);

        if (!ok)
        {
            throw new InvalidOperationException($"Google Sign-In failed: {oauthError ?? "invalid OAuth callback state"}");
        }

        return code!;
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = Uri.UnescapeDataString((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
            string val = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : string.Empty;
            result[key] = val;
        }

        return result;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

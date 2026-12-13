using System.Text.Json;

namespace ProcuLink.Api.Services;

/// <summary>Reads a Clerk user's verified email addresses (<c>GET users/{id}</c>, <c>email_addresses[].verification.status</c>).</summary>
public static class ClerkUserEmails
{
    /// <summary>The verified addresses, or null when the read failed.</summary>
    public static async Task<List<string>?> FetchVerifiedAsync(HttpClient client, string key, string userId, ILogger log, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"users/{Uri.EscapeDataString(userId)}");
            request.Headers.Authorization = new("Bearer", key);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) { log.LogWarning("Clerk user read failed: Clerk answered {Status}", (int)response.StatusCode); return null; }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.GetProperty("email_addresses").EnumerateArray()
                .Where(e => e.TryGetProperty("verification", out var v) && v.ValueKind == JsonValueKind.Object
                    && v.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() == "verified")
                .Select(e => e.GetProperty("email_address").GetString())
                .OfType<string>()
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentNullException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Clerk user read failed: {Error}", ex.GetType().Name);
            return null;
        }
    }
}

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace MonthExpenses.Api.Mcp;

public sealed class McpApiKeyEntry
{
    public string Key { get; set; } = string.Empty;
    public int UserId { get; set; }
    public string? Label { get; set; }
}

public sealed class McpApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpApiKey";
    public const string ApiKeyHeaderName = "X-MCP-Api-Key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var providedKey = ExtractApiKey();
        if (string.IsNullOrWhiteSpace(providedKey))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var entries = configuration.GetSection("Mcp:ApiKeys").Get<List<McpApiKeyEntry>>() ?? [];
        if (entries.Count == 0)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedKey));
        McpApiKeyEntry? matched = null;

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.UserId <= 0)
            {
                continue;
            }

            var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(entry.Key));
            if (CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
            {
                matched = entry;
                break;
            }
        }

        if (matched is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid MCP API key."));
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, matched.UserId.ToString()),
            new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(matched.Label) ? "McpClient" : matched.Label!),
            new Claim("auth_method", SchemeName)
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    private string? ExtractApiKey()
    {
        if (Request.Headers.TryGetValue(ApiKeyHeaderName, out var headerValues))
        {
            var raw = headerValues.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                return raw;
            }
        }

        if (Request.Headers.TryGetValue("Authorization", out var authValues))
        {
            var auth = authValues.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = auth.Substring(7).Trim();
                // Treat non-JWT bearer tokens (e.g. me_mcp_...) as candidate MCP API keys
                if (!string.IsNullOrEmpty(token) && token.Count(c => c == '.') != 2)
                {
                    return token;
                }
            }
        }

        return null;
    }
}

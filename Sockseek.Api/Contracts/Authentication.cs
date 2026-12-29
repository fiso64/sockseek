using System.Text.Json.Serialization;

namespace Sockseek.Api;

public sealed record LoginRequestDto(string Username, string Password);

public sealed record SessionDto(bool AuthenticationEnabled, bool Authenticated,
    string? Username, DateTimeOffset? ExpiresAtUtc, string AntiforgeryToken);

/// <summary>What an API key may do.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiKeyScope>))]
public enum ApiKeyScope
{
    /// <summary>Search, download what is picked from the results, and follow those downloads. Does not show what was downloaded before.</summary>
    Manual,
    /// <summary>Everything Manual allows, automatic downloads, the history, wishlists, shares and users. Not commands, or paths outside the download folder.</summary>
    Downloads,
    /// <summary>Chats, rooms and notifications.</summary>
    Chat,
    /// <summary>The Lidarr integration.</summary>
    Lidarr,
    /// <summary>Everything, including settings, API keys and the commands the daemon runs.</summary>
    Full,
}

public sealed record ApiKeyDto(Guid Id, string Name, DateTimeOffset CreatedAtUtc, IReadOnlyList<ApiKeyScope> Scopes);

/// <param name="Scopes">What the key may do. Left out, everything.</param>
public sealed record CreateApiKeyRequestDto(string Name, IReadOnlyList<ApiKeyScope>? Scopes = null);

public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

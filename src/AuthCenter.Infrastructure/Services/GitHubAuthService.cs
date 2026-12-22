using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public class GitHubAuthService : IGitHubAuthService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GitHubAuthSettings _settings;
    private readonly ILogger<GitHubAuthService> _logger;

    public GitHubAuthService(
        IHttpClientFactory httpClientFactory,
        IOptions<GitHubAuthSettings> settings,
        ILogger<GitHubAuthService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<ExternalTokenPayload?> GetUserFromAccessTokenAsync(string accessToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(accessToken))
            return null;
        if (string.IsNullOrWhiteSpace(_settings.ClientSecret))
        {
            _logger.LogError("GitHub sign-in rejected: Authentication:GitHub:ClientSecret is not configured, so the application a token was issued to cannot be verified.");
            return null;
        }

        try
        {
            var client = _httpClientFactory.CreateClient("GitHub");
            if (!await IsIssuedToThisApplicationAsync(client, accessToken, ct))
            {
                _logger.LogWarning("GitHub sign-in rejected: the access token was not issued to the configured GitHub application.");
                return null;
            }

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var userResponse = await client.GetAsync("user", ct);
            if (!userResponse.IsSuccessStatusCode)
                return null;

            var user = await userResponse.Content.ReadFromJsonAsync<GitHubUserResponse>(ct);
            if (user is null)
                return null;

            var email = user.Email;
            if (string.IsNullOrWhiteSpace(email))
            {
                var emailsResponse = await client.GetAsync("user/emails", ct);
                if (emailsResponse.IsSuccessStatusCode)
                {
                    var emails = await emailsResponse.Content.ReadFromJsonAsync<List<GitHubEmailResponse>>(ct);
                    email = emails?
                        .Where(e => e.Primary && e.Verified)
                        .Select(e => e.Email)
                        .FirstOrDefault();
                }
            }

            return new ExternalTokenPayload
            {
                Subject = user.Id.ToString(),
                Email = email ?? string.Empty,
                Name = user.Name ?? user.Login,
                PictureUrl = user.AvatarUrl,
                // GitHub only lets a verified address be the public one, and the fallback above
                // takes the primary verified address.
                EmailVerified = !string.IsNullOrWhiteSpace(email)
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get GitHub user from access token");
            return null;
        }
    }

    /// <summary>
    /// An access token has no audience to read, and any site its user signs in to with GitHub holds one
    /// that shows the same profile. GitHub's "check a token" answers 200 only for a token of the
    /// application that authenticates the call.
    /// </summary>
    private async Task<bool> IsIssuedToThisApplicationAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"applications/{Uri.EscapeDataString(_settings.ClientId)}/token")
        {
            Content = JsonContent.Create(new Dictionary<string, string> { ["access_token"] = accessToken })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}")));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, ct);
        return response.StatusCode == HttpStatusCode.OK;
    }

    private sealed class GitHubUserResponse
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("login")]
        public string Login { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("avatar_url")]
        public string? AvatarUrl { get; init; }

        [JsonPropertyName("email")]
        public string? Email { get; init; }
    }

    private sealed class GitHubEmailResponse
    {
        [JsonPropertyName("email")]
        public string Email { get; init; } = string.Empty;

        [JsonPropertyName("primary")]
        public bool Primary { get; init; }

        [JsonPropertyName("verified")]
        public bool Verified { get; init; }
    }
}

using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvBuilder.Api;

/// <summary>
/// Admin-only endpoints backing the plugin config page. The Providers endpoint
/// proxies the Live TV Builder API server-side so the browser never makes a
/// cross-origin request (no CORS needed on the upstream API). Apply writes the
/// chosen lineup into Jellyfin's Live TV configuration.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("LiveTvBuilder")]
[Produces("application/json")]
public class LiveTvBuilderController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfigurationManager _config;
    private readonly ITaskManager _taskManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<LiveTvBuilderController> _logger;

    public LiveTvBuilderController(
        IHttpClientFactory httpClientFactory,
        IConfigurationManager config,
        ITaskManager taskManager,
        ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _taskManager = taskManager;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<LiveTvBuilderController>();
    }

    private static string ApiBase =>
        Plugin.Instance!.Configuration.ApiBaseUrl.TrimEnd('/');

    /// <summary>
    /// Proxy: returns the upstream supported-country list (sourced live from the
    /// API so a new country becomes selectable with no plugin release), with the
    /// plugin's built-in countries merged in and flagged <c>builtIn: true</c>.
    /// Falls back to US/CA/MX plus the built-ins if the API is unreachable.
    /// </summary>
    [HttpGet("Countries")]
    public async Task<ActionResult> GetCountries(CancellationToken cancellationToken)
    {
        JsonObject root;
        try
        {
            var url = $"{ApiBase}/api/countries";
            var client = _httpClientFactory.CreateClient();
            var body = await client
                .GetStringAsync(url, cancellationToken)
                .ConfigureAwait(false);
            root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when ((ex is HttpRequestException or JsonException or TaskCanceledException)
                                   && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live TV Builder: could not load countries from the API; using the fallback list.");
            root = new JsonObject();
        }

        // Same fallback the config page used before: an unusable or empty
        // upstream list still offers US/CA/MX.
        if (root["countries"] is not JsonArray countries || countries.Count == 0)
        {
            countries = new JsonArray(
                new JsonObject { ["code"] = "US", ["name"] = "United States" },
                new JsonObject { ["code"] = "CA", ["name"] = "Canada" },
                new JsonObject { ["code"] = "MX", ["name"] = "Mexico" });
            root["countries"] = countries;
        }

        foreach (var builtIn in BuiltInSources.Countries)
        {
            // A built-in country replaces an upstream entry with the same code.
            var existing = countries
                .OfType<JsonObject>()
                .Where(c => c["code"] is JsonValue code
                            && code.TryGetValue<string>(out var s)
                            && string.Equals(s, builtIn.Code, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var dup in existing)
            {
                countries.Remove(dup);
            }

            countries.Add(new JsonObject
            {
                ["code"] = builtIn.Code,
                ["name"] = builtIn.Name,
                ["builtIn"] = true
            });
        }

        return Content(root.ToJsonString(), "application/json");
    }

    /// <summary>
    /// Proxy: returns the upstream provider list, scoped to a country when given.
    /// Country scoping matters because the download endpoints reject a
    /// provider/country mismatch with HTTP 400. Built-in countries are answered
    /// locally, with the channel count read from the live playlist.
    /// </summary>
    [HttpGet("Providers")]
    public async Task<ActionResult> GetProviders(
        [FromQuery] string? country,
        CancellationToken cancellationToken)
    {
        var builtInCountry = BuiltInSources.FindCountry(country);
        if (builtInCountry != null)
        {
            var providers = new JsonArray();
            foreach (var p in builtInCountry.Providers)
            {
                var count = await CountPlaylistChannels(p.M3uUrl, cancellationToken).ConfigureAwait(false);
                providers.Add(new JsonObject
                {
                    ["id"] = p.Id,
                    ["name"] = p.Name,
                    ["channelCount"] = count
                });
            }

            return Content(new JsonObject { ["providers"] = providers }.ToJsonString(), "application/json");
        }

        var url = $"{ApiBase}/api/providers";
        if (!string.IsNullOrWhiteSpace(country))
        {
            url += "?country=" + Uri.EscapeDataString(country);
        }

        var client = _httpClientFactory.CreateClient();
        var body = await client
            .GetStringAsync(url, cancellationToken)
            .ConfigureAwait(false);
        return Content(body, "application/json");
    }

    /// <summary>Saves the lineup and writes it into Jellyfin Live TV config.</summary>
    [HttpPost("Apply")]
    public ActionResult Apply([FromBody] ApplyRequest request)
    {
        var cfg = Plugin.Instance!.Configuration;
        cfg.Country = request.Country ?? cfg.Country;
        cfg.PostalCode = request.PostalCode ?? string.Empty;
        cfg.ProviderId = request.ProviderId ?? string.Empty;
        cfg.Languages = request.Languages ?? string.Empty;
        cfg.Addons = request.Addons ?? string.Empty;

        var configurator = new LiveTvConfigurator(
            _config,
            _taskManager,
            _loggerFactory.CreateLogger<LiveTvConfigurator>());
        configurator.Apply(cfg);

        _logger.LogInformation("Live TV Builder config applied for provider {ProviderId}", cfg.ProviderId);
        return Ok(new ApplyResult { Ok = true });
    }

    /// <summary>
    /// Best-effort count of <c>#EXTINF</c> entries in a playlist, for the
    /// "(N channels)" label. Returns null if the playlist can't be fetched in time.
    /// </summary>
    private async Task<int?> CountPlaylistChannels(string m3uUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var client = _httpClientFactory.CreateClient();
            var body = await client.GetStringAsync(m3uUrl, timeout.Token).ConfigureAwait(false);
            return body
                .Split('\n')
                .Count(line => line.TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException)
                                   && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live TV Builder: could not read playlist {Url} to count channels.", m3uUrl);
            return null;
        }
    }
}

/// <summary>Body for POST /LiveTvBuilder/Apply.</summary>
public class ApplyRequest
{
    public string? Country { get; set; }

    public string? PostalCode { get; set; }

    public string? ProviderId { get; set; }

    public string? Languages { get; set; }

    public string? Addons { get; set; }
}

/// <summary>Response for POST /LiveTvBuilder/Apply.</summary>
public class ApplyResult
{
    public bool Ok { get; set; }
}

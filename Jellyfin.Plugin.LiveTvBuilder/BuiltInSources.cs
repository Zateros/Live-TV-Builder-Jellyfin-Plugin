using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.LiveTvBuilder;

/// <summary>
/// A lineup that the plugin serves itself instead of asking the Live TV Builder
/// API. Used for countries the API does not cover yet.
/// </summary>
/// <param name="Id">Provider id saved in the plugin configuration.</param>
/// <param name="Name">Name shown in the provider dropdown.</param>
/// <param name="M3uUrl">Playlist handed to Jellyfin as the M3U tuner.</param>
/// <param name="EpgUrl">XMLTV guide handed to Jellyfin, or null for no guide.</param>
public sealed record BuiltInProvider(string Id, string Name, string M3uUrl, string? EpgUrl);

/// <summary>A country whose lineups are defined in the plugin.</summary>
/// <param name="Code">ISO 3166-1 alpha-2 code, upper case.</param>
/// <param name="Name">Name shown in the country dropdown.</param>
/// <param name="Providers">Lineups offered for the country; the first is the default.</param>
public sealed record BuiltInCountry(string Code, string Name, IReadOnlyList<BuiltInProvider> Providers);

/// <summary>
/// Countries served directly from public community sources (iptv-org playlists,
/// the same data TV Garden shows). A built-in country replaces an upstream entry
/// with the same code, so remove it here once the API serves that country.
/// To add a country, add one entry to <see cref="Countries"/>.
/// </summary>
public static class BuiltInSources
{
    /// <summary>Gets the built-in countries.</summary>
    public static IReadOnlyList<BuiltInCountry> Countries { get; } = new[]
    {
        new BuiltInCountry(
            "HU",
            "Hungary",
            new[]
            {
                new BuiltInProvider(
                    "iptv-org-hu",
                    "Hungarian free channels - iptv-org / TV Garden",
                    "https://iptv-org.github.io/iptv/countries/hu.m3u",
                    "https://epgshare01.online/epgshare01/epg_ripper_HU1.xml.gz")
            })
    };

    /// <summary>Finds a built-in country by code, ignoring case.</summary>
    public static BuiltInCountry? FindCountry(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        return Countries.FirstOrDefault(
            c => string.Equals(c.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the lineup for a built-in country. Falls back to the country's
    /// first lineup when the saved provider id is empty or no longer exists.
    /// Returns null when <paramref name="countryCode"/> is not a built-in country.
    /// </summary>
    public static BuiltInProvider? Resolve(string? countryCode, string? providerId)
    {
        var country = FindCountry(countryCode);
        if (country == null || country.Providers.Count == 0)
        {
            return null;
        }

        return country.Providers.FirstOrDefault(
                   p => string.Equals(p.Id, providerId, StringComparison.Ordinal))
               ?? country.Providers[0];
    }
}

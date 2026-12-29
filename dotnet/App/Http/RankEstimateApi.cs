using System.Globalization;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Calc;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Http;

/// <param name="Source">What the rank came from: dumps, osu! API, osu!track, or a custom server.</param>
/// <param name="Reason">Why there is no rank, when there is none.</param>
/// <param name="Players">The estimated ranked population for the tier colour.</param>
internal sealed record RankCalculatorAnswer(string Source, long? Rank, string? Reason, double? Players = null);

/// <summary>The pp needed for a requested rank.</summary>
internal sealed record RankPpAnswer(string Source, double? Pp, string? Reason);

/// <summary>The rank calculator: the rank a pp total has now, or had in a past month.</summary>
internal static class RankEstimateApi
{
    public static async Task<RankPpAnswer> Pp(HttpRequest request, ServerOptions opts)
    {
        var mode = ProfileApi.Mode(request);
        var month = request.Query["month"].ToString();
        var country = request.Query["country"].ToString().ToUpperInvariant();
        var requested = RequestedSource(request, opts);
        var isCustom = CustomServerRanks.IsSource(requested);
        var source = country != "" ? isCustom ? requested : "osu-api" : month != "" ? "osu-track" : requested;
        if (mode is not (0 or 1 or 2 or 3) || !long.TryParse(request.Query["rank"], NumberStyles.None, CultureInfo.InvariantCulture, out var rank) || rank < 1)
            return new(source, null, "unavailable");
        if (country != "")
        {
            if (!CountryCodes.IsKnown(country)) return new(source, null, "country");
            if (isCustom)
            {
                var customAnswer = opts.CustomServerRanks is { } custom
                    ? await custom.PpAtCountryRank(source, (int)mode, rank, country) : (null, "unavailable");
                return new(source, customAnswer.Item1, customAnswer.Item2);
            }
            var answer = opts.OnlineRanks is { } online ? await online.PpAtRank((int)mode, rank, country) : (null, "connect");
            return new(source, answer.Item1, answer.Item2);
        }
        if (month != "")
        {
            var points = RankHistory.Points((int)mode, month);
            var pp = points is null ? null : Ranks.PpForRank(points, rank);
            return new(source, pp, pp is null ? "beyond" : null);
        }
        if (CustomServerRanks.IsSource(source))
        {
            var customAnswer = opts.CustomServerRanks is { } custom
                ? await custom.PpAtRank(source, (int)mode, rank) : (null, "unavailable");
            return new(source, customAnswer.Item1, customAnswer.Item2);
        }
        if (source == "osu-api")
        {
            if (opts.OnlineRanks is not { } api) return new(source, null, "connect");
            var answer = await api.PpAtRank((int)mode, rank, "");
            if (answer.Pp is { } pp) return new(source, pp, null);
            if (answer.Reason != "beyond") return new(source, null, answer.Reason);
        }
        var table = Ranks.Table(mode);
        var estimate = table is null ? null : Ranks.PpForRank(table.Points, rank, table.Exact);
        return new("dumps", estimate, estimate is null ? "beyond" : null);
    }

    private static bool Input(HttpRequest request, out double pp, out double mode)
    {
        mode = ProfileApi.Mode(request);
        return double.TryParse(request.Query["pp"], NumberStyles.Float, CultureInfo.InvariantCulture, out pp) && double.IsFinite(pp) && pp > 0
            && mode is 0 or 1 or 2 or 3;
    }

    /// <summary>The past months there are curves of for a mode, and the countries it knows.</summary>
    public static object Choices(HttpRequest request) => new
    {
        months = ProfileApi.Mode(request) is (0 or 1 or 2 or 3) and var mode ? RankHistory.MonthsFor((int)mode) : [],
        countries = CountryCodes.All,
    };

    public static async Task<RankCalculatorAnswer> Global(HttpRequest request, ServerOptions opts)
    {
        var month = request.Query["month"].ToString();
        var country = request.Query["country"].ToString().ToUpperInvariant();
        if (!CountryCodes.IsKnown(country)) country = "";
        var source = month != "" ? "osu-track" : RequestedSource(request, opts);
        if (!Input(request, out var pp, out var mode)) return new(source, null, "unavailable");
        if (month != "")
        {
            var then = RankHistory.Estimate(pp, (int)mode, month);
            return new(source, then, then is null ? "unavailable" : null, RankHistory.Players((int)mode, month));
        }
        if (CustomServerRanks.IsSource(source))
        {
            try
            {
                var customRank = opts.CustomServerRanks is { } custom
                    ? await custom.Estimate(source, (int)mode, pp) : null;
                return new(source, customRank, customRank is null ? "unavailable" : null);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.WriteLine($"  custom server rank estimate: {e.Message}");
                return new(source, null, "unavailable");
            }
        }
        var players = Ranks.Table(mode)?.Players;
        // osu!'s own list when chosen and answering, and the app's estimate otherwise, as on the profile.
        if (source == "osu-api" && opts.OnlineRanks is { Connected: true, Refused: false } online)
        {
            try
            {
                if ((await online.Find((int)mode, pp, country, 0, withGlobal: true)).Global is { } found) return new(source, found, null, players);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.WriteLine($"  osu! API ranking: {e.Message}");
                return new(source, null, "unavailable", players);
            }
            var dumpEstimate = Ranks.Today(pp, mode);
            return new("dumps", dumpEstimate?.Rank, dumpEstimate is null ? "unavailable" : null, players);
        }
        if (source == "osu-api")
            return new(source, null, opts.OnlineRanks is { Connected: false } ? "connect" : "unavailable", players);
        var estimate = Ranks.Today(pp, mode);
        return new("dumps", estimate?.Rank, estimate is null ? "unavailable" : null, players);
    }

    public static async Task<CountryRankView> Country(HttpRequest request, ServerOptions opts)
    {
        var country = request.Query["country"].ToString().ToUpperInvariant();
        if (!CountryCodes.IsKnown(country)) return new(null, "", "country");
        if (!Input(request, out var pp, out var mode)) return new(null, country, "unavailable");
        var source = RequestedSource(request, opts);
        if (CustomServerRanks.IsSource(source))
            return opts.CustomServerRanks is { } custom
                ? await custom.EstimateCountry(source, (int)mode, pp, country)
                : new(null, country, "unavailable");
        return opts.OnlineRanks is { } online
            ? await online.EstimateCountry(pp, mode, country)
            : new(null, country, "connect");
    }

    private static string RequestedSource(HttpRequest request, ServerOptions opts)
    {
        var requested = request.Query["source"].ToString();
        if (requested == "osu-track") return requested;
        var validated = AppConfig.GlobalRankSource(JsonText.From(requested));
        return validated ?? AppConfig.GlobalRankSource(opts.Config["globalRankSource"]) ?? "dumps";
    }
}

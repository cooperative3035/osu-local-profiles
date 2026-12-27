using System.Globalization;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Calc;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Http;

internal sealed record RankCalculatorAnswer(string Source, long? Rank, string Period, string? Reason, double? Players = null);

/// <summary>Estimates ranks for an entered pp total using the selected global rank source.</summary>
internal static class RankEstimateApi
{
    private static bool Input(HttpRequest request, out double pp, out double mode)
    {
        var text = request.Query["pp"].ToString();
        mode = ProfileApi.Mode(request);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out pp) && double.IsFinite(pp) && pp > 0
            && mode is 0 or 1 or 2 or 3;
    }

    public static async Task<RankCalculatorAnswer> Answer(HttpRequest request, ServerOptions opts)
    {
        var source = AppConfig.GlobalRankSource(opts.Config["globalRankSource"]) ?? "dumps";
        var year = AppConfig.RankEstimateYearForSource(opts.Config["globalRankSource"], opts.Config["rankEstimateYear"]);
        var month = AppConfig.RankEstimateMonthForSource(opts.Config["globalRankSource"], opts.Config["rankEstimateMonth"]);
        var period = source == "osu-track" ? $"{year}-{month}" : "2026";
        if (!Input(request, out var pp, out var mode)) return new(source, null, period, "invalid-pp");
        var players = Ranks.Table(mode, year, month)?.Players;
        if (source == "osu-api")
        {
            if (opts.OnlineRanks is not { Connected: true } online) return new(source, null, period, "connect", players);
            if (online.Refused) return new(source, null, period, "refused", players);
            try
            {
                var found = await online.Find((int)mode, pp, "", 0, true);
                return new(source, found.Global, period, found.Global is null ? "beyond" : null, players);
            }
            catch (Exception)
            {
                return new(source, null, period, "unavailable", players);
            }
        }
        var estimate = Ranks.Estimate(pp, mode, year, month);
        return new(source, estimate?.Rank, period, estimate is null ? "unavailable" : null, players);
    }

    public static async Task<CountryRankView> Country(HttpRequest request, ServerOptions opts)
    {
        var country = request.Query["country"].ToString().ToUpperInvariant();
        if (!CountryCodes.IsKnown(country)) return new(null, "", "country");
        if (!Input(request, out var pp, out var mode)) return new(null, country, "unavailable");
        return opts.OnlineRanks is { } online
            ? await online.EstimateCountry(pp, mode, country)
            : new(null, country, "connect");
    }
}

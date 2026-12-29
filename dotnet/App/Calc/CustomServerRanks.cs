using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using OsuLocalProfiles.Db;
using OsuLocalProfiles.Settings;

namespace OsuLocalProfiles.Calc;

/// <summary>pp-based placement estimates from an explicitly selected custom server.</summary>
internal sealed class CustomServerRanks(Database db)
{
    private const double FreshMs = 60 * 60_000;
    private const int PageSize = 50;
    private const int MaxPosition = 1_000_000;
    private static readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, Stored> answers = new(StringComparer.Ordinal);
    private sealed record Stored(double Pp, long? Rank, double At);
    private readonly record struct ServerMode(string Server, int Variant);

    /// <summary>Canonical source ids. Older server-only ids mean their vanilla leaderboard.</summary>
    internal static string? NormalizeSource(string source) => source switch
    {
        "custom-akatsuki" or "custom-realistik" or "custom-gatari" or "custom-ezppfarm" => $"{source}-vn",
        "custom-titanic" or
        "custom-akatsuki-vn" or "custom-akatsuki-rx" or "custom-akatsuki-ap" or
        "custom-realistik-vn" or "custom-realistik-rx" or "custom-realistik-ap" or
        "custom-gatari-vn" or "custom-gatari-rx" or "custom-gatari-ap" or
        "custom-ezppfarm-vn" or "custom-ezppfarm-rx" or "custom-ezppfarm-ap" => source,
        _ => null,
    };

    internal static bool IsSource(string? source) => source is not null && NormalizeSource(source) is not null;

    private static ServerMode ParseSource(string source)
    {
        var variant = source.EndsWith("-rx", StringComparison.Ordinal) ? 1
            : source.EndsWith("-ap", StringComparison.Ordinal) ? 2 : 0;
        var server = source == "custom-titanic" ? source : source[..source.LastIndexOf('-')];
        return new(server, variant);
    }

    /// <summary>Fetch or return the cached placement for a pp total.</summary>
    internal async Task<long?> Estimate(string server, int mode, double pp)
        => await Estimate(server, mode, pp, "");

    /// <summary>Fetch the placement on the selected server's country-filtered pp leaderboard.</summary>
    internal async Task<CountryRankView> EstimateCountry(string server, int mode, double pp, string country)
    {
        var code = CountryCodes.IsKnown(country) ? country.ToUpperInvariant() : "";
        if (code == "") return new CountryRankView(null, code, "country", server);
        if (mode is < 0 or > 3 || !double.IsFinite(pp) || pp <= 0)
            return new CountryRankView(null, code, "unavailable", server);
        try
        {
            var rank = await Estimate(server, mode, pp, code);
            return new CountryRankView(rank, code, rank is null ? "unavailable" : null, server);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.WriteLine($"  custom server country rank estimate: {e.Message}");
            return new CountryRankView(null, code, "unavailable", server);
        }
    }

    /// <summary>Read the pp at a place on the selected server's country-filtered leaderboard.</summary>
    internal async Task<(double? Pp, string? Reason)> PpAtCountryRank(string server, int mode, long rank, string country)
    {
        var code = CountryCodes.IsKnown(country) ? country.ToUpperInvariant() : "";
        if (code == "") return (null, "country");
        if (!IsSource(server) || mode is < 0 or > 3 || rank < 1) return (null, "unavailable");
        if (rank > MaxPosition) return (null, "beyond");
        try
        {
            var selected = ParseSource(NormalizeSource(server)!);
            var pageNumber = (int)((rank - 1) / PageSize) + 1;
            var page = await LeaderboardPage(selected, mode, pageNumber, code);
            var offset = (int)((rank - 1) % PageSize);
            return offset < page.Count ? (page[offset], null) : (null, "beyond");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.WriteLine($"  custom server country rank lookup: {e.Message}");
            return (null, "unavailable");
        }
    }

    /// <summary>Read the pp at a place on the selected server's global leaderboard.</summary>
    internal async Task<(double? Pp, string? Reason)> PpAtRank(string server, int mode, long rank)
    {
        if (!IsSource(server) || mode is < 0 or > 3 || rank < 1) return (null, "unavailable");
        if (rank > MaxPosition) return (null, "beyond");
        try
        {
            var selected = ParseSource(NormalizeSource(server)!);
            var pageNumber = (int)((rank - 1) / PageSize) + 1;
            var page = await LeaderboardPage(selected, mode, pageNumber, "");
            var offset = (int)((rank - 1) % PageSize);
            return offset < page.Count ? (page[offset], null) : (null, "beyond");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.WriteLine($"  custom server rank lookup: {e.Message}");
            return (null, "unavailable");
        }
    }

    private async Task<long?> Estimate(string server, int mode, double pp, string country)
    {
        if (!IsSource(server) || mode is < 0 or > 3 || !double.IsFinite(pp) || pp <= 0) return null;
        server = NormalizeSource(server)!;
        var selected = ParseSource(server);
        var key = $"customServerRank:{server}:{mode}{(country == "" ? "" : $":{country}")}";
        var cached = answers.GetOrAdd(key, Read);
        if (Math.Abs(cached.Pp - pp) < 0.005 && Js.Now() - cached.At < FreshMs) return cached.Rank;
        var rank = country == "" && selected.Server is "custom-akatsuki" or "custom-realistik"
            ? await FetchHypotheticalRank(selected, mode, pp)
            : await FetchLeaderboardRank(selected, mode, pp, country);
        var stored = new Stored(pp, rank, Js.Now());
        answers[key] = stored;
        if (db.Writable)
            db.Serialized(() => db.Run("INSERT INTO kv (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                key, JsonText.Stringify(stored)));
        return rank;
    }

    private Stored Read(string key)
    {
        try
        {
            var raw = db.Get("SELECT value FROM kv WHERE key = ?", r => r.GetString(0), key);
            return raw is null ? new Stored(0, null, 0) : JsonSerializer.Deserialize<Stored>(raw, JsonText.Options) ?? new Stored(0, null, 0);
        }
        catch (JsonException) { return new Stored(0, null, 0); }
    }

    private static async Task<long?> FetchHypotheticalRank(ServerMode selected, int mode, double pp)
    {
        var host = selected.Server == "custom-akatsuki" ? "akatsuki.gg" : "ussr.pl";
        // These endpoints parse pp as an integer and reject decimal values.
        var ppText = Math.Round(pp, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        using var doc = await GetJson($"https://{host}/api/v1/hypothetical-rank?pp={ppText}&mode={mode}&rx={selected.Variant}");
        var root = doc.RootElement;
        if (Number(Js.Get(root, "code")) is { } code && code != 200) return null;
        if (PositiveRank(Js.Get(root, "rank")) is { } rank) return rank;
        root = Data(root);
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
        return RankFrom(root);
    }

    private static async Task<long?> FetchLeaderboardRank(ServerMode selected, int mode, double pp, string country)
    {
        var low = 1;
        var high = 1;
        // Find an upper page whose last score reaches the requested pp, or the end.
        while (high <= MaxPosition / PageSize)
        {
            var page = await LeaderboardPage(selected, mode, high, country);
            // A short page is the end of the filtered leaderboard. Avoid probing a later page:
            // some servers return an error there instead of an empty page.
            if (page.Count > 0 && page.Count < PageSize && page[^1] > pp)
                return (long)(high - 1) * PageSize + page.Count + 1;
            if (page.Count == 0 || page[^1] <= pp) break;
            low = high + 1;
            high *= 2;
        }
        if (high > MaxPosition / PageSize) return null;

        // Locate the first page whose bottom score reaches the target.
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var page = await LeaderboardPage(selected, mode, middle, country);
            if (page.Count == 0 || page[^1] <= pp) high = middle;
            else low = middle + 1;
        }

        var result = await LeaderboardPage(selected, mode, low, country);
        if (result.Count == 0)
        {
            if (low == 1) return null;
            var last = await LeaderboardPage(selected, mode, low - 1, country);
            return last.Count == 0 ? null : (long)(low - 2) * PageSize + last.Count + 1;
        }
        var priorPages = low - 1;
        // The pp lists are sorted descending. Count entries strictly above pp; tied pp shares its first place.
        var within = result.Count(value => value > pp);
        if (within == result.Count && result.Count == PageSize) return null;
        return (long)priorPages * PageSize + within + 1;
    }

    private static async Task<List<double>> LeaderboardPage(ServerMode selected, int mode, int page, string country)
    {
        var server = selected.Server;
        JsonDocument doc;
        var countryQuery = country == "" ? "" : $"&country={Uri.EscapeDataString(country)}";
        if (server == "custom-titanic")
        {
            var names = new[] { "osu", "taiko", "fruits", "mania" };
            var offset = (page - 1) * PageSize;
            doc = await GetJson($"https://api.titanic.sh/rankings/performance/{names[mode]}?offset={offset}&limit={PageSize}{countryQuery}");
        }
        else if (server == "custom-ezppfarm")
        {
            var offset = (page - 1) * PageSize;
            var ezMode = mode + (selected.Variant switch { 1 => 4, 2 => 8, _ => 0 });
            doc = await GetJson($"https://api.ez-pp.farm/v1/get_leaderboard?sort=pp&mode={ezMode}&limit={PageSize}&offset={offset}{countryQuery}");
        }
        else if (server is "custom-akatsuki" or "custom-realistik")
        {
            var host = server == "custom-akatsuki" ? "akatsuki.gg" : "ussr.pl";
            doc = await GetJson($"https://{host}/api/v1/leaderboard?mode={mode}&rx={selected.Variant}&sort=pp{countryQuery}&p={page}&l={PageSize}");
        }
        else
        {
            doc = await GetJson($"https://api.gatari.pw/leaderboard/pp?m={mode}&p={page}&rx={selected.Variant}{countryQuery}");
        }
        using (doc)
        {
            var root = doc.RootElement;
            var rows = server switch
            {
                "custom-akatsuki" or "custom-realistik" => Js.Get(root, "users"),
                "custom-gatari" or "custom-ezppfarm" => Js.Get(root, "leaderboard"),
                _ => root,
            };
            if (rows is not { ValueKind: JsonValueKind.Array }) return [];
            var scores = new List<double>(PageSize);
            foreach (var row in rows.Value.EnumerateArray())
            {
                var value = server switch
                {
                    "custom-titanic" => Js.Get(row, "score"),
                    "custom-akatsuki" or "custom-realistik" => Js.Get(Js.Get(row, "chosen_mode"), "pp"),
                    _ => Js.Get(row, "pp"),
                };
                if (Number(value) is { } score) scores.Add(score);
            }
            return scores;
        }
    }

    private static async Task<JsonDocument> GetJson(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        request.Headers.TryAddWithoutValidation("user-agent", "osu-local-profiles (one request per user action)");
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{new Uri(url).Host} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static JsonElement Data(JsonElement root) => Js.Get(root, "data") is { } data ? data : root;

    private static long? RankFrom(JsonElement root)
    {
        var stats = Js.Get(root, "stats") ?? Js.Get(root, "statistics");
        var direct = Number(Js.Get(stats, "global_rank") ?? Js.Get(stats, "rank") ?? Js.Get(root, "global_rank") ?? Js.Get(root, "rank"));
        return PositiveRank(direct) ?? (stats is { } nested ? FindRank(nested) : null);
    }

    private static long? FindRank(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        var direct = Number(Js.Get(node, "global_rank") ?? Js.Get(node, "rank"));
        if (PositiveRank(direct) is { } rank) return rank;
        foreach (var property in node.EnumerateObject())
            if (FindRank(property.Value) is { } found) return found;
        return null;
    }

    private static double? Number(JsonElement? value) => value is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var number) && double.IsFinite(number)
        ? number
        : value is { ValueKind: JsonValueKind.String } text && double.TryParse(text.GetString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;

    private static long? PositiveRank(JsonElement? value) => PositiveRank(Number(value));

    private static long? PositiveRank(double? value) => value is > 0 and <= long.MaxValue && value.Value == Math.Truncate(value.Value)
        ? (long)value.Value
        : null;
}

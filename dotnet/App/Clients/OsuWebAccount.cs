using System.Text.Json;
using System.Text.RegularExpressions;
using OsuLocalProfiles.Calc;

namespace OsuLocalProfiles.Clients;

/// <summary>
/// One account in one ruleset as its public osu! profile shows it, for a watch profile (roadmap
/// 5.89): read off the profile page and the lists under it, and put in the shape
/// <c>/api/profile</c> answers with, so the page draws it as it draws a profile of its own.
/// </summary>
internal sealed partial class OsuWeb
{
    private const int WatchedMostPlayed = 50;
    private const double DayMs = 86_400_000;

    /// <summary>
    /// Everything a watch profile shows for one ruleset: five requests, and up to three more for
    /// lists too long for the profile's own first page. Throws <see cref="NoSuchUser"/> for an
    /// account osu! no longer shows.
    /// </summary>
    public async Task<WatchedAccount> FetchAccount(double userId, int mode)
    {
        if (!IsWholePositive(userId)) throw new InvalidOperationException("not a user id");
        const string shapeError = "the profile was not in the shape expected; osu! may have changed it";
        var user = $"https://osu.ppy.sh/users/{Js.NumberToString(userId)}";
        var ruleset = OsuWebMode(mode);

        var page = await Fetch($"{user}/{ruleset}", "text/html", "could not reach osu.ppy.sh");
        if (page.Status == 404) throw new NoSuchUser("osu! has no such account any more");
        if (!page.Ok) throw Answered(page.Status);
        var html = await page.Text();
        var account = ExtractUser(html) ?? throw new InvalidOperationException(shapeError);
        var payload = Parse(DecodeInitialData(InitialData().Match(html).Groups[1].Value))!.Value;

        async Task<JsonElement> List(string path)
        {
            var response = await Fetch($"{user}/{path}", "application/json", "could not reach osu.ppy.sh");
            if (!response.Ok) throw Answered(response.Status);
            return Parse(await response.Text()) ?? throw new InvalidOperationException(shapeError);
        }

        var best = await List($"scores/best?mode={ruleset}&limit={ScoresPage}");
        var ranks = await List($"extra-pages/top_ranks?mode={ruleset}");
        var historical = await List($"extra-pages/historical?mode={ruleset}");
        var activity = await List("recent_activity?limit=50");

        // The profile's own first page has five of each: the whole list is asked for only when there are more.
        async Task<JsonElement?> Whole(JsonElement? section, string path) =>
            Js.Get(Js.Get(section, "pagination"), "hasMore") is { ValueKind: JsonValueKind.True } ? await List(path) : Js.Get(section, "items");
        var pinned = await Whole(Js.Get(ranks, "pinned"), $"scores/pinned?mode={ruleset}&limit={ScoresPage}");
        var firsts = await Whole(Js.Get(ranks, "firsts"), $"scores/firsts?mode={ruleset}&limit={ScoresPage}");
        var recent = await Whole(Js.Get(historical, "recent"), $"scores/recent?mode={ruleset}&limit={ScoresPage}");
        // osu! has one most played list for every ruleset.
        var mostPlayed = await Whole(Js.Get(historical, "beatmap_playcounts"), $"beatmapsets/most_played?limit={WatchedMostPlayed}");

        return new WatchedAccount(account, AccountPage(payload, account, mode, Js.Now(), new AccountLists(
            best, pinned, firsts, recent, mostPlayed,
            Js.Get(historical, "monthly_playcounts"), activity,
            Num(Js.Get(Js.Get(ranks, "firsts"), "count")), Num(Js.Get(Js.Get(historical, "beatmap_playcounts"), "count")))));
    }

    internal sealed record AccountLists(
        JsonElement? Best, JsonElement? Pinned, JsonElement? Firsts, JsonElement? Recent, JsonElement? MostPlayed,
        JsonElement? Monthly, JsonElement? Activity, double? FirstsCount, double? MostPlayedCount);

    /// <summary>What <c>/api/profile</c> answers, from osu!'s figures alone: nothing here is worked out by the app.</summary>
    internal static object AccountPage(JsonElement payload, OsuWebUser account, int mode, double now, AccountLists lists)
    {
        var user = Js.Get(payload, "user");
        var stats = Js.Get(user, "statistics");
        double Stat(string key) => Num(Js.Get(stats, key)) ?? 0;
        var grades = Js.Get(stats, "grade_counts");
        int Grade(string key) => (int)(Num(Js.Get(grades, key)) ?? 0);
        var level = Js.Get(stats, "level");
        var playcount = Stat("play_count");
        var rank = Num(Js.Get(stats, "global_rank"));
        var countryRank = Num(Js.Get(stats, "country_rank"));

        var medals = Medals.FromAccount(mode, account.Medals);
        var top = Plays(lists.Best);
        var pinned = Plays(lists.Pinned, pinned: true);
        var firsts = Plays(lists.Firsts);
        var recent = Plays(lists.Recent);
        var mostPlayed = MostPlayedFromJson(lists.MostPlayed);
        List<IActivityEvent> events = [.. ActivityFromJson(lists.Activity, account), .. History.MedalEvents(medals.Medals)];
        events.Sort((a, b) => b.At.CompareTo(a.At));
        var online = ExtractOnlineStats(payload);

        return new
        {
            mode,
            stats = new ProfileStats(
                mode, Stat("pp"), 0, 0, false,
                // osu! gives a percentage.
                Stat("hit_accuracy") / 100,
                playcount, Stat("total_score"), Stat("ranked_score"), Stat("total_hits"),
                playcount > 0 ? Math.Round(Stat("total_hits") / playcount) : 0,
                Stat("maximum_combo"), Stat("play_time"),
                new Level((int)(Num(Js.Get(level, "current")) ?? 0), (Num(Js.Get(level, "progress")) ?? 0) / 100),
                new Dictionary<string, int>
                {
                    ["XH"] = Grade("ssh"), ["X"] = Grade("ss"), ["SH"] = Grade("sh"), ["S"] = Grade("s"), ["A"] = Grade("a"),
                    ["B"] = 0, ["C"] = 0, ["D"] = 0, ["F"] = 0,
                },
                0),
            // Nothing is counted by the app's rules, so there is nothing for the page to note.
            counting = (object?)null,
            rank = rank is > 0 ? new RankEstimate((long)rank, Http.ProfileApi.OnlineRankSource) : null,
            countryRank = new { rank = countryRank is > 0 ? countryRank : null, country = account.CountryCode, reason = (string?)null },
            rankSource = (object?)null,
            imported = (object?)null,
            online = new { online.DailyChallenge, online.RankedPlay, readAt = now },
            medals,
            medalTotal = account.Medals.Count,
            pinned,
            top,
            firsts,
            recent,
            mostPlayed,
            favorites = Array.Empty<object>(),
            favoriteIds = Array.Empty<object>(),
            mapped = Array.Empty<object>(),
            totals = new
            {
                top = top.Count,
                firsts = Math.Max(firsts.Count, lists.FirstsCount ?? 0),
                recent = recent.Count,
                mostPlayed = Math.Max(mostPlayed.Count, lists.MostPlayedCount ?? 0),
                events = events.Count,
                favorites = 0,
            },
            ppHistory = Array.Empty<object>(),
            rankHistory = RankHistoryFromJson(Js.Get(user, "rank_history"), now),
            monthlyPlaycounts = MonthlyFromJson(lists.Monthly),
            events = events.Cast<object>().ToList(),
        };
    }

    /// <summary>osu!'s rank graph: a rank a day, the last of them today's. A day with no rank is null.</summary>
    internal static List<object> RankHistoryFromJson(JsonElement? raw, double now)
    {
        if (Js.Get(raw, "data") is not { ValueKind: JsonValueKind.Array } data) return [];
        var ranks = data.EnumerateArray().Select(r => Num(r)).ToList();
        var today = Math.Floor(now / DayMs) * DayMs;
        return [.. ranks.Select((rank, i) => (object)new { at = today - (ranks.Count - 1 - i) * DayMs, rank = rank is > 0 ? rank : null })];
    }

    private static List<MonthlyPlaycount> MonthlyFromJson(JsonElement? raw)
    {
        var months = new List<MonthlyPlaycount>();
        if (raw is not { ValueKind: JsonValueKind.Array } list) return months;
        foreach (var month in list.EnumerateArray())
        {
            var at = Str(Js.Get(month, "start_date")) is { } text ? Js.DateParse(text) : double.NaN;
            if (double.IsFinite(at) && Num(Js.Get(month, "count")) is { } count) months.Add(new MonthlyPlaycount(at, (int)count));
        }
        return months;
    }

    private static List<MostPlayedEntry> MostPlayedFromJson(JsonElement? raw)
    {
        var played = new List<MostPlayedEntry>();
        if (raw is not { ValueKind: JsonValueKind.Array } list) return played;
        foreach (var entry in list.EnumerateArray())
        {
            var beatmap = Js.Get(entry, "beatmap");
            var set = Js.Get(entry, "beatmapset");
            if (Num(Js.Get(entry, "beatmap_id")) is not { } id || Num(Js.Get(entry, "count")) is not { } count) continue;
            var (artist, title, artistOriginal, titleOriginal) = SetNames(set);
            played.Add(new MostPlayedEntry(null, id, Num(Js.Get(set, "id")), artist, title, artistOriginal, titleOriginal,
                Str(Js.Get(beatmap, "version")), Str(Js.Get(set, "creator")), count));
        }
        return played;
    }

    /// <summary>A beatmapset's names, the original-language ones only where they differ from the romanised (roadmap 5.55).</summary>
    private static (string? Artist, string? Title, string? ArtistUnicode, string? TitleUnicode) SetNames(JsonElement? set)
    {
        string? Other(string key, string? romanised) => Str(Js.Get(set, key)) is { Length: > 0 } original && original != romanised ? original : null;
        var artist = Str(Js.Get(set, "artist"));
        var title = Str(Js.Get(set, "title"));
        return (artist, title, Other("artist_unicode", artist), Other("title_unicode", title));
    }

    private static List<Play> Plays(JsonElement? raw, bool pinned = false)
    {
        var plays = new List<Play>();
        if (raw is not { ValueKind: JsonValueKind.Array } list) return plays;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || ScoreFromJson(item) is not { } score) continue;
            var (artist, title, artistOriginal, titleOriginal) = SetNames(Js.Get(item, "beatmapset"));
            var weight = Js.Get(item, "weight");
            plays.Add(new Play
            {
                // osu!'s own id: the row opens the score there.
                Id = Js.StringToNumber(score.Id),
                BeatmapMd5 = score.BeatmapMD5,
                BeatmapId = score.BeatmapId,
                BeatmapsetId = score.BeatmapsetId,
                Artist = artist,
                Title = title,
                ArtistUnicode = artistOriginal,
                TitleUnicode = titleOriginal,
                Version = score.Version,
                Creator = score.Creator,
                Mods = score.Mods,
                Mode = score.Mode,
                Statistics = score.Statistics.ToDictionary(s => s.Key, s => (object?)s.Value),
                Accuracy = score.Accuracy,
                MaxCombo = score.MaxCombo,
                TotalScore = score.TotalScore,
                Grade = score.Grade,
                Stars = score.BeatmapStars,
                Pp = score.Pp,
                Ranked = score.Ranked,
                Passed = score.Passed,
                PlayedAt = score.PlayedAt,
                Weight = Num(Js.Get(weight, "percentage")) is { } percent ? percent / 100 : null,
                WeightedPp = Num(Js.Get(weight, "pp")),
                Counted = true,
                Pinned = pinned,
                OsuUrl = $"https://osu.ppy.sh/scores/{score.Id}",
                PpBasis = "as-played",
            });
        }
        return plays;
    }

    [GeneratedRegex(@"^/beatmaps/(\d+)")]
    private static partial Regex ActivityBeatmap();

    [GeneratedRegex(@"^(.*?) \[(.*)\]\z", RegexOptions.Singleline)]
    private static partial Regex ActivityTitle();

    /// <summary>The leaderboard places in an account's recent activity, named by osu!. Medals come from the account's own list.</summary>
    private static List<Calc.RankEvent> ActivityFromJson(JsonElement? raw, OsuWebUser account)
    {
        var events = new List<Calc.RankEvent>();
        if (raw is not { ValueKind: JsonValueKind.Array } list) return events;
        foreach (var item in list.EnumerateArray())
        {
            if (Str(Js.Get(item, "type")) != "rank" || Num(Js.Get(item, "rank")) is not { } rank) continue;
            var at = Str(Js.Get(item, "created_at")) is { } text ? Js.DateParse(text) : double.NaN;
            var mode = Array.IndexOf(Modes, Str(Js.Get(item, "mode")));
            var beatmap = Js.Get(item, "beatmap");
            if (!double.IsFinite(at) || mode < 0 || Str(Js.Get(beatmap, "title")) is not { } name) continue;
            var id = ActivityBeatmap().Match(Str(Js.Get(beatmap, "url")) ?? "");
            var split = ActivityTitle().Match(name);
            events.Add(new Calc.RankEvent(at, (long)account.Id, account.Username, rank, Str(Js.Get(item, "scoreRank")), mode,
                id.Success ? Js.StringToNumber(id.Groups[1].Value) : null,
                split.Success ? split.Groups[1].Value : name, null, split.Success ? split.Groups[2].Value : null));
        }
        return events;
    }
}

/// <summary>An account, and its page in one ruleset as <c>/api/profile</c> would answer it.</summary>
internal sealed record WatchedAccount(OsuWebUser User, object Page);

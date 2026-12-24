using System.Net;
using System.Text.Json;
using OsuLocalProfiles.Clients;

namespace OsuLocalProfiles.Tests;

/// <summary>Watch profiles (roadmap 5.89): an osu! account shown as osu! has it, read only.</summary>
public sealed class WatchedAccountsTests : IDisposable
{
    private readonly TempDb data = new();

    public void Dispose() => data.Dispose();

    private static string Page(string json) => $"<div data-initial-data=\"{json.Replace("\"", "&quot;")}\"></div>";

    private const string Account = """
        {"achievements":[{"id":1,"slug":"osu-combo-500"}],
         "user":{"id":2,"username":"peppy","country_code":"AU","avatar_url":"https://a.ppy.sh/2","profile_hue":200,"page":{"raw":"hello"},
          "join_date":"2007-08-28T03:09:12Z","user_achievements":[{"achievement_id":1,"achieved_at":"2020-01-02T00:00:00Z"}],
          "rank_history":{"mode":"osu","data":[0,900,850]},
          "statistics":{"pp":1234.5,"global_rank":850,"country_rank":12,"hit_accuracy":98.5,"play_count":200,"play_time":3600,"ranked_score":10,
            "total_score":20,"total_hits":5000,"maximum_combo":777,"level":{"current":42,"progress":25},
            "grade_counts":{"ss":1,"ssh":2,"s":3,"sh":4,"a":5}}}}
        """;

    private static string Score(int id, double? pp = null) => $$$"""
        {"id":{{{id}}},"ruleset_id":0,"rank":"S","accuracy":0.99,"passed":true,"ranked":true,"max_combo":10,"total_score":900000,
         "ended_at":"2026-12-01T00:00:00Z","pp":{{{(pp is null ? "null" : Js.NumberToString(pp.Value))}}},"weight":{"percentage":95,"pp":190},
         "mods":[{"acronym":"HD"}],"statistics":{"great":5},
         "beatmap":{"id":7,"beatmapset_id":8,"checksum":"abc","version":"Insane","status":"ranked","difficulty_rating":5.5},
         "beatmapset":{"id":8,"artist":"Artist","title":"Title","artist_unicode":"原","title_unicode":"Title","creator":"mapper"}}
        """;

    private static HttpResponseMessage Osu(string url)
    {
        const string none = """{"items":[],"pagination":{"hasMore":false},"count":0}""";
        return url switch
        {
            _ when url.Contains("/scores/best", StringComparison.Ordinal) => FakeOsu.Answer($"[{Score(101, 200)}]"),
            _ when url.Contains("top_ranks", StringComparison.Ordinal) => FakeOsu.Answer($$$"""{"pinned":{{{none}}},"firsts":{"items":[{{{Score(102, 1)}}}],"pagination":{"hasMore":true},"count":640}}"""),
            _ when url.Contains("/scores/firsts", StringComparison.Ordinal) => FakeOsu.Answer($"[{Score(102, 1)},{Score(103, 1)}]"),
            _ when url.Contains("historical", StringComparison.Ordinal) => FakeOsu.Answer($$$"""
                {"beatmap_playcounts":{"items":[{"beatmap_id":7,"count":33,"beatmap":{"version":"Insane"},"beatmapset":{"id":8,"artist":"Artist","title":"Title","creator":"mapper"}}],"pagination":{"hasMore":false},"count":1},
                 "monthly_playcounts":[{"start_date":"2026-11-01","count":60}],"recent":{{{none}}}}
                """),
            _ when url.Contains("recent_activity", StringComparison.Ordinal) => FakeOsu.Answer("""
                [{"type":"rank","rank":49,"scoreRank":"A","mode":"osu","created_at":"2026-12-20T09:11:28Z","beatmap":{"title":"A - B [C [x]]","url":"/beatmaps/55?ruleset=osu"}},
                 {"type":"rankLost","mode":"osu","created_at":"2026-12-20T09:11:28Z"}]
                """),
            _ when url.StartsWith("https://osu.ppy.sh/users/", StringComparison.Ordinal) => FakeOsu.Answer(Page(Account)),
            _ => FakeOsu.Answer("", HttpStatusCode.NotFound),
        };
    }

    [Fact]
    public async Task An_account_is_shown_with_osus_own_figures()
    {
        var watched = new WatchedAccounts(data.Db, new FakeOsu(Osu).Client());
        var added = await watched.Add("peppy");
        Assert.Equal((2L, "peppy", "AU", (double?)null), (added.UserId, added.Username, added.Country, added.ReadAt));
        Assert.Null(watched.Page(2, 0));

        Assert.True(await watched.Refresh(2, 0, force: false));

        var page = watched.Page(2, 0)!.Value.Page;
        var stats = page.GetProperty("stats");
        Assert.Equal((1234.5, 0.985, 200, 25, 777), (stats.GetProperty("totalPp").GetDouble(), stats.GetProperty("accuracy").GetDouble(),
            stats.GetProperty("playcount").GetInt32(), stats.GetProperty("hitsPerPlay").GetInt32(), stats.GetProperty("maxCombo").GetInt32()));
        Assert.Equal((42, 0.25), (stats.GetProperty("level").GetProperty("current").GetInt32(), stats.GetProperty("level").GetProperty("progress").GetDouble()));
        Assert.Equal([2, 1, 4, 3, 5], new[] { "XH", "X", "SH", "S", "A" }.Select(g => stats.GetProperty("grades").GetProperty(g).GetInt32()));
        Assert.Equal((850, 12), (page.GetProperty("rank").GetProperty("rank").GetInt32(), page.GetProperty("countryRank").GetProperty("rank").GetInt32()));

        // A day each, today's last; a day with no rank is a gap, not a rank of 0.
        var history = page.GetProperty("rankHistory").EnumerateArray().ToList();
        Assert.Equal([null, 900, 850], history.Select(h => h.GetProperty("rank").ValueKind == JsonValueKind.Null ? (int?)null : h.GetProperty("rank").GetInt32()));
        Assert.Equal(86_400_000, history[2].GetProperty("at").GetDouble() - history[1].GetProperty("at").GetDouble());

        var top = page.GetProperty("top")[0];
        Assert.Equal((101, 200d, 0.95, 190d, "https://osu.ppy.sh/scores/101"), (top.GetProperty("id").GetInt32(), top.GetProperty("pp").GetDouble(),
            top.GetProperty("weight").GetDouble(), top.GetProperty("weightedPp").GetDouble(), top.GetProperty("osuUrl").GetString()));
        // The original-language name only where it differs (roadmap 5.55).
        Assert.Equal(("原", JsonValueKind.Null), (top.GetProperty("artistUnicode").GetString(), top.GetProperty("titleUnicode").ValueKind));
        // The whole list where osu! says its first page isn't all of it, under osu!'s own count.
        Assert.Equal((2, 640), (page.GetProperty("firsts").GetArrayLength(), page.GetProperty("totals").GetProperty("firsts").GetInt32()));
        Assert.Equal(33, page.GetProperty("mostPlayed")[0].GetProperty("count").GetInt32());

        var events = page.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["rank", "medal"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(("A - B", "C [x]", 55), (events[0].GetProperty("title").GetString(), events[0].GetProperty("version").GetString(), events[0].GetProperty("beatmapId").GetInt32()));
        Assert.Equal(1, page.GetProperty("medalTotal").GetInt32());
    }

    [Fact]
    public async Task Osu_is_asked_again_only_after_an_hour_or_when_told_to()
    {
        var osu = new FakeOsu(Osu);
        var watched = new WatchedAccounts(data.Db, osu.Client());
        await watched.Add("peppy");
        await Task.WhenAll(watched.Refresh(2, 0, force: false), watched.Refresh(2, 0, force: false));
        // Looked up once, then one read of six requests however many tabs asked.
        Assert.Equal(7, osu.Asked.Count);

        Assert.False(await watched.Refresh(2, 0, force: false));
        Assert.Equal(7, osu.Asked.Count);
        Assert.True(await watched.Refresh(2, 0, force: true));
        data.Db.Run("UPDATE watched_pages SET read_at = read_at - ?", WatchedAccounts.MaxAgeMs);
        Assert.True(await watched.Refresh(2, 0, force: false));
        Assert.Equal(19, osu.Asked.Count);
    }

    [Fact]
    public async Task A_failed_read_keeps_the_copy_and_removing_an_account_forgets_it()
    {
        var up = true;
        var watched = new WatchedAccounts(data.Db, new FakeOsu(url => up ? Osu(url) : throw new HttpRequestException("offline")).Client());
        await watched.Add("peppy");
        await watched.Refresh(2, 0, force: false);
        up = false;
        await Assert.ThrowsAnyAsync<Exception>(() => watched.Refresh(2, 0, force: true));
        Assert.NotNull(watched.Page(2, 0));

        // It is no profile, so nothing that lists, tracks or adds up profiles knows of it.
        Assert.DoesNotContain(Profiles.List(data.Db), p => p.Name == "peppy");
        Assert.True(watched.Remove(2));
        Assert.Empty(watched.List());
        Assert.Null(watched.Page(2, 0));
    }
}

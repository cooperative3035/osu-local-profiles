using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OsuLocalProfiles.Calc;
using OsuLocalProfiles.Http;

namespace OsuLocalProfiles.Tests;

/// <summary>
/// Settings -> Scores &amp; pp -> Global ranking source, set to a past month. With the rank curves' other
/// tests, since the month is one for the whole app.
/// </summary>
[Collection("Rank curves")]
public sealed class RankMonthTests : IDisposable
{
    private readonly TempDb data = new();
    private readonly TempDirectory temp = new("olp-cs-rank-month-");

    public void Dispose()
    {
        Ranks.Month = null;
        data.Dispose();
        temp.Dispose();
    }

    [Fact]
    public void A_mode_the_month_has_no_curve_for_keeps_todays_rank()
    {
        Ranks.Month = "2014-12";
        Assert.Equal(new RankEstimate(RankHistory.Estimate(5_000, 0, "2014-12")!.Value, "2014-12"), Ranks.Estimate(5_000, 0));
        Assert.Equal(Ranks.Today(5_000, 3), Ranks.Estimate(5_000, 3));
        Assert.NotEqual("2014-12", Ranks.Estimate(5_000, 3)!.Dump);
        // No pp is no rank then either, rather than today's.
        Assert.Null(Ranks.Estimate(0, 0));
    }

    [Fact]
    public void Only_a_month_with_curves_is_a_source()
    {
        Assert.Equal("2014-12", AppConfig.GlobalRankSource(JsonText.From("2014-12")));
        foreach (var bad in new[] { "2013-01", "2014-13", "", "osudaily" }) Assert.Null(AppConfig.GlobalRankSource(JsonText.From(bad)));
        var config = AppConfig.Load(temp.Root);
        Assert.Null(config.RankMonth);
        config["globalRankSource"] = JsonText.From("osu-api");
        Assert.Null(config.RankMonth);
        config["globalRankSource"] = JsonText.From("2020-06");
        Assert.Equal("2020-06", config.RankMonth);
    }

    /// <summary>The rank, its graph and the rank medals go to the month and come back, with nothing in Recent.</summary>
    [Fact]
    public async Task Everything_ranked_follows_the_month_and_comes_back()
    {
        data.InsertScore(data.ProfileId, "one");
        data.Db.Run("UPDATE scores SET pp = 5000");
        var paths = new AppPaths(temp.Root);
        Directory.CreateDirectory(Path.Combine(temp.Root, "web"));
        File.WriteAllText(Path.Combine(temp.Root, "package.json"), """{"version":"9.9.9"}""");
        var opts = new ServerOptions { Db = data.Db, Paths = paths, Config = AppConfig.Load(paths.DataDir), Port = 0, Cache = new ProfileCache(data.Db) };
        await using var app = Server.Build(opts);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        async Task Choose(string source) =>
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/app-config", new { globalRankSource = source })).StatusCode);
        async Task<(long Rank, long Graph, int Medals, long Board, string Recent, bool Sample)> Look()
        {
            var profile = await client.GetFromJsonAsync<JsonElement>("/api/profile?mode=0");
            var board = await client.GetFromJsonAsync<JsonElement>($"/api/leaderboard?mode=0&profiles={data.ProfileId}");
            return (profile.GetProperty("rank").GetProperty("rank").GetInt64(),
                profile.GetProperty("rankHistory").EnumerateArray().Last().GetProperty("rank").GetInt64(),
                profile.GetProperty("medals").GetProperty("medals").EnumerateArray()
                    .Count(m => m.GetProperty("family").GetString() == "rank" && m.GetProperty("achievedAt").ValueKind != JsonValueKind.Null),
                board.GetProperty("rows")[0].GetProperty("globalRank").GetProperty("rank").GetInt64(),
                profile.GetProperty("events").GetRawText(),
                profile.GetProperty("rankSource").ValueKind != JsonValueKind.Null);
        }

        var now = await Look();
        Assert.True(now is { Rank: > 50_000, Medals: 0, Sample: true });
        await Choose("2014-12");
        var then = await Look();
        Assert.InRange(then.Rank, 1, 1_000);
        Assert.Equal((then.Rank, 4, then.Rank, now.Recent, false), (then.Graph, then.Medals, then.Board, then.Recent, then.Sample));
        await Choose("dumps");
        Assert.Equal(now, await Look());
    }
}

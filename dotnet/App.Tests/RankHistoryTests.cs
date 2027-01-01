using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Calc;
using OsuLocalProfiles.Http;

namespace OsuLocalProfiles.Tests;

/// <summary>The past months' rank curves, and the rank calculator that is the only thing to read them.</summary>
public sealed class RankHistoryTests : IDisposable
{
    private readonly TempDb data = new();
    private readonly TempDirectory temp = new("olp-cs-rank-calc-");

    public void Dispose()
    {
        data.Dispose();
        temp.Dispose();
    }

    [Fact]
    public void Every_month_offered_has_a_curve_that_climbs_the_ladder()
    {
        // osu!track followed the other modes later.
        Assert.Equal("2014-05", RankHistory.MonthsFor(0)[0]);
        Assert.Equal("2015-08", RankHistory.MonthsFor(3)[0]);
        Assert.Equal(555, Enumerable.Range(0, 4).Sum(mode => RankHistory.MonthsFor(mode).Count));
        Assert.Equal("2026-10", RankHistory.MonthsFor(0)[^1]);
        Assert.Equal("2026-10", RankHistory.MonthsFor(3)[^1]);
        for (var mode = 0; mode < 4; mode++)
        {
            foreach (var month in RankHistory.MonthsFor(mode))
            {
                var points = RankHistory.Points(mode, month)!;
                Assert.True(points.Length > 50, $"{month} {mode}");
                Assert.All(points.Zip(points.Skip(1)), p => Assert.True(p.Second[0] >= p.First[0] && p.Second[1] <= p.First[1], $"{month} {mode}"));
                Assert.True(points[0][0] > 0 && points[^1][1] >= 1, $"{month} {mode}");
            }
        }
    }

    [Fact]
    public void The_same_pp_was_a_better_rank_years_ago()
    {
        var then = RankHistory.Estimate(5_000, 0, "2014-12")!.Value;
        var later = RankHistory.Estimate(5_000, 0, "2025-12")!.Value;
        Assert.InRange(then, 1, 3_000);
        Assert.True(later > then * 5, $"{then}, {later}");
        Assert.Null(RankHistory.Estimate(5_000, 3, "2014-12"));
        Assert.Null(RankHistory.Estimate(5_000, 0, "2013-01"));
    }

    [Fact]
    public void Historical_tiers_use_the_largest_observed_rank_for_the_month_and_mode()
    {
        foreach (var mode in Enumerable.Range(0, 4))
            foreach (var month in RankHistory.MonthsFor(mode))
                Assert.Equal(RankHistory.Points(mode, month)!.Max(p => p[1]), RankHistory.Players(mode, month));
        Assert.Null(RankHistory.Players(3, "2014-12"));
    }

    [Fact]
    public void Rank_to_pp_inverts_log_interpolation_and_respects_the_curve_limits()
    {
        double[][] points = [[100, 1000], [200, 100], [300, 10], [400, 1]];
        Assert.Equal(150, Ranks.PpForRank(points, 316)!.Value, 0);
        Assert.Equal(300, Ranks.PpForRank(points, 10)!.Value);
        Assert.Equal(400, Ranks.PpForRank(points, 5, exact: 100)!.Value);
        Assert.Null(Ranks.PpForRank(points, 1001));
        Assert.Null(Ranks.PpForRank(points, 0));
        Assert.Null(Ranks.PpForRank([[100, 1000], [200, 20]], 1));
        foreach (var month in RankHistory.MonthsFor(0))
        {
            var curve = RankHistory.Points(0, month)!;
            var rank = (long)Math.Sqrt(curve[0][1] * curve[^1][1]);
            var pp = Ranks.PpForRank(curve, rank)!.Value;
            Assert.InRange(Ranks.Interpolate(curve, pp)!.Value, rank - 1, rank + 1);
        }
    }

    private Task<RankCalculatorAnswer> Ask(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?" + query);
        var paths = new AppPaths(temp.Root);
        return RankEstimateApi.Global(context.Request, new ServerOptions { Db = data.Db, Paths = paths, Config = AppConfig.Load(paths.DataDir), Port = 0 });
    }

    private Task<RankPpAnswer> AskPp(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?" + query);
        var paths = new AppPaths(temp.Root);
        return RankEstimateApi.Pp(context.Request, new ServerOptions { Db = data.Db, Paths = paths, Config = AppConfig.Load(paths.DataDir), Port = 0 });
    }

    [Fact]
    public async Task Rank_to_pp_uses_the_selected_curve_and_requires_a_connection_for_countries()
    {
        var then = await AskPp("rank=1000&mode=0&month=2014-12");
        Assert.Equal("osu-track", then.Source);
        Assert.Equal(Ranks.PpForRank(RankHistory.Points(0, "2014-12")!, 1000), then.Pp);
        Assert.NotNull(then.Pp);
        Assert.Equal("connect", (await AskPp("rank=1&mode=0&country=US")).Reason);
        Assert.Equal("country", (await AskPp("rank=1&mode=0&country=XX")).Reason);
        Assert.Null((await AskPp("rank=0&mode=0")).Pp);
        Assert.Null((await AskPp("rank=1&mode=3&month=2014-12")).Pp);
    }

    [Fact]
    public async Task The_calculator_answers_for_now_or_for_the_month_asked()
    {
        var now = await Ask("pp=5000&mode=0");
        Assert.Equal(("dumps", Ranks.Estimate(5_000, 0)!.Rank), (now.Source, now.Rank));
        Assert.True(now.Players > 0);
        var then = await Ask("pp=5000&mode=0&month=2014-12");
        Assert.Equal(("osu-track", RankHistory.Estimate(5_000, 0, "2014-12")), (then.Source, then.Rank));
        Assert.Equal(RankHistory.Players(0, "2014-12"), then.Players);
        Assert.True(then.Players > 0);
        foreach (var bad in new[] { "pp=5000&mode=3&month=2014-12", "pp=0&mode=0", "pp=-3&mode=0", "pp=NaN&mode=0", "mode=0", "pp=5000&mode=9", "pp=5000&mode=0&month=nonsense" })
        {
            Assert.Equal((null, "unavailable"), ((await Ask(bad)).Rank, (await Ask(bad)).Reason));
        }
    }
}

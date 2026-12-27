using OsuLocalProfiles.Calc;

namespace OsuLocalProfiles.Tests;

/// <summary>
/// osu!'s calculators in-process (test/official.test.ts's questions that need no replay). That
/// the answers match the separate helper's is by construction, both being <c>Program.Respond</c>,
/// and scripts/pp-parity.mjs checks that method across a whole corpus.
/// </summary>
public class OfficialTests
{
    private static OfficialCalculator Calculator()
    {
        var (calculator, problem) = OfficialCalculator.Create();
        Assert.True(calculator is not null, problem);
        return calculator;
    }

    [Fact]
    public void The_calculator_loads_and_names_the_osu_release_it_comes_from()
    {
        Assert.Matches(@"^\d{4}\.\d+\.\d+", Calculator().Version);
    }

    [Fact]
    public async Task Osu_says_which_mods_it_ranks_for_each_ruleset()
    {
        var calculator = Calculator();
        var mod = (string acronym) => JsonText.From(new { acronym });
        Assert.Equal((true, Array.Empty<string>()), await calculator.Ranked(0, JsonText.From(new[] { mod("HD"), mod("DT") }), null));
        var relax = await calculator.Ranked(0, JsonText.From(new[] { mod("RX") }), null);
        Assert.False(relax!.Value.Ranked);
        Assert.Equal(["RX"], relax.Value.Unranked);
        // A changed speed unranks Double Time.
        Assert.False((await calculator.Ranked(0, JsonText.From(new[] { new { acronym = "DT", settings = new { speed_change = 1.3 } } }), null))!.Value.Ranked);
        // osu!stable's bitmask, through osu!'s own conversion: bit 7 is Relax.
        Assert.False((await calculator.Ranked(0, null, 128))!.Value.Ranked);
        Assert.True((await calculator.Ranked(0, null, 8))!.Value.Ranked);
    }

    /// <summary>Two seconds of alternating jumps: enough for a star rating with parts.</summary>
    private static string Beatmap() => "osu file format v14\n\n[General]\nMode: 0\n\n[Difficulty]\nHPDrainRate:5\nCircleSize:4\nOverallDifficulty:8\nApproachRate:9\nSliderMultiplier:1.4\nSliderTickRate:1\n\n[TimingPoints]\n0,300,4,2,1,50,1,0\n\n[HitObjects]\n"
        + string.Join('\n', Enumerable.Range(0, 60).Select(i => $"{(i % 2 == 0 ? 60 : 420)},{100 + i % 5 * 40},{1000 + i * 150},1,0,0:0:0:0:"));

    [Fact]
    public async Task A_star_rating_comes_with_the_parts_osu_makes_it_from()
    {
        using var temp = new TempDirectory("olp-cs-stars-");
        var path = Path.Combine(temp.Root, "map.osu");
        File.WriteAllText(path, Beatmap());
        var calculator = Calculator();
        var plain = (await calculator.Difficulty(path, 0, []))!;
        Assert.True(plain.Parts is { Aim: > 0, Speed: > 0, Reading: not null, Flashlight: null }, plain.Parts.ToString());
        // Flashlight only counts when it is on.
        var dark = (await calculator.Difficulty(path, 0, [Mods.Of("FL")]))!;
        Assert.True(dark.Parts.Flashlight > 0);
        Assert.True(dark.Stars > plain.Stars);
        // No other mode has these, and a rework's rating is not made of osu!'s parts.
        Assert.Equal(new StarParts(null, null, null, null), (await calculator.Difficulty(path, 1, []))!.Parts);
        // A rework's own parts, never osu!'s beside its stars: those it has, and none from an older build.
        using var rework = OfficialCalculator.WithRework("rosu-pp 2021-11", (_, _, _) => RosuHelper.Answer("ok 100 5 1 1 1 0 0 aim=2.5 speed=1.5 flashlight=0.5"));
        Assert.Equal(new StarParts(2.5, 1.5, null, null), (await rework.Difficulty(path, 0, []))!.Parts);
        Assert.Equal(new StarParts(2.5, 1.5, null, 0.5), (await rework.Difficulty(path, 0, [JsonText.From(new { acronym = "FL" })]))!.Parts);
        using var older = OfficialCalculator.WithRework("rosu-pp 2021-11", (_, _, _) => RosuHelper.Answer("ok 100 5 1 1 1 0 0"));
        Assert.Equal(new StarParts(null, null, null, null), (await older.Difficulty(path, 0, []))!.Parts);
    }

    [Fact]
    public async Task A_play_osu_cannot_read_has_no_pp_and_says_why()
    {
        var calculator = Calculator();
        Assert.Null(await calculator.Calculate("missing.osr", "missing.osu"));
        Assert.False(string.IsNullOrEmpty(calculator.LastError));
    }
}

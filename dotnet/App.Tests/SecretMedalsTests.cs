using OsuLocalProfiles.Calc;

namespace OsuLocalProfiles.Tests;

/// <summary>
/// The Hush-Hush medals whose rule was once wrong here, and what must not earn them, each as Osekai
/// (https://inex.osekai.net/medals) has it. The rest of the groups are in <see cref="MedalsTests"/>.
/// </summary>
public sealed class SecretMedalsTests : IDisposable
{
    private const long Start = 1_700_000_000_000;
    private const long Day = 86_400_000;
    private readonly TempDb h = new();
    private readonly TempDirectory temp = new("olp-cs-medals-");
    private int plays;
    private int maps;

    public void Dispose()
    {
        h.Dispose();
        temp.Dispose();
    }

    private static string M(string mods) =>
        "[" + string.Join(",", mods.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(m => $$"""{"acronym":"{{m}}"}""")) + "]";

    private sealed record Beatmap(string Md5, long Id);

    private Beatmap Map(string artist = "Artist", string title = "Title", string version = "Insane", string creator = "Mapper", long? id = null, long? set = null,
        double stars = 5, long? length = null, int mode = 0, int? keys = null, string? osu = null)
    {
        maps++;
        // Read from a file once per MD5, so each map here has one of its own.
        var md5 = Guid.NewGuid().ToString("N");
        var path = osu is null ? null : Path.Combine(temp.Root, md5 + ".osu");
        if (path is not null) File.WriteAllText(path, osu);
        h.Db.Run("""
            INSERT INTO beatmaps (md5, beatmap_id, beatmapset_id, artist, title, version, creator, length_ms, status, playmode, mania_keys, stars, osu_path, cached_at)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, 4, ?, ?, ?, ?, 1)
            """, md5, id ?? 900_000 + maps, set ?? 800_000 + maps, artist, title, version, creator, length, mode, keys, stars, path);
        return new(md5, id ?? 900_000 + maps);
    }

    private void Play(Beatmap map, string mods = "", int mode = 0, double accuracy = .99, int combo = 100, int max = 100, int miss = 0, double stars = 5,
        string grade = "A", long score = 500_000, bool passed = true, string client = "lazer", string? json = null, long? at = null, int hits = 101,
        int status = Status.Ranked)
    {
        plays++;
        h.Db.Run("""
            INSERT INTO scores
              (profile_id, dedupe_key, mode, beatmap_md5, client, mods_json, mods_label, count300, count100, count50, count_geki, count_katu, count_miss,
               accuracy, max_combo, total_score, passed, grade, stars, pp, beatmap_max_combo, map_status, mods_ranked, mods_countable, ranked, beatmap_id, played_at)
             VALUES (?,?,?,?,?,?,'',?,0,0,0,0,?,?,?,?,?,?,?,100,?,?,1,1,1,?,?)
            """, h.ProfileId, $"k{plays}", mode, map.Md5, client, json ?? M(mods), hits, miss, accuracy, combo, score, passed ? 1 : 0, grade, stars, max, status,
            map.Id, at ?? Start + plays * 60_000);
    }

    private bool Has(int id, int mode = 0) =>
        Medals.Compute(h.Db, h.ProfileId, mode, Eligibility.Vanilla).Medals.Single(m => m.Slug == ExtraMedals.Table.Single(d => d.Id == id).Slug).AchievedAt is not null;

    private static string Osu(double cs = 4, double ar = 9, double od = 8, double hp = 5, double bpm = 180, params string[] objects) => $"""
        osu file format v14

        [Difficulty]
        HPDrainRate:{hp.ToString(System.Globalization.CultureInfo.InvariantCulture)}
        CircleSize:{cs.ToString(System.Globalization.CultureInfo.InvariantCulture)}
        OverallDifficulty:{od.ToString(System.Globalization.CultureInfo.InvariantCulture)}
        ApproachRate:{ar.ToString(System.Globalization.CultureInfo.InvariantCulture)}

        [TimingPoints]
        0,{(60000 / bpm).ToString(System.Globalization.CultureInfo.InvariantCulture)},4,2,1,50,1,0

        [HitObjects]
        {(objects.Length == 0 ? "100,100,1000,1,0\n200,100,31000,1,0" : string.Join('\n', objects))}
        """;

    [Theory]
    // 196 Under The Stars, 197 Senseless: the song by that artist, not any of the name.
    [InlineData(196, "Phonetic", "Journey", "X", "HD FL", true)]
    [InlineData(196, "Phonetic", "Journey", "X", "HD", false)]
    [InlineData(197, "Gourski x Himmes", "Silence", "X", "HD", true)]
    [InlineData(197, "Marshmello", "Silence", "X", "HD", false)]
    // 201 Vantage, 219 Regicide, 221 The Future Is Now.
    [InlineData(201, "Culprate & Au5", "Impulse", "X", "", true)]
    [InlineData(219, "Cranky", "Chandelier - King", "X", "", true)]
    [InlineData(219, "Sia", "Chandelier", "X", "", false)]
    [InlineData(221, "Camellia", "Exit This Earth's Atomosphere (Camellia's ''PLANETARY//200STEP'' Remix)", "X", "", true)]
    [InlineData(221, "Camellia", "Exit This Earth's Atomosphere", "X", "", false)]
    // 160 Impeccable: Perfect, not Sudden Death.
    [InlineData(160, "A", "B", "X", "DT PF", true)]
    [InlineData(160, "A", "B", "X", "NC PF", true)]
    [InlineData(160, "A", "B", "X", "DT SD", false)]
    // 136 Afterimage: only those two mods.
    [InlineData(136, "A", "B", "X", "HD HT", true)]
    [InlineData(136, "A", "B", "X", "HD HT EZ", false)]
    // 286 Lightless: Flashlight, on Extra.
    [InlineData(286, "LeaF", "MEPHISTO", "Extra", "FL", true)]
    [InlineData(286, "LeaF", "MEPHISTO", "Insane", "FL", false)]
    // 281 Beast Mode, 225 Valediction: titles as osu! lists them.
    [InlineData(281, "meganeko", "Feral (osu! edit)", "Veracious", "", true)]
    [InlineData(225, "a_hisa", "Alexithymia | Lupinus | Tokei no Heya to Seishin Sekai", "X", "NF", true)]
    // An expert one takes no mod that makes it easier.
    [InlineData(281, "meganeko", "Feral (osu! edit)", "Veracious", "NF", false)]
    // 298 Dark Familiarity.
    [InlineData(298, "Maduk ft. Veela", "Ghost Assassin (Hourglass Bonusmix)", "Lumiere", "HD PF", true)]
    [InlineData(298, "Maduk ft. Veela", "Ghost Assassin (Hourglass Bonusmix)", "Lumiere", "HD", false)]
    public void A_song_medal_asks_for_its_own_song_and_mods(int id, string artist, string title, string version, string mods, bool earned)
    {
        Play(Map(artist, title, version), mods);
        Assert.Equal(earned, Has(id));
    }

    [Fact]
    public void Exquisite_needs_sudden_death_or_perfect_on_both_maps()
    {
        Play(Map());
        Play(Map());
        Assert.False(Has(269));
        Play(Map(), "SD");
        Play(Map(), "PF");
        Assert.True(Has(269));
    }

    [Fact]
    public void Banana_Republic_is_an_SS_and_then_a_lower_accuracy_with_more_score()
    {
        var map = Map();
        Play(map, mode: 2, accuracy: 1, score: 600_000, grade: "X");
        Play(map, mode: 2, accuracy: .999, score: 500_000);
        Assert.False(Has(329, 2));
        Play(map, mode: 2, accuracy: 1, score: 500_000, grade: "X");
        Play(map, mode: 2, accuracy: .999, score: 600_000);
        Assert.True(Has(329, 2));
    }

    [Fact]
    public void Youre_Here_Forever_needs_over_2500_plays()
    {
        var map = Map();
        Play(map, at: Start);
        Play(map, at: Start + 15 * Day);
        Assert.False(Has(302));
        h.Db.Serialized(() =>
        {
            h.Db.Run("BEGIN");
            for (var i = 0; i < 2500; i++) Play(map, at: Start + 15 * Day + i * 1000);
            h.Db.Run("COMMIT");
        });
        Play(map, at: Start + 40 * Day);
        Assert.True(Has(302));
    }

    [Fact]
    public void Mad_Scientist_is_every_difficulty_with_Hidden_and_nothing_easier()
    {
        long[] ids = [2361608, 2387334, 2392194, 2394569, 2396095];
        var maps = ids.Select(id => Map("Thank You Scientist", "Mr. Invisible", id: id, set: 1130581)).ToList();
        foreach (var mods in new[] { "HD", "HD HR", "HD DT", "HD FL", "HD SD" }) Play(maps[0], mods);
        foreach (var map in maps.Skip(1)) Play(map, "HD NF");
        Assert.False(Has(271));
        foreach (var map in maps.Skip(1)) Play(map, "HD");
        Assert.True(Has(271));
    }

    [Fact]
    public void Ten_To_One_is_a_long_pass_and_then_a_short_one()
    {
        var length = Osu(objects: ["100,100,1000,1,0", "200,100,700000,1,0"]);
        var longMap = Map(length: 700_000, osu: length);
        var shortMap = Map(length: 31_000, osu: Osu());
        Play(longMap, passed: false);
        Play(shortMap);
        Assert.False(Has(268));
        Play(longMap);
        Play(shortMap);
        Assert.True(Has(268));
    }

    [Fact]
    public void An_SS_counts_wherever_an_S_does()
    {
        for (var i = 0; i < 4; i++) Play(Map(), grade: i % 2 == 0 ? "X" : "XH");
        Assert.False(Has(15));
        Play(Map(), grade: "SH");
        Assert.True(Has(15));
    }

    [Fact]
    public void Scores_asked_for_are_higher_in_osu_stable()
    {
        var map = Map("Yoko Ishida", "paraparaMAX I");
        Play(map, client: "stable", score: 2_000_000);
        Assert.False(Has(17));
        Play(map, client: "lazer", score: 500_000, mods: "NF");
        Assert.False(Has(17));
        Play(map, client: "stable", score: 3_500_000);
        Assert.True(Has(17));
    }

    [Fact]
    public void Twin_Perspectives_needs_a_ranked_mania_map()
    {
        Play(Map(mode: 3), mode: 3, status: Status.Loved);
        Assert.False(Has(54, 3));
        Play(Map(mode: 3), mode: 3);
        Assert.True(Has(54, 3));
    }

    [Fact]
    public void Medals_about_a_maps_settings_read_its_file()
    {
        // 143: AR, OD and HP 10 with any mods; 145 and 146: 7.2 with Hard Rock, and 240 BPM after the rate.
        Play(Map(osu: Osu(ar: 10, od: 9.9, hp: 10)));
        Assert.False(Has(143));
        Play(Map(osu: Osu(ar: 10, od: 10, hp: 10)));
        Assert.True(Has(143));

        Play(Map(osu: Osu(ar: 8, od: 8, hp: 8, bpm: 150)), "HR DT");
        Play(Map(osu: Osu(ar: 8, od: 8, hp: 8, bpm: 170)), "HR DT", combo: 50);
        Assert.True(Has(145));
        Assert.False(Has(146));

        // 276: as many circles as sliders.
        Play(Map(osu: Osu(objects: ["1,1,1000,1,0", "1,1,2000,1,0", "1,1,3000,2,0,L|9:9,1,50"])));
        Assert.False(Has(276));
        Play(Map(osu: Osu(objects: ["1,1,1000,1,0", "1,1,3000,2,0,L|9:9,1,50"])));
        Assert.True(Has(276));
    }

    [Fact]
    public void Feelin_It_is_a_combo_the_BPM_can_be_divided_by()
    {
        Play(Map(osu: Osu(bpm: 180)), combo: 100);
        Assert.False(Has(176));
        Play(Map(osu: Osu(bpm: 180)), combo: 90);
        Assert.True(Has(176));
    }

    [Theory]
    [InlineData(65, "FL", true)]
    [InlineData(65.01, "FL", false)]
    [InlineData(60, "HD", false)]
    public void Spooked_is_65_percent_or_lower_with_Flashlight(double accuracy, string mods, bool earned)
    {
        Play(Map(), mods, accuracy: accuracy / 100);
        Assert.Equal(earned, Has(178));
    }

    [Fact]
    public void The_Strongest_Ice_Fairy_starts_at_Collab_Advanced()
    {
        Play(Map("UNDEAD CORPORATION", "Frozen", "Normal", id: 1), "FR");
        Assert.False(Has(347));
        Play(Map("UNDEAD CORPORATION", "Frozen", "Collab Advanced", id: 2635979), "FR", combo: 99);
        Assert.False(Has(347));
        Play(Map("UNDEAD CORPORATION", "Frozen", "Collab Advanced", id: 2635979), "FR");
        Assert.True(Has(347));
    }

    [Theory]
    [InlineData("""{"approach_rate":10.5}""", 5, true)]
    [InlineData("""{"approach_rate":10}""", 5, false)]
    [InlineData("""{"approach_rate":10.5,"circle_size":3}""", 5, false)]
    [InlineData("""{"approach_rate":10.5,"circle_size":4}""", 5, true)]
    [InlineData("""{"approach_rate":10.5}""", 3.9, false)]
    public void Up_To_Eleven_sets_something_above_10_and_nothing_below_the_maps_own(string settings, double baseStars, bool earned)
    {
        Play(Map(stars: baseStars, osu: Osu()), json: $$"""[{"acronym":"DA","settings":{{settings}}}]""");
        Assert.Equal(earned, Has(352));
    }

    [Fact]
    public void A_medal_osu_alone_can_decide_says_so()
    {
        var medals = Medals.Compute(h.Db, h.ProfileId, 0, Eligibility.Vanilla).Medals;
        // Quick Draw, Deciduous Arborist, Infectious Enthusiasm, Hotshot, Hamster Wheel and Courier Catapult.
        Assert.Equal(6, medals.Count(m => !m.LocalRulesAvailable));
        Assert.All(medals.Where(m => !m.LocalRulesAvailable), m => Assert.Null(m.AchievedAt));
    }

    /// <summary>The page asks for these after every play: the first version took over half a second on a large profile.</summary>
    [Fact]
    public void Ten_thousand_scores_are_read_once_for_every_mode()
    {
        var list = Enumerable.Range(0, 300).Select(i => Map($"A{i % 40}", $"T{i}")).ToList();
        h.Db.Serialized(() =>
        {
            h.Db.Run("BEGIN");
            for (var i = 0; i < 10_000; i++) Play(list[i % 300]);
            h.Db.Run("COMMIT");
        });
        var earned = ExtraMedals.Earned(h.Db, h.ProfileId, Eligibility.Vanilla);
        // The best of three, and some way above what it takes (about 0.1 s): the machine may be busy.
        var fastest = Enumerable.Range(0, 3).Min(_ =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ExtraMedals.Earned(h.Db, h.ProfileId, Eligibility.Vanilla);
            return watch.ElapsedMilliseconds;
        });
        Assert.InRange(fastest, 0, 1_500);
        Assert.Equal(
            Medals.EarnedCount(h.Db, h.ProfileId, Eligibility.Vanilla),
            Medals.EarnedCount(h.Db, h.ProfileId, Eligibility.Vanilla, extras: earned));
    }
}

using OsuLocalProfiles.Calc;

namespace OsuLocalProfiles.Tests;

/// <summary>test/medals.test.ts, the families' rules.</summary>
public class MedalsTests
{
    private sealed class Harness : IDisposable
    {
        public TempDb H { get; } = new();
        private int n;

        public void Add(int combo = 100, int? beatmapMaxCombo = null, int miss = 0, double? stars = 5.0, int hits = 100,
            bool passed = true, int mode = 0, double? pp = 100, string? md5 = null, long? at = null, string mods = "[]",
            string client = "lazer", int status = Status.Ranked, bool modsRanked = true, long? beatmapId = null)
        {
            n++;
            H.Db.Run("""
                INSERT INTO scores
                  (profile_id, dedupe_key, mode, beatmap_md5, client, mods_json, mods_label,
                   count300, count100, count50, count_geki, count_katu, count_miss,
                   accuracy, max_combo, total_score, passed, grade, stars, pp,
                   beatmap_max_combo, map_status, mods_ranked, mods_countable, ranked, beatmap_id, played_at)
                 VALUES (?,?,?,?,?,?,'',?,0,0,0,0,?,0.99,?,500000,?,'S',?,?,?,?,?,1,1,?,?)
                """,
                H.ProfileId, $"key-{n}", mode, md5 ?? $"md5-{n}", client, mods, hits, miss, combo, passed ? 1 : 0,
                stars, pp, beatmapMaxCombo, status, modsRanked ? 1 : 0, beatmapId, at ?? 1_700_000_000_000 + n * 60_000);
        }

        public MedalSummary Medals(int mode = 0) => OsuLocalProfiles.Calc.Medals.Compute(H.Db, H.ProfileId, mode, Eligibility.Vanilla);

        public List<string> Earned(int mode = 0, string? containing = null) =>
            [.. Medals(mode).Medals.Where(m => m.AchievedAt is not null).Select(m => m.Slug)
                .Where(s => containing is null || s.Contains(containing)).Order(StringComparer.Ordinal)];

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public void An_empty_profile_has_every_medal_locked_and_none_missing()
    {
        using var h = new Harness();
        var summary = h.Medals();
        Assert.Equal(0, summary.Earned);
        // The extra groups include global medals and medals restricted to this mode.
        Assert.Equal(45 + ExtraMedals.Table.Count(d => d.Mode is null or 0), summary.Total);
    }

    [Fact]
    public void Combo_medals_unlock_at_their_thresholds_and_are_dated_by_the_first_play_to_reach_them()
    {
        using var h = new Harness();
        h.Add(combo: 499, at: 1000);
        Assert.Empty(h.Earned(containing: "osu-combo"));
        h.Add(combo: 600, at: 2000);
        h.Add(combo: 2000, at: 3000);
        Assert.Equal(["osu-combo-1000", "osu-combo-2000", "osu-combo-500", "osu-combo-750"], h.Earned(containing: "osu-combo"));
        Assert.Equal(2000L, h.Medals().Medals.Single(m => m.Slug == "osu-combo-500").AchievedAt);
    }

    [Fact]
    public void Families_come_in_osus_own_ordering()
    {
        using var h = new Harness();
        h.Add(combo: 250);
        Assert.Equal(["intro", "combo", "plays", "rank", "pass", "fc"],
            h.Medals().Medals.Where(m => m.Grouping is "Mod Introduction" or "Skill & Dedication").Select(m => m.Family).Distinct());
    }

    [Fact]
    public void Each_star_medal_is_its_own_band()
    {
        using var h = new Harness();
        h.Add(stars: 5.9, combo: 1);
        Assert.Equal(["osu-skill-pass-5"], h.Earned(containing: "skill-pass"));
        h.Add(stars: 2.0, combo: 1);
        Assert.Equal(["osu-skill-pass-2", "osu-skill-pass-5"], h.Earned(containing: "skill-pass"));
    }

    [Fact]
    public void Below_one_star_beyond_the_last_failed_or_unrated_earns_no_star_medal()
    {
        using var h = new Harness();
        h.Add(stars: 0.8, combo: 1);
        h.Add(stars: 11.2, combo: 1);
        h.Add(stars: 9.5, passed: false, combo: 1);
        h.Add(stars: null, combo: 1);
        Assert.Empty(h.Earned(containing: "skill"));
    }

    [Fact]
    public void Star_medals_are_for_ranked_and_approved_maps_only()
    {
        using var h = new Harness();
        h.Add(stars: 1.5, status: Status.Loved);
        h.Add(stars: 2.5, status: Status.Qualified);
        h.Add(stars: 3.5, status: Status.Graveyard);
        h.Add(stars: 4.5, status: Status.Approved);
        Assert.Equal(["osu-skill-pass-4"], h.Earned(containing: "skill"));
    }

    [Fact]
    public void Difficulty_reduction_automation_and_unranked_mods_earn_no_star_medal()
    {
        using var h = new Harness();
        foreach (var acronym in new[] { "EZ", "NF", "HT", "DC", "SO", "RX", "AP", "AT", "CN" })
        {
            h.Add(stars: 7.5, mods: $"[{{\"acronym\":\"{acronym}\"}}]", combo: 500, beatmapMaxCombo: 500);
        }
        h.Add(stars: 8.5, mods: """[{"acronym":"DT","settings":{"speed_change":1.3}}]""", modsRanked: false);
        Assert.Empty(h.Earned(containing: "skill"));
        // A play that could never earn a star FC is not counted as an unknown one.
        Assert.Equal(0, h.Medals().FcUnknown);

        h.Add(stars: 7.5, mods: """[{"acronym":"HD"},{"acronym":"DT"}]""", combo: 500, beatmapMaxCombo: 500);
        Assert.Equal(["osu-skill-fc-7", "osu-skill-pass-7"], h.Earned(containing: "skill"));
    }

    [Fact]
    public void Mania_key_mods_and_taikos_exempt_beatmap_earn_no_star_medal()
    {
        using var h = new Harness();
        foreach (var acronym in new[] { "4K", "7K", "10K", "DS" }) h.Add(mode: 3, stars: 3.5, mods: $"[{{\"acronym\":\"{acronym}\"}}]");
        Assert.Empty(h.Earned(3, "skill"));
        h.Add(mode: 3, stars: 3.5, mods: """[{"acronym":"MR"}]""");
        Assert.Equal(["mania-skill-pass-3"], h.Earned(3, "skill"));

        h.Add(mode: 1, stars: 2.5, beatmapId: 19990);
        Assert.Empty(h.Earned(1, "skill"));
        h.Add(mode: 0, stars: 2.5, beatmapId: 19990);
        Assert.Equal(["osu-skill-pass-2"], h.Earned(0, "skill"));
    }

    [Fact]
    public void A_full_combo_needs_the_whole_combo_and_no_miss_and_an_unknown_maximum_is_reported()
    {
        using var h = new Harness();
        h.Add(stars: 3.2, combo: 400, beatmapMaxCombo: 500);
        h.Add(stars: 3.2, miss: 1, combo: 500, beatmapMaxCombo: 500);
        Assert.Empty(h.Earned(containing: "-fc-"));
        Assert.Equal(0, h.Medals().FcUnknown);
        h.Add(stars: 3.2, combo: 500, beatmapMaxCombo: 500);
        Assert.Equal(["osu-skill-fc-3"], h.Earned(containing: "-fc-"));
        h.Add(stars: 6.5, combo: 900);
        Assert.Equal(1, h.Medals().FcUnknown);
        Assert.Contains("osu-skill-pass-6", h.Earned());
    }

    [Fact]
    public void A_Mod_Introduction_medal_needs_that_mod_alone_at_its_defaults()
    {
        static bool Earns(object rule, int ruleset, string client, params object[] mods) =>
            Medals.EarnsIntroMedal(JsonText.From(rule), [.. mods.Select(JsonText.From)], ruleset, client);
        var hr = new { mod = "HR" };
        Assert.True(Earns(hr, 0, "lazer", new { acronym = "HR" }));
        Assert.False(Earns(hr, 0, "lazer", new { acronym = "HR" }, new { acronym = "HD" }));
        Assert.False(Earns(hr, 0, "lazer"));
        Assert.True(Earns(hr, 0, "stable", new { acronym = "HR" }, new { acronym = "CL" }));
        Assert.True(Earns(hr, 0, "lazer", new { acronym = "HR" }, new { acronym = "TD" }));
        Assert.False(Earns(new { mod = "DT" }, 0, "lazer", new { acronym = "DT", settings = new { speed_change = 1.2 } }));
        Assert.False(Earns(new { mod = "DT" }, 0, "lazer", new { acronym = "NC" }));
        Assert.True(Earns(new { mod = "SO", ruleset = 0 }, 0, "lazer", new { acronym = "SO" }));
        Assert.False(Earns(new { mod = "SO", ruleset = 0 }, 1, "lazer", new { acronym = "SO" }));
        // Conversion and Fun are lazer's, and take the ruleset's own mod types.
        Assert.True(Earns(new { type = "Conversion" }, 0, "lazer", new { acronym = "MR" }, new { acronym = "HD" }));
        Assert.True(Earns(new { type = "Conversion" }, 3, "lazer", new { acronym = "4K" }));
        Assert.False(Earns(new { type = "Conversion" }, 0, "stable", new { acronym = "MR" }));
    }

    [Fact]
    public void Mod_Introduction_medals_come_from_any_mode_and_only_passes()
    {
        using var h = new Harness();
        h.Add(mods: """[{"acronym":"HD"}]""", passed: false);
        Assert.Null(h.Medals().Medals.Single(m => m.Slug == "all-intro-hidden").AchievedAt);
        h.Add(mods: """[{"acronym":"HD"}]""", mode: 1, at: 1_700_000_500_000);
        foreach (var mode in new[] { 0, 1, 3 })
        {
            var medal = h.Medals(mode).Medals.Single(m => m.Slug == "all-intro-hidden");
            Assert.Equal(1_700_000_500_000L, medal.AchievedAt);
            Assert.Equal("Mod Introduction", medal.Grouping);
        }
    }

    [Fact]
    public void A_medal_imported_from_osu_is_earned_on_its_date_unless_a_play_here_was_first()
    {
        using var h = new Harness();
        h.Add(combo: 600, at: 5000);
        h.H.Db.Run("INSERT INTO imported_medals (profile_id, slug, achieved_at, imported_at) VALUES (?, 'osu-combo-500', 9000, 1), (?, 'osu-combo-750', 7000, 1)",
            h.H.ProfileId, h.H.ProfileId);
        var medals = h.Medals().Medals;
        var kept = medals.Single(m => m.Slug == "osu-combo-500");
        Assert.Equal(5000L, kept.AchievedAt);
        Assert.False(kept.FromOsu);
        var borrowed = medals.Single(m => m.Slug == "osu-combo-750");
        Assert.Equal(7000L, borrowed.AchievedAt);
        Assert.True(borrowed.FromOsu);
        Assert.Null(borrowed.EarnedOn);
    }

    /// <summary>Every group but Mod Introduction was once written as Skill & Dedication.</summary>
    [Fact]
    public void An_export_names_each_medals_own_group()
    {
        using var h = new Harness();
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "web", "i18n"))) root = Path.GetDirectoryName(root)!;
        var table = Export.Tables.MedalsTable(h.H.Db, h.H.ProfileId, Eligibility.Vanilla, new Translator(Path.Combine(root, "web"), "en"));
        var groups = table.Rows.ToDictionary(r => ((string)r[0]!, (string)r[3]!), r => (string)r[1]!);
        foreach (var mode in new[] { 0, 1, 2, 3 })
            foreach (var medal in h.Medals(mode).Medals) Assert.Equal(medal.Grouping, groups[(medal.Name, medal.Description)]);
    }

    [Fact]
    public void Pack_completion_uses_distinct_sets_visible_passes_and_the_correct_mode()
    {
        using var h = new Harness();
        var definition = ExtraMedals.Table.First(d => d.Grouping == "Beatmap Packs" && d.Packs.Any(p => p.Mode == 0));
        var pack = definition.Packs.First(p => p.Mode == 0);
        for (var i = 0; i < pack.Sets.Length; i++)
        {
            var md5 = $"pack-{i}";
            h.H.Db.Run("INSERT INTO beatmaps (md5, beatmapset_id, cached_at) VALUES (?, ?, 1)", md5, pack.Sets[i]);
            h.Add(md5: md5, mode: 0, at: 1000 + i);
        }
        Medal Medal() => h.Medals().Medals.Single(m => m.Slug == definition.Slug);
        Assert.Equal(1000L + pack.Sets.Length - 1, Medal().AchievedAt);
        h.H.Db.Run("UPDATE scores SET hidden_at = 1 WHERE beatmap_md5 = ?", $"pack-{pack.Sets.Length - 1}");
        Assert.Null(Medal().AchievedAt);
        h.Add(md5: $"pack-{pack.Sets.Length - 1}", mode: 1);
        Assert.Null(Medal().AchievedAt);
    }

    [Fact]
    public void Challenge_packs_require_the_selected_difficulty_and_no_reduction_mods()
    {
        using var h = new Harness();
        var definition = ExtraMedals.Table.First(d => d.Grouping == "Beatmap Challenge Packs");
        var pack = definition.Packs.Single();
        foreach (var set in pack.Sets)
        {
            var id = pack.Difficulties[set.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            h.Add(beatmapId: id, mods: """[{"acronym":"EZ"}]""");
        }
        Assert.Null(h.Medals().Medals.Single(m => m.Slug == definition.Slug).AchievedAt);
        foreach (var set in pack.Sets)
            h.Add(beatmapId: pack.Difficulties[set.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        Assert.NotNull(h.Medals().Medals.Single(m => m.Slug == definition.Slug).AchievedAt);
    }

    [Fact]
    public void Spotlights_cannot_be_completed_by_combining_modes()
    {
        using var h = new Harness();
        var definition = ExtraMedals.Table.First(d => d.Grouping == "Beatmap Spotlights");
        var pack = definition.Packs.First(p => p.Mode == 1);
        for (var i = 0; i < pack.Sets.Length; i++)
        {
            var md5 = $"spotlight-{i}";
            h.H.Db.Run("INSERT INTO beatmaps (md5, beatmapset_id, cached_at) VALUES (?, ?, 1)", md5, pack.Sets[i]);
            h.Add(md5: md5, mode: i == 0 ? 1 : 2);
        }
        Medal Medal() => h.Medals().Medals.Single(m => m.Slug == definition.Slug);
        Assert.Null(Medal().AchievedAt);
        for (var i = 1; i < pack.Sets.Length; i++) h.Add(md5: $"spotlight-{i}", mode: 1);
        Assert.NotNull(Medal().AchievedAt);
    }

    [Fact]
    public void Secret_medals_check_mods_status_and_expert_restrictions()
    {
        using var h = new Harness();
        const string mods = """[{"acronym":"HD"},{"acronym":"FL"},{"acronym":"EZ"}]""";
        h.Add(stars: 4.5, combo: 500, beatmapMaxCombo: 500, mods: mods, status: Status.Graveyard);
        h.Add(stars: 4.5, combo: 500, beatmapMaxCombo: 500, mods: mods);
        var medals = h.Medals().Medals;
        Assert.NotNull(medals.Single(m => m.Slug == "osu-secret-eclipse").AchievedAt);
        Assert.Null(medals.Single(m => m.Slug == "all-secret-youcanthide").AchievedAt);
        h.Add(stars: 4.5, combo: 500, beatmapMaxCombo: 500, mods: """[{"acronym":"HD"},{"acronym":"FL"}]""");
        Assert.NotNull(h.Medals().Medals.Single(m => m.Slug == "all-secret-youcanthide").AchievedAt);
    }

    private static Medal Secret(Harness h, int id, int mode = 0) =>
        h.Medals(mode).Medals.Single(m => m.Slug == ExtraMedals.Table.Single(d => d.Id == id).Slug);

    private static void Map(Harness h, string md5, long map, long set, string artist = "", string title = "", string creator = "")
    {
        h.H.Db.Run("""
            INSERT INTO beatmaps (md5, beatmap_id, beatmapset_id, artist, title, creator, cached_at)
            VALUES (?, ?, ?, ?, ?, ?, 1)
            """, md5, map, set, artist, title, creator);
    }

    [Fact]
    public void Retry_medals_require_scored_failures_and_a_later_pass()
    {
        using var h = new Harness();
        for (int i = 0; i < 100; i++) h.Add(beatmapId: 123, passed: false, at: 1000 + i);
        Assert.Null(Secret(h, 43).AchievedAt);
        h.Add(beatmapId: 123, at: 1200);
        Assert.Equal(1200L, Secret(h, 43).AchievedAt);
        h.H.Db.Run("UPDATE scores SET hidden_at = 1 WHERE beatmap_id = 123 AND played_at = 1000");
        Assert.Null(Secret(h, 43).AchievedAt);

        Map(h, "persist", 456, 789, "Thaehan", "Never Give Up");
        for (int i = 0; i < 5; i++) h.Add(md5: "persist", passed: false, at: 2000 + i);
        h.Add(md5: "persist", at: 2010);
        Assert.Equal(2010L, Secret(h, 270).AchievedAt);
        h.H.Db.Run("UPDATE scores SET total_score = 9999 WHERE beatmap_md5 = 'persist' AND passed = 0");
        Assert.Null(Secret(h, 270).AchievedAt);
    }

    [Fact]
    public void Internment_requires_the_three_combos_in_order_without_intervening_plays()
    {
        using var h = new Harness();
        h.Add(beatmapId: 3022086, combo: 255, passed: false, at: 1000);
        h.Add(beatmapId: 3022086, combo: 104, passed: false, at: 2000);
        h.Add(beatmapId: 3022086, combo: 108, passed: false, at: 3000);
        Assert.Null(Secret(h, 323).AchievedAt);
        h.Add(beatmapId: 4052455, combo: 243, passed: false, at: 4000);
        h.Add(beatmapId: 4052455, combo: 76, passed: false, at: 5000);
        h.Add(beatmapId: 4052455, combo: 133, at: 6000);
        Assert.Equal(6000L, Secret(h, 323).AchievedAt);
    }

    [Fact]
    public void Map_list_medals_use_distinct_sets_or_difficulties_in_standard()
    {
        using var h = new Harness();
        foreach (var set in new long[] { 744593, 959688, 935098, 1016769 })
        {
            var md5 = $"aha-{set}";
            Map(h, md5, set + 1, set);
            h.Add(md5: md5, mode: 1);
        }
        Assert.Null(Secret(h, 224).AchievedAt);
        foreach (var set in new long[] { 744593, 959688, 935098, 1016769 }) h.Add(md5: $"aha-{set}");
        Assert.NotNull(Secret(h, 224).AchievedAt);
        foreach (var id in new long[] { 2719462, 3333745, 3890723 }) h.Add(beatmapId: id);
        Assert.NotNull(Secret(h, 307).AchievedAt);
    }

    [Fact]
    public void Identity_and_accuracy_challenge_use_the_actual_settings()
    {
        using var h = new Harness();
        h.Add(combo: 123);
        Assert.Null(Secret(h, 328).AchievedAt);
        h.H.Db.Run("INSERT INTO profile_settings (profile_id, key, value) VALUES (?, 'linkedUserId', '123')", h.H.ProfileId);
        Assert.NotNull(Secret(h, 328).AchievedAt);
        h.Add(mods: """[{"acronym":"AC","settings":{"minimum_accuracy":0.98}}]""");
        Assert.Null(Secret(h, 346).AchievedAt);
        h.Add(mods: """[{"acronym":"AC","settings":{"minimum_accuracy":0.99}}]""");
        Assert.NotNull(Secret(h, 346).AchievedAt);
    }

    [Fact]
    public void Reflection_medals_depend_on_the_other_medals_date_and_mod()
    {
        using var h = new Harness();
        Map(h, "wake", 1, 2, "Sad Keyboard Guy & Gardens", "Waking Shadows feat. eili");
        Map(h, "lies", 3, 4, "Imy feat. Natsume Itsuki", "Lies playing Truth");
        h.Add(md5: "wake", mods: """[{"acronym":"HR"}]""", at: 1000);
        Assert.Null(Secret(h, 357).AchievedAt);
        h.Add(md5: "lies", at: 2000);
        h.Add(md5: "wake", at: 3000);
        Assert.Null(Secret(h, 357).AchievedAt);
        h.Add(md5: "wake", mods: """[{"acronym":"HR"}]""", at: 4000);
        Assert.Equal(2000L, Secret(h, 358).AchievedAt);
        Assert.Equal(4000L, Secret(h, 357).AchievedAt);
    }

    [Fact]
    public void Hospitality_needs_a_known_guest_and_a_different_map_by_that_mapper()
    {
        using var h = new Harness();
        Map(h, "guest", 1, 10, creator: "Mapper");
        Map(h, "host", 2, 20, creator: "Mapper");
        h.H.Db.Run("INSERT INTO beatmapset_details (beatmapset_id, data, fetched_at) VALUES (10, ?, 1)",
            """{"creator":"Host","userId":50}""");
        h.Add(md5: "guest", mods: """[{"acronym":"NF"}]""", at: 1000);
        h.Add(md5: "host", at: 2000);
        Assert.Null(Secret(h, 303).AchievedAt);
        h.Add(md5: "guest", at: 3000);
        h.Add(md5: "host", at: 4000);
        Assert.Equal(4000L, Secret(h, 303).AchievedAt);
    }

    [Fact]
    public void Unwilted_requires_a_previous_perfect_full_combo_and_a_year_without_a_better_play()
    {
        using var h = new Harness();
        h.Add(beatmapId: 55, combo: 100, beatmapMaxCombo: 100, at: 1000);
        h.H.Db.Run("UPDATE scores SET accuracy = 1");
        h.Add(beatmapId: 55, combo: 100, beatmapMaxCombo: 100, at: 1000 + 365L * 86400000);
        h.H.Db.Run("UPDATE scores SET accuracy = 1");
        Assert.NotNull(Secret(h, 334).AchievedAt);
        h.Add(beatmapId: 55, passed: false, at: 1000 + 365L * 86400000 - 1000);
        Assert.Null(Secret(h, 334).AchievedAt);
    }

    [Fact]
    public void Pioneer_requires_consecutive_passes_with_the_specified_accuracy_digits()
    {
        using var h = new Harness();
        Map(h, "earth", 1, 10, "II-L feat. amelie xoxo", "THE EARTH");
        Map(h, "space", 2, 20, "Camellia", "Exit This Earth's Atomosphere");
        Map(h, "angel", 3, 30, "False Noise", "Space Angel");
        h.Add(md5: "earth", at: 1000);
        h.Add(md5: "space", at: 2000);
        h.Add(md5: "angel", at: 3000);
        h.H.Db.Run("UPDATE scores SET accuracy = CASE beatmap_md5 WHEN 'earth' THEN .9912 WHEN 'space' THEN .9904 ELSE .9961 END");
        Assert.Equal(3000L, Secret(h, 342).AchievedAt);
        h.H.Db.Run("UPDATE scores SET passed = 0 WHERE beatmap_md5 = 'space'");
        Assert.Null(Secret(h, 342).AchievedAt);
    }
}

namespace OsuLocalProfiles.Cloud;

/// <summary>
/// GitHub Pages' auto-update: with it on, a published profile's page is published again once new
/// scores have stopped arriving for <see cref="Quiet"/>, so a session of plays is one publish. The
/// copy is built the way Save as a web page builds it (<c>build</c>), and a failure is shown in
/// Settings until the next publish works.
/// </summary>
internal sealed class PagesAutoUpdate : IDisposable
{
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(1);

    private readonly GitHubPages pages;
    private readonly Func<long, Task<PageContent>> build;
    private readonly Func<long> active;
    private readonly HashSet<long> played = [];
    private readonly Timer timer;

    public PagesAutoUpdate(GitHubPages pages, Func<long> active, Func<long, Task<PageContent>> build)
    {
        this.pages = pages;
        this.active = active;
        this.build = build;
        timer = new Timer(_ => _ = Run(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The profiles with a page. One published before pages were kept by profile was the current one's.</summary>
    private long[] Published(GitHubAccount account) => account.Pages is { Count: > 0 } kept ? [.. kept.Select(p => p.ProfileId)] : [active()];

    /// <summary>A new score was set: publish once plays stop arriving, if auto-update is on and that profile has a page.</summary>
    public void ScoreSet(long profileId)
    {
        if (pages.Account is not { AutoUpdate: true } account || !Published(account).Contains(profileId)) return;
        lock (played) played.Add(profileId);
        timer.Change(Quiet, Timeout.InfiniteTimeSpan);
    }

    internal async Task Run()
    {
        long[] due;
        lock (played)
        {
            due = [.. played];
            played.Clear();
        }
        if (pages.Account is not { AutoUpdate: true } account) return;
        var published = Published(account);
        try
        {
            var contents = new List<PageContent>();
            foreach (var profile in due.Where(published.Contains)) contents.Add(await build(profile));
            if (contents.Count > 0) await pages.Publish(contents, published);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Publish records its own; a copy that couldn't be built is said here.
            pages.Fail(e.Message);
        }
    }

    public void Dispose() => timer.Dispose();
}

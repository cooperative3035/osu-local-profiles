using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OsuLocalProfiles.Cloud;

/// <summary>Who is signed in to GitHub, and where their page went: <c>data/github.json</c>.</summary>
internal sealed record GitHubAccount(string Token, string Login, string? Repo = null, bool AutoUpdate = false,
    double? PublishedAt = null, string? PageUrl = null, List<ProfilePage>? Pages = null);

/// <summary>
/// One profile's page in the repository. <c>Path</c> is its folder, or empty for the site's own
/// address, and stays the same whatever the profile is renamed to, so a link sent out keeps working.
/// </summary>
internal sealed record ProfilePage(long ProfileId, string Path, double? PublishedAt = null);

/// <summary>A page to publish: the profile, its name (for a first page's address) and the page itself.</summary>
internal sealed record PageContent(long ProfileId, string Name, string Html);

/// <summary>A profile's page as Settings shows it.</summary>
internal sealed record PageView(long ProfileId, string Url, double? PublishedAt);

/// <summary>A sign-in waiting for its code to be entered on github.com.</summary>
internal sealed record GitHubSignIn(string UserCode, string VerificationUri, double ExpiresAt);

/// <summary>GitHub Pages as Settings shows it.</summary>
internal sealed record GitHubState(bool Connected, string? Login, string? Repo, string? PageUrl, bool AutoUpdate,
    double? PublishedAt, GitHubSignIn? SignIn, string? Error, bool Publishing, List<PageView> Pages);

/// <summary>
/// The profile page on the player's own GitHub Pages: signed in with GitHub's device flow (a code
/// entered on github.com, no password through the app), then a repository of theirs,
/// <see cref="RepoName"/>, holding the page's share copy as <c>index.html</c> with Pages turned on.
/// Other profiles' pages go beside it, each an <c>index.html</c> in a folder of its own.
/// Only ever on request (or after a new score, with auto-update on). A repository of that name the
/// app didn't make is never written to.
/// </summary>
internal sealed class GitHubPages(HttpClient http, string dataDir)
{
    public const string RepoName = "osu-profile";

    /// <summary>The branch the page is published from.</summary>
    public const string Branch = "gh-pages";

    /// <summary>In the repository's description, so a repository of the same name the app didn't make is left alone.</summary>
    public const string Marker = "published by osu! local profiles";

    private const string Api = "https://api.github.com";

    /// <summary>A field with nothing in it isn't sent: GitHub reads <c>"sha": null</c> as a sha.</summary>
    private static readonly JsonSerializerOptions LeaveOutNulls = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly object gate = new();
    private GitHubSignIn? signIn;
    private string? error;
    private CancellationTokenSource? polling;
    private readonly SemaphoreSlim publishGate = new(1, 1);
    private bool publishing;

    private string AccountFile => Path.Combine(dataDir, "github.json");

    public GitHubAccount? Account => CloudFile.Read<GitHubAccount>(AccountFile);

    public GitHubState State()
    {
        var account = Account;
        lock (gate)
        {
            return new GitHubState(account is not null, account?.Login, account?.Repo, account?.PageUrl, account?.AutoUpdate ?? false,
                account?.PublishedAt, signIn, error, publishing,
                [.. (account?.Pages ?? []).Select(p => new PageView(p.ProfileId, PageUrl(account!, p.Path), p.PublishedAt))]);
        }
    }

    /// <summary>
    /// Ask GitHub for a code for the person to enter at github.com/login/device; the sign-in finishes
    /// in the background once they have, and <see cref="State"/> says so.
    /// </summary>
    public async Task<GitHubSignIn> StartSignIn()
    {
        polling?.Cancel();
        var body = await Form("https://github.com/login/device/code", new() { ["client_id"] = CloudClients.GitHubClientId, ["scope"] = "public_repo" });
        var deviceCode = Str(body, "device_code") ?? throw new InvalidOperationException(Str(body, "error_description") ?? "GitHub didn't start a sign-in");
        var started = new GitHubSignIn(Str(body, "user_code") ?? "", Str(body, "verification_uri") ?? "https://github.com/login/device",
            Js.Now() + Num(body, "expires_in", 900) * 1000);
        lock (gate)
        {
            signIn = started;
            error = null;
        }
        var cts = polling = new CancellationTokenSource();
        _ = Task.Run(() => Poll(deviceCode, Num(body, "interval", 5), started.ExpiresAt, cts.Token));
        return started;
    }

    /// <summary>Ask, as often as GitHub allows, whether the code has been entered.</summary>
    private async Task Poll(string deviceCode, double interval, double until, CancellationToken stop)
    {
        try
        {
            while (Js.Now() < until)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), stop);
                var body = await Form("https://github.com/login/oauth/access_token", new()
                {
                    ["client_id"] = CloudClients.GitHubClientId,
                    ["device_code"] = deviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                });
                if (Str(body, "access_token") is { Length: > 0 } token)
                {
                    var login = await Login(token);
                    // Another account starts afresh; the same one keeps where its page is.
                    var kept = Account is { } before && before.Login == login ? before with { Token = token } : new GitHubAccount(token, login);
                    CloudFile.Write(AccountFile, kept);
                    lock (gate) signIn = null;
                    return;
                }
                switch (Str(body, "error"))
                {
                    case "authorization_pending":
                        continue;
                    case "slow_down":
                        interval = Num(body, "interval", interval + 5);
                        continue;
                    case "access_denied":
                        EndSignIn("Sign-in was cancelled on GitHub.");
                        return;
                    case "expired_token":
                        EndSignIn("The code expired before it was entered. Connect again.");
                        return;
                    default:
                        EndSignIn(Str(body, "error_description") ?? "GitHub refused the sign-in.");
                        return;
                }
            }
            EndSignIn("The code expired before it was entered. Connect again.");
        }
        catch (OperationCanceledException)
        {
            /* a new sign-in, or Disconnect */
        }
        catch (HttpRequestException e)
        {
            EndSignIn($"Couldn't reach GitHub: {e.Message}");
        }
    }

    /// <summary>What went wrong with the last sign-in or publish, for Settings; null clears it.</summary>
    public void Fail(string? message)
    {
        lock (gate) error = message;
    }

    private void EndSignIn(string message)
    {
        lock (gate)
        {
            signIn = null;
            error = message;
        }
    }

    /// <summary>Forget the sign-in. GitHub keeps the grant until revoked at github.com/settings/applications.</summary>
    public void Disconnect()
    {
        polling?.Cancel();
        CloudFile.Delete(AccountFile);
        lock (gate)
        {
            signIn = null;
            error = null;
        }
    }

    public void SetAutoUpdate(bool on)
    {
        if (Account is { } account) CloudFile.Write(AccountFile, account with { AutoUpdate = on });
    }

    private static string SiteUrl(GitHubAccount account) =>
        account.PageUrl ?? $"https://{account.Login.ToLowerInvariant()}.github.io/{account.Repo ?? RepoName}/";

    private static string PageUrl(GitHubAccount account, string path) => path.Length == 0 ? SiteUrl(account) : $"{SiteUrl(account)}{path}/";

    /// <summary>
    /// Publish <paramref name="contents"/>, and take down the page of any profile not in
    /// <paramref name="keep"/>: the repository made the first time, the pages written in one commit,
    /// Pages turned on. The site's address, which GitHub can take a minute to serve after the first
    /// publish.
    /// </summary>
    public async Task<string> Publish(IReadOnlyList<PageContent> contents, IReadOnlyCollection<long> keep)
    {
        await publishGate.WaitAsync();
        lock (gate) publishing = true;
        try
        {
            var url = await PublishNow(contents, keep);
            Fail(null);
            return url;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            Fail(e is HttpRequestException or TaskCanceledException ? $"Couldn't reach GitHub: {e.Message}" : e.Message);
            throw;
        }
        finally
        {
            lock (gate) publishing = false;
            publishGate.Release();
        }
    }

    /// <summary>
    /// The pages the site will have: those kept, then the new ones. The first page ever has the site's
    /// own address, and each one after it a folder named for the profile.
    /// </summary>
    internal static List<ProfilePage> Plan(IReadOnlyList<ProfilePage> before, IReadOnlyList<PageContent> contents, IReadOnlyCollection<long> keep)
    {
        var pages = before.Where(p => keep.Contains(p.ProfileId)).ToList();
        foreach (var content in contents.Where(c => keep.Contains(c.ProfileId) && pages.All(p => p.ProfileId != c.ProfileId)))
        {
            // Not a path in use before either: another profile's old link must not start showing this one.
            var taken = before.Concat(pages).Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
            var path = "";
            if (taken.Count > 0)
            {
                var name = Slug(content.Name) is { Length: > 0 } slug ? slug : $"profile-{content.ProfileId}";
                path = name;
                for (var n = 2; taken.Contains(path); n++) path = $"{name}-{n}";
            }
            pages.Add(new ProfilePage(content.ProfileId, path));
        }
        return pages;
    }

    /// <summary>A profile's name as a folder: lower case letters and digits, a dash for anything else.</summary>
    internal static string Slug(string name)
    {
        var plain = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(c)) plain.Append(char.ToLowerInvariant(c));
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark
                && plain.Length > 0 && plain[^1] != '-') plain.Append('-');
        }
        return plain.ToString().Trim('-');
    }

    private static string FileOf(string path) => path.Length == 0 ? "index.html" : $"{path}/index.html";

    private async Task<string> PublishNow(IReadOnlyList<PageContent> contents, IReadOnlyCollection<long> keep)
    {
        var account = Account ?? throw new InvalidOperationException("Not connected to GitHub.");
        var before = account.Pages ?? [];
        var plan = Plan(before, contents, keep);
        if (plan.Count == 0) throw new InvalidOperationException("No profile was picked.");
        var repo = account.Repo ?? RepoName;
        var owner = account.Login;
        var pageUrl = $"https://{owner.ToLowerInvariant()}.github.io/{repo}/";

        var (status, existing) = await Call(account, HttpMethod.Get, $"/repos/{owner}/{repo}");
        if (status == 404)
        {
            var (made, created) = await Call(account, HttpMethod.Post, "/user/repos", new
            {
                name = repo,
                description = $"My osu! profile, {Marker}",
                homepage = pageUrl,
                auto_init = true,
                has_issues = false,
                has_projects = false,
                has_wiki = false,
            });
            if (made != 201) throw Refused("create the repository", created);
        }
        else if (status == 200)
        {
            if (account.Repo is null && !(Str(existing, "description") ?? "").Contains(Marker, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"You already have a repository called {repo} that this app didn't make, so it was left alone.");
            }
        }
        else
        {
            throw Refused("read the repository", existing);
        }

        const string branch = Branch;
        var hasPages = status == 200 && HasPages(existing);
        var (hasBranch, head) = await Call(account, HttpMethod.Get, $"/repos/{owner}/{repo}/git/ref/heads/{branch}");
        if (hasBranch is not (200 or 404)) throw Refused("read the page's branch", head);

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var content in contents.Where(c => keep.Contains(c.ProfileId)))
        {
            files[plan.First(p => p.ProfileId == content.ProfileId).Path] = await Blob(account, owner, repo, content.Html);
        }
        var gone = before.Select(p => p.Path).Except(plan.Select(p => p.Path)).ToList();
        // The site's own address always has a page, or a link to it would stop working: with its
        // profile taken down, the next one's shows there as well as in its own folder.
        if (plan.All(p => p.Path.Length > 0))
        {
            gone.Remove("");
            if (files.TryGetValue(plan[0].Path, out var next)) files[""] = next;
        }

        if (hasBranch == 404)
        {
            if (!files.ContainsKey("")) files[""] = files.Values.First();
            await FirstCommit(account, owner, repo, files);
            hasPages = await PagesTurnedOn(account, owner, repo);
        }
        else
        {
            await NextCommit(account, owner, repo, files, gone);
        }

        /*
         * A gh-pages branch turns Pages on by itself, within seconds. Only when it hasn't is Pages asked
         * for: asked while it is turning on, GitHub runs two builds at once and emails the one that
         * fails. The Pages API wants the repo scope, private repositories and all, which the app
         * doesn't ask for, so a refusal leaves it to the branch.
         */
        var url = pageUrl;
        if (!hasPages)
        {
            var (turnedOn, pages) = await Call(account, HttpMethod.Post, $"/repos/{owner}/{repo}/pages", new { source = new { branch, path = "/" } });
            if (turnedOn == 201 && Str(pages, "html_url") is { Length: > 0 } served) url = served;
        }
        if (Account is { } now)
        {
            var at = Js.Now();
            var written = contents.Select(c => c.ProfileId).ToHashSet();
            CloudFile.Write(AccountFile, now with
            {
                Repo = repo,
                PublishedAt = at,
                PageUrl = url,
                Pages = [.. plan.Select(p => written.Contains(p.ProfileId) ? p with { PublishedAt = at } : p)],
            });
        }
        return url;
    }

    /// <summary>A page's bytes in the repository, not yet in any commit: its sha.</summary>
    private async Task<string> Blob(GitHubAccount account, string owner, string repo, string html)
    {
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes(html));
        // A repository made a moment ago can answer 409 for a moment.
        var (made, blob) = (0, default(JsonElement));
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(2));
            (made, blob) = await Call(account, HttpMethod.Post, $"/repos/{owner}/{repo}/git/blobs", new { content, encoding = "base64" });
            if (made != 409) break;
        }
        return made == 201 && Str(blob, "sha") is { } sha ? sha : throw Refused("take the page", blob);
    }

    private static object File(string path, string sha) => new { path, mode = "100644", type = "blob", sha };

    /// <summary>A commit of a tree: its sha.</summary>
    private async Task<string> Commit(GitHubAccount account, string owner, string repo, object tree, string message, string[] parents)
    {
        var (treeMade, made) = await Call(account, HttpMethod.Post, $"/repos/{owner}/{repo}/git/trees", tree);
        if (treeMade != 201 || Str(made, "sha") is not { } files) throw Refused("take the page", made);
        var (commitMade, commit) = await Call(account, HttpMethod.Post, $"/repos/{owner}/{repo}/git/commits", new { message, tree = files, parents });
        return commitMade == 201 && Str(commit, "sha") is { } sha ? sha : throw Refused("take the page", commit);
    }

    /*
     * The first publish makes the page's branch in one commit, the pages and a .nojekyll that has
     * GitHub serve them as they are: one push, so one Pages build. Made from the default branch and
     * then written to, the two pushes start two builds at once, and GitHub emails the one that fails.
     */
    private async Task FirstCommit(GitHubAccount account, string owner, string repo, Dictionary<string, string> files)
    {
        var tree = files.Select(f => File(FileOf(f.Key), f.Value))
            .Append(new { path = ".nojekyll", mode = "100644", type = "blob", content = "" }).ToArray();
        var sha = await Commit(account, owner, repo, new { tree }, "Publish my osu! profile", []);
        var (refMade, made) = await Call(account, HttpMethod.Post, $"/repos/{owner}/{repo}/git/refs", new { @ref = $"refs/heads/{Branch}", sha });
        if (refMade != 201) throw Refused("make the page's branch", made);
    }

    /// <summary>
    /// The pages replaced, and the ones taken down removed, in one commit on what is there: anything
    /// else in the branch (a CNAME, say) stays. Written to by something else meanwhile, it is made again.
    /// </summary>
    private async Task NextCommit(GitHubAccount account, string owner, string repo, Dictionary<string, string> files, List<string> gone)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (_, head) = await Call(account, HttpMethod.Get, $"/repos/{owner}/{repo}/git/ref/heads/{Branch}");
            var parent = Str(Js.Get(head, "object") ?? default, "sha") ?? throw Refused("read the page's branch", head);
            var (_, listed) = await Call(account, HttpMethod.Get, $"/repos/{owner}/{repo}/git/trees/{parent}?recursive=1");
            var baseTree = Str(listed, "sha") ?? throw Refused("read the page's branch", listed);
            var there = Js.Get(listed, "tree") is { ValueKind: JsonValueKind.Array } entries
                ? entries.EnumerateArray().Select(e => Str(e, "path")).ToHashSet(StringComparer.Ordinal)
                : [];
            // Removing a file is naming it with a null sha, and GitHub refuses that for one that isn't there.
            var tree = files.Select(f => File(FileOf(f.Key), f.Value))
                .Concat(gone.Select(FileOf).Where(there.Contains).Select(path => (object)new Dictionary<string, object?>
                {
                    ["path"] = path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = null,
                })).ToArray();
            if (tree.Length == 0) return;
            var sha = await Commit(account, owner, repo, new { base_tree = baseTree, tree }, "Update my osu! profile", [parent]);
            var (moved, answer) = await Call(account, HttpMethod.Patch, $"/repos/{owner}/{repo}/git/refs/heads/{Branch}", new { sha });
            if (moved == 200) return;
            if (moved is not (409 or 422) || attempt >= 3) throw Refused("write the page", answer);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>How long a new gh-pages branch is given to turn Pages on, between looks.</summary>
    internal TimeSpan PagesWait { get; init; } = TimeSpan.FromSeconds(2);

    private static bool HasPages(JsonElement repository) =>
        repository.ValueKind == JsonValueKind.Object && repository.TryGetProperty("has_pages", out var on) && on.ValueKind == JsonValueKind.True;

    /// <summary>Whether the new branch has turned Pages on, looked at a few times over some seconds.</summary>
    private async Task<bool> PagesTurnedOn(GitHubAccount account, string owner, string repo)
    {
        for (var look = 0; look < 6; look++)
        {
            await Task.Delay(PagesWait);
            var (found, repository) = await Call(account, HttpMethod.Get, $"/repos/{owner}/{repo}");
            if (found == 200 && HasPages(repository)) return true;
        }
        return false;
    }

    private static InvalidOperationException Refused(string what, JsonElement answer) =>
        new($"GitHub wouldn't {what}{(Str(answer, "message") is { Length: > 0 } m ? $": {m}" : "")}.");

    private async Task<string> Login(string token)
    {
        var (status, user) = await Call(new GitHubAccount(token, ""), HttpMethod.Get, "/user");
        return status == 200 && Str(user, "login") is { Length: > 0 } login ? login : throw new InvalidOperationException("GitHub didn't say who signed in.");
    }

    /// <summary>One request to GitHub's API as the signed-in person: its status and its JSON.</summary>
    private async Task<(int Status, JsonElement Body)> Call(GitHubAccount account, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd(CloudClients.UserAgent);
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, LeaveOutNulls), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, await ReadJson(response));
    }

    /// <summary>A form posted to github.com's sign-in endpoints, answered as JSON.</summary>
    private async Task<JsonElement> Form(string url, Dictionary<string, string> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(CloudClients.UserAgent);
        using var response = await http.SendAsync(request);
        return await ReadJson(response);
    }

    internal static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static double Num(JsonElement e, string name, double fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
}

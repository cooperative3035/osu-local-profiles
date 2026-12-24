using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OsuLocalProfiles.Cloud;
using OsuLocalProfiles.Http;

namespace OsuLocalProfiles.Tests;

/// <summary>
/// GitHub Pages and Google Drive (dotnet/App/Cloud/) against made-up answers from each: what is
/// asked of them, in what order, and what is kept in <c>data/</c>. Nothing goes over the network.
/// </summary>
public sealed class CloudTests : IDisposable
{
    private readonly TempDirectory temp = new("olp-cs-cloud-", ignoreIoErrors: true);
    private string dir => temp.Root;

    public void Dispose() => temp.Dispose();

    /// <summary>Answers each request from <c>answer</c> and keeps what was asked, bodies read.</summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, string, (HttpStatusCode Status, object? Body, string? Location)> answer) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string Body)> Asked = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Asked.Add((request.Method, request.RequestUri!.AbsoluteUri, body));
            var (status, json, location) = answer(request, body);
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(json is null ? "" : JsonSerializer.Serialize(json), Encoding.UTF8, "application/json"),
            };
            if (location is not null) response.Headers.Location = new Uri(location);
            return response;
        }
    }

    private static (HttpStatusCode, object?, string?) Ok(object? body = null) => (HttpStatusCode.OK, body, null);

    private static Task<string> Publish(GitHubPages pages, string html) => pages.Publish([new PageContent(1, "Player", html)], [1]);

    private void SignInToGitHub(string? repo = null) =>
        CloudFile.Write(Path.Combine(dir, "github.json"), new GitHubAccount("token", "Player", repo));

    [Fact]
    public async Task A_first_publish_makes_the_repository_and_its_page_branch_and_writes_the_page()
    {
        SignInToGitHub();
        var made = false;
        (HttpStatusCode, object?, string?) Create()
        {
            made = true;
            return (HttpStatusCode.Created, new { default_branch = "main" }, null);
        }
        var handler = new FakeHandler((request, _) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/repos/Player/osu-profile") => made ? Ok(new { has_pages = false }) : (HttpStatusCode.NotFound, new { message = "Not Found" }, null),
            ("POST", "/user/repos") => Create(),
            ("GET", "/repos/Player/osu-profile/git/ref/heads/gh-pages") => (HttpStatusCode.NotFound, null, null),
            ("POST", "/repos/Player/osu-profile/git/blobs") => (HttpStatusCode.Created, new { sha = "page" }, null),
            ("POST", "/repos/Player/osu-profile/git/trees") => (HttpStatusCode.Created, new { sha = "files" }, null),
            ("POST", "/repos/Player/osu-profile/git/commits") => (HttpStatusCode.Created, new { sha = "first" }, null),
            ("POST", "/repos/Player/osu-profile/git/refs") => (HttpStatusCode.Created, new { }, null),
            // Refused without the repo scope: the gh-pages branch turns Pages on by itself.
            ("POST", "/repos/Player/osu-profile/pages") => (HttpStatusCode.NotFound, new { message = "Not Found" }, null),
            var other => throw new InvalidOperationException($"unexpected {other}"),
        });
        var pages = new GitHubPages(new HttpClient(handler), dir) { PagesWait = TimeSpan.Zero };

        var url = await Publish(pages, "<!DOCTYPE html><p>hi</p>");

        Assert.Equal("https://player.github.io/osu-profile/", url);
        var repository = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/user/repos", StringComparison.Ordinal)).Body).RootElement;
        Assert.Contains(GitHubPages.Marker, repository.GetProperty("description").GetString(), StringComparison.Ordinal);
        // The branch didn't turn Pages on in time, so it was asked for, once.
        Assert.Single(handler.Asked, a => a.Url.EndsWith("/pages", StringComparison.Ordinal));
        // One commit, so one Pages build: the page, and .nojekyll to serve it as it is.
        Assert.DoesNotContain(handler.Asked, a => a.Method == HttpMethod.Put);
        var blob = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/git/blobs", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal("<!DOCTYPE html><p>hi</p>", Encoding.UTF8.GetString(Convert.FromBase64String(blob.GetProperty("content").GetString()!)));
        var tree = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/git/trees", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal(["index.html", ".nojekyll"], tree.GetProperty("tree").EnumerateArray().Select(f => f.GetProperty("path").GetString()));
        Assert.Equal("page", tree.GetProperty("tree")[0].GetProperty("sha").GetString());
        var commit = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/git/commits", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal("files", commit.GetProperty("tree").GetString());
        Assert.Equal(0, commit.GetProperty("parents").GetArrayLength());
        var branch = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/git/refs", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal("refs/heads/gh-pages", branch.GetProperty("ref").GetString());
        Assert.Equal("first", branch.GetProperty("sha").GetString());
        var kept = pages.Account!;
        Assert.Equal("osu-profile", kept.Repo);
        Assert.Equal(url, kept.PageUrl);
        Assert.NotNull(kept.PublishedAt);
        Assert.Null(pages.State().Error);
    }

    [Fact]
    public async Task Pages_turned_on_by_the_new_branch_is_not_asked_for_again()
    {
        SignInToGitHub();
        var made = false;
        (HttpStatusCode, object?, string?) Create()
        {
            made = true;
            return (HttpStatusCode.Created, new { default_branch = "main" }, null);
        }
        var looks = 0;
        var handler = new FakeHandler((request, _) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            // Pages comes on at the second look after the branch is made.
            ("GET", "/repos/Player/osu-profile") => made ? Ok(new { has_pages = ++looks >= 2 }) : (HttpStatusCode.NotFound, null, null),
            ("POST", "/user/repos") => Create(),
            ("GET", "/repos/Player/osu-profile/git/ref/heads/gh-pages") => (HttpStatusCode.NotFound, null, null),
            ("POST", "/repos/Player/osu-profile/git/blobs") => (HttpStatusCode.Created, new { sha = "page" }, null),
            ("POST", "/repos/Player/osu-profile/git/trees") => (HttpStatusCode.Created, new { sha = "files" }, null),
            ("POST", "/repos/Player/osu-profile/git/commits") => (HttpStatusCode.Created, new { sha = "first" }, null),
            ("POST", "/repos/Player/osu-profile/git/refs") => (HttpStatusCode.Created, new { }, null),
            var other => throw new InvalidOperationException($"unexpected {other}"),
        });

        var url = await Publish(new GitHubPages(new HttpClient(handler), dir) { PagesWait = TimeSpan.Zero }, "<p></p>");

        Assert.Equal("https://player.github.io/osu-profile/", url);
        Assert.Equal(2, looks);
    }

    /// <summary>A repository with its branch made, holding <paramref name="files"/>; what each blob holds is its sha.</summary>
    private static FakeHandler Site(params string[] files) => new((request, body) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
    {
        ("GET", "/repos/Player/osu-profile") => Ok(new { has_pages = true }),
        ("GET", "/repos/Player/osu-profile/git/ref/heads/gh-pages") => Ok(new { @object = new { sha = "head" } }),
        ("GET", "/repos/Player/osu-profile/git/trees/head") => Ok(new { sha = "tree", tree = files.Select(path => new { path }) }),
        ("POST", "/repos/Player/osu-profile/git/blobs") => (HttpStatusCode.Created, new
        {
            sha = Encoding.UTF8.GetString(Convert.FromBase64String(JsonDocument.Parse(body).RootElement.GetProperty("content").GetString()!)),
        }, null),
        ("POST", "/repos/Player/osu-profile/git/trees") => (HttpStatusCode.Created, new { sha = "files" }, null),
        ("POST", "/repos/Player/osu-profile/git/commits") => (HttpStatusCode.Created, new { sha = "next" }, null),
        ("PATCH", "/repos/Player/osu-profile/git/refs/heads/gh-pages") => Ok(new { }),
        var other => throw new InvalidOperationException($"unexpected {other}"),
    });

    /// <summary>What the one commit changed: each file's path and its sha, null for one taken away.</summary>
    private static Dictionary<string, string?> Changed(FakeHandler handler)
    {
        var tree = JsonDocument.Parse(handler.Asked.Single(a => a.Method == HttpMethod.Post && a.Url.EndsWith("/git/trees", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal("tree", tree.GetProperty("base_tree").GetString());
        return tree.GetProperty("tree").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("sha").GetString());
    }

    [Fact]
    public async Task A_page_published_before_profiles_were_picked_is_replaced_where_it_is()
    {
        SignInToGitHub(repo: "osu-profile");
        var handler = Site(".nojekyll", "CNAME", "index.html");

        await Publish(new GitHubPages(new HttpClient(handler), dir), "again");

        // Only the page is named, so whatever else is in the branch stays.
        Assert.Equal(new Dictionary<string, string?> { ["index.html"] = "again" }, Changed(handler));
        var commit = JsonDocument.Parse(handler.Asked.Single(a => a.Url.EndsWith("/git/commits", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal("head", commit.GetProperty("parents")[0].GetString());
    }

    [Fact]
    public async Task Each_profile_has_an_address_of_its_own_that_a_rename_keeps()
    {
        SignInToGitHub(repo: "osu-profile");
        var pages = new GitHubPages(new HttpClient(Site("index.html")), dir);

        await pages.Publish([new PageContent(1, "Main", "a"), new PageContent(2, "Left Hand!", "b"), new PageContent(3, "左手", "c"), new PageContent(4, "left hand", "d")], [1, 2, 3, 4]);
        await new GitHubPages(new HttpClient(Site("index.html", "left-hand/index.html")), dir).Publish([new PageContent(2, "Renamed", "b2")], [1, 2, 3, 4]);

        Assert.Equal(["", "left-hand", "profile-3", "left-hand-2"], pages.Account!.Pages!.Select(p => p.Path));
        Assert.Equal("https://player.github.io/osu-profile/left-hand/", pages.State().Pages[1].Url);
    }

    [Fact]
    public async Task A_profile_left_out_is_taken_down_and_the_first_address_still_has_a_page()
    {
        SignInToGitHub(repo: "osu-profile");
        await new GitHubPages(new HttpClient(Site("index.html")), dir)
            .Publish([new PageContent(1, "Main", "a"), new PageContent(2, "Two", "b"), new PageContent(3, "Three", "c")], [1, 2, 3]);

        var withoutThree = Site("index.html", "two/index.html", "three/index.html");
        await new GitHubPages(new HttpClient(withoutThree), dir).Publish([new PageContent(1, "Main", "a"), new PageContent(2, "Two", "b")], [1, 2]);
        Assert.Equal(new Dictionary<string, string?> { ["index.html"] = "a", ["two/index.html"] = "b", ["three/index.html"] = null }, Changed(withoutThree));

        var withoutMain = Site("index.html", "two/index.html");
        var pages = new GitHubPages(new HttpClient(withoutMain), dir);
        await pages.Publish([new PageContent(2, "Two", "b")], [2]);
        Assert.Equal(new Dictionary<string, string?> { ["two/index.html"] = "b", ["index.html"] = "b" }, Changed(withoutMain));
        Assert.Equal(["two"], pages.Account!.Pages!.Select(p => p.Path));
    }

    [Fact]
    public async Task Auto_update_builds_only_published_profiles_that_were_played()
    {
        CloudFile.Write(Path.Combine(dir, "github.json"), new GitHubAccount("token", "Player", "osu-profile", AutoUpdate: true,
            Pages: [new ProfilePage(1, ""), new ProfilePage(2, "two")]));
        var handler = Site("index.html", "two/index.html");
        var built = new List<long>();
        using var auto = new PagesAutoUpdate(new GitHubPages(new HttpClient(handler), dir), () => 1, id =>
        {
            built.Add(id);
            return Task.FromResult(new PageContent(id, "x", $"page {id}"));
        });

        auto.ScoreSet(3);
        auto.ScoreSet(2);
        await auto.Run();

        Assert.Equal([2], built);
        Assert.Equal(new Dictionary<string, string?> { ["two/index.html"] = "page 2" }, Changed(handler));
    }

    [Fact]
    public async Task A_repository_of_that_name_the_app_did_not_make_is_left_alone()
    {
        SignInToGitHub();
        var handler = new FakeHandler((request, _) => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/repos/Player/osu-profile"
            ? Ok(new { default_branch = "main", description = "my own thing" })
            : throw new InvalidOperationException($"unexpected {request.Method} {request.RequestUri}"));
        var pages = new GitHubPages(new HttpClient(handler), dir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(pages, "<p></p>"));

        Assert.Contains("didn't make", refused.Message, StringComparison.Ordinal);
        Assert.Single(handler.Asked);
        Assert.Equal(refused.Message, pages.State().Error);
    }

    [Fact]
    public void Disconnecting_from_GitHub_forgets_the_sign_in()
    {
        SignInToGitHub();
        var pages = new GitHubPages(new HttpClient(new FakeHandler((_, _) => throw new InvalidOperationException())), dir);
        Assert.True(pages.State().Connected);

        pages.Disconnect();

        Assert.False(pages.State().Connected);
        Assert.False(File.Exists(Path.Combine(dir, "github.json")));
    }

    [Fact]
    public void Sign_ins_are_never_part_of_a_backup()
    {
        Assert.False(Backup.IsProfileFile("github.json"));
        Assert.False(Backup.IsProfileFile("google.json"));
    }

    private void ConnectDrive(string? folder = null, double? backedUpAt = null) =>
        CloudFile.Write(Path.Combine(dir, "google.json"), new GoogleAccount("refresh", "player@example.com", folder, backedUpAt));

    /// <summary>Google's token, folder, upload and listing answers, with <paramref name="existing"/> backups already in the folder.</summary>
    private static FakeHandler Drive(int existing, bool folderGone = false) => new((request, _) =>
    {
        var url = request.RequestUri!;
        return (request.Method.Method, url.Host + url.AbsolutePath) switch
        {
            ("POST", "oauth2.googleapis.com/token") => Ok(new { access_token = "access", expires_in = 3600 }),
            ("GET", "www.googleapis.com/drive/v3/files/folder1") => folderGone ? (HttpStatusCode.NotFound, null, null) : Ok(new { id = "folder1", trashed = false }),
            ("POST", "www.googleapis.com/drive/v3/files") => Ok(new { id = "folder2" }),
            ("POST", "www.googleapis.com/upload/drive/v3/files") => (HttpStatusCode.OK, null, "https://www.googleapis.com/upload/session/1"),
            ("PUT", "www.googleapis.com/upload/session/1") => Ok(new { id = "new" }),
            ("GET", "www.googleapis.com/drive/v3/files") => Ok(new
            {
                files = Enumerable.Range(0, existing + 1).Select(n => new { id = $"backup{n}", name = $"b{n}.zip" }).ToArray(),
            }),
            ("DELETE", _) => (HttpStatusCode.NoContent, null, null),
            var other => throw new InvalidOperationException($"unexpected {other}"),
        };
    });

    [Fact]
    public async Task A_backup_is_uploaded_into_its_folder_and_only_the_newest_three_are_kept()
    {
        ConnectDrive(folder: "folder1");
        var handler = Drive(existing: 4);
        var drive = new GoogleDrive(new HttpClient(handler), dir, () => ("backup.zip", [1, 2, 3]));

        await drive.BackUp();

        var start = handler.Asked.Single(a => a.Url.Contains("uploadType=resumable", StringComparison.Ordinal));
        var meta = JsonDocument.Parse(start.Body).RootElement;
        Assert.Equal("backup.zip", meta.GetProperty("name").GetString());
        Assert.Equal("folder1", meta.GetProperty("parents")[0].GetString());
        Assert.Equal("\u0001\u0002\u0003", handler.Asked.Single(a => a.Method == HttpMethod.Put).Body);
        // The listing is newest first: five backups now, the two oldest deleted.
        Assert.Equal(["backup3", "backup4"], handler.Asked.Where(a => a.Method == HttpMethod.Delete).Select(a => a.Url[(a.Url.LastIndexOf('/') + 1)..]));
        Assert.Contains("orderBy=createdTime%20desc", handler.Asked.Single(a => a.Method == HttpMethod.Get && a.Url.Contains("?q=", StringComparison.Ordinal)).Url, StringComparison.Ordinal);
        var kept = drive.Account!;
        Assert.NotNull(kept.BackedUpAt);
        Assert.False(drive.Unfinished);
        Assert.Null(kept.LastError);
    }

    [Fact]
    public async Task A_folder_deleted_in_Drive_is_made_again()
    {
        ConnectDrive(folder: "folder1");
        var handler = Drive(existing: 0, folderGone: true);
        var drive = new GoogleDrive(new HttpClient(handler), dir, () => ("backup.zip", [1]));

        await drive.BackUp();

        var folder = JsonDocument.Parse(handler.Asked.Single(a => a.Method == HttpMethod.Post && a.Url.EndsWith("/drive/v3/files?fields=id", StringComparison.Ordinal)).Body).RootElement;
        Assert.Equal(GoogleDrive.FolderName, folder.GetProperty("name").GetString());
        Assert.Equal("folder2", drive.Account!.FolderId);
        Assert.DoesNotContain(handler.Asked, a => a.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_failed_backup_is_kept_as_unfinished_with_its_reason()
    {
        ConnectDrive();
        var handler = new FakeHandler((request, _) => (HttpStatusCode.BadRequest, new { error = "invalid_grant" }, null));
        var drive = new GoogleDrive(new HttpClient(handler), dir, () => ("backup.zip", [1]));

        await Assert.ThrowsAsync<InvalidOperationException>(drive.BackUp);

        Assert.True(drive.Unfinished);
        Assert.Contains("Connect again", drive.Account!.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void A_backup_in_Drive_is_named_by_its_day_and_time() =>
        Assert.Equal("osu-local-profiles-backup-2026-12-05-0907.zip", GoogleDrive.FileName(new DateTime(2026, 12, 5, 9, 7, 30)));

    [Fact]
    public void A_backup_is_due_at_quit_once_a_day()
    {
        var now = 1_800_000_000_000d;
        var drive = new GoogleDrive(new HttpClient(), dir, () => ("", []));
        Assert.False(drive.DueAtQuit(now));

        ConnectDrive();
        Assert.True(drive.DueAtQuit(now));

        ConnectDrive(backedUpAt: now - GoogleDrive.Daily.TotalMilliseconds + 60_000);
        Assert.False(drive.DueAtQuit(now));

        ConnectDrive(backedUpAt: now - GoogleDrive.Daily.TotalMilliseconds);
        Assert.True(drive.DueAtQuit(now));
    }

    [Fact]
    public async Task Google_s_answer_is_taken_only_for_the_sign_in_the_app_asked_for()
    {
        var handler = new FakeHandler((_, _) => throw new InvalidOperationException("nothing should be asked"));
        var drive = new GoogleDrive(new HttpClient(handler), dir, () => ("", []));
        var url = new Uri(drive.SignInUrl("http://127.0.0.1:7272/api/cloud/google/callback"));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("https://www.googleapis.com/auth/drive.file", query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(CloudClients.GoogleClientId, query["client_id"]);

        var problem = await drive.FinishSignIn("code", "someone-else's", null);

        Assert.NotNull(problem);
        Assert.Empty(handler.Asked);
        Assert.False(drive.State().Connected);
    }

    [Fact]
    public async Task A_sign_in_keeps_the_refresh_token_and_whose_Drive_it_is()
    {
        string? exchanged = null;
        var handler = new FakeHandler((request, body) => request.RequestUri!.Host switch
        {
            "oauth2.googleapis.com" => ((exchanged = body) is not null ? Ok(new { access_token = "access", refresh_token = "refresh", expires_in = 3600 }) : default),
            _ => Ok(new { user = new { emailAddress = "player@example.com" } }),
        });
        var drive = new GoogleDrive(new HttpClient(handler), dir, () => ("", []));
        var redirect = "http://127.0.0.1:7272/api/cloud/google/callback";
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(drive.SignInUrl(redirect)).Query)["state"].ToString();

        Assert.Null(await drive.FinishSignIn("the-code", state, null));

        var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(exchanged);
        Assert.Equal("the-code", form["code"]);
        Assert.Equal(redirect, form["redirect_uri"]);
        Assert.False(string.IsNullOrEmpty(form["code_verifier"]));
        Assert.Equal("refresh", drive.Account!.RefreshToken);
        Assert.Equal("player@example.com", drive.State().Email);
        // Used once: the same answer again is refused.
        Assert.NotNull(await drive.FinishSignIn("the-code", state, null));
    }

    [Theory]
    [InlineData("localhost", 7272, "localhost:7272")]
    [InlineData("127.0.0.1", 7272, "127.0.0.1:7272")]
    [InlineData("[::1]", 7272, "[::1]:7272")]
    [InlineData("example.com", 7272, "127.0.0.1:7272")]
    public void Google_sends_the_browser_back_to_the_address_the_page_uses(string host, int port, string expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host, port);
        context.Connection.LocalPort = port;
        Assert.Equal(expected, Server.LoopbackHost(context));
    }
}

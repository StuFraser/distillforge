using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DistillForge.Application.Export;
using DistillForge.Core.Export;
using DistillForge.Core.Integrations;
using Microsoft.Extensions.Options;

namespace DistillForge.Api.Tests;

internal static class Fake
{
    public static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static readonly ExportItem Item = new(Guid.NewGuid(), "  Send   budget ", "Needs sign-off", "Sam", "Fri", "we must send it", "Finance", "Board call",
        "N-9F2M8X", "W-4K7Q2M", new DateTimeOffset(2026, 11, 25, 17, 51, 0, TimeSpan.Zero));
}

public class GitHubTargetTests
{
    private static TargetConnection Conn(string owner = "octo-org", string repo = "hello.world", string labels = "") => new(
        new Dictionary<string, string> { ["owner"] = owner, ["repo"] = repo, ["labels"] = labels },
        new Dictionary<string, string> { ["token"] = "ghp_secret" });

    private static GitHubTarget Target(FakeHandler h) => new(new Factory(h));
    private static PushChoices Choices => new("Issue", null, null);

    [Fact]
    public async Task Options_check_the_repository_and_offer_a_single_issue_choice()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, """{"full_name":"octo-org/hello.world","has_issues":true}"""));
        var o = await Target(h).GetOptionsAsync(Conn(), null, default);

        Assert.Null(o.Error);
        Assert.Null(o.ScopeLabel);
        Assert.Equal("Issue", o.DefaultItemType);
        Assert.Equal("Issue in octo-org/hello.world", o.ItemTypes.Single().Label);
        var request = h.Calls.Single().Request;
        Assert.Equal("https://api.github.com/repos/octo-org/hello.world", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer ghp_secret", request.Headers.Authorization!.ToString());
        Assert.Contains("DistillForge", request.UserAgent());
        Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
    }

    [Fact]
    public async Task Options_report_a_repository_with_issues_turned_off()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, """{"full_name":"o/r","has_issues":false}"""));
        Assert.Contains("turned off", (await Target(h).GetOptionsAsync(Conn(), null, default)).Error);
    }

    [Theory]
    [InlineData("../evil", "repo")]
    [InlineData("owner", "a/b")]
    [InlineData("owner", "..")]
    [InlineData("-bad", "repo")]
    [InlineData("", "repo")]
    public async Task Owner_and_repo_must_be_plain_github_names_before_any_call_is_made(string owner, string repo)
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, "{}"));
        Assert.NotNull((await Target(h).GetOptionsAsync(Conn(owner, repo), null, default)).Error);
        await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(owner, repo), Fake.Item, Choices, default));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Push_creates_an_issue_with_markdown_and_labels()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.Created, """{"number":42,"html_url":"https://github.com/octo-org/hello.world/issues/42"}"""));
        var o = await Target(h).PushAsync(Conn(labels: "distillforge, triage"), Fake.Item, Choices, default);

        Assert.True(o.Ok);
        Assert.Equal("42", o.ExternalId);
        Assert.Equal("https://github.com/octo-org/hello.world/issues/42", o.Url);
        var (request, body) = h.Calls.Single();
        Assert.Equal("https://api.github.com/repos/octo-org/hello.world/issues", request.RequestUri!.AbsoluteUri);
        var json = JsonNode.Parse(body!)!;
        Assert.Equal("Send budget", json["title"]!.GetValue<string>());
        Assert.Equal(["distillforge", "triage", "Finance"], json["labels"]!.AsArray().Select(l => l!.GetValue<string>()));
        var text = json["body"]!.GetValue<string>();
        Assert.Contains("**Owner:** Sam", text);
        Assert.Contains("> “we must send it”", text);
        Assert.Contains("W-4K7Q2M · N-9F2M8X", text);
    }

    [Fact]
    public void Labels_are_deduplicated_clipped_and_comma_free()
    {
        var item = Fake.Item with { CategoryName = "triage" };
        var issue = GitHubTarget.BuildIssue(item, "Triage, " + new string('x', 80) + ", a,b");
        var labels = issue["labels"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        Assert.Equal(4, labels.Count);                                  // "triage" once (case-insensitive); "a,b" is two labels
        Assert.All(labels, l => Assert.True(l.Length <= GitHubTarget.MaxLabel));
        Assert.Equal("Triage", labels[0]);
        Assert.Null(GitHubTarget.BuildIssue(Fake.Item with { CategoryName = null }, "")["labels"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Bad credentials", "rejected the token")]
    [InlineData(HttpStatusCode.Forbidden, "Resource not accessible by personal access token", "Issues: read and write")]
    [InlineData(HttpStatusCode.NotFound, "Not Found", "couldn't find that repository")]
    [InlineData(HttpStatusCode.Gone, "Issues are disabled", "turned off")]
    public async Task Failures_that_would_hit_every_note_throw(HttpStatusCode code, string message, string expected)
    {
        var h = new FakeHandler((_, _) => Fake.Json(code, $$"""{"message":"{{message}}"}"""));
        var ex = await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(), Fake.Item, Choices, default));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task A_rate_limit_is_reported_as_one_not_as_a_permission_problem()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded for user"}"""));
        Assert.Contains("rate limit", (await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(), Fake.Item, Choices, default))).Message);
    }

    [Fact]
    public async Task A_validation_error_fails_only_that_note_with_the_details()
    {
        var h = new FakeHandler((_, _) => Fake.Json((HttpStatusCode)422, """{"message":"Validation Failed","errors":[{"resource":"Issue","field":"title","code":"missing_field"}]}"""));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, Choices, default);
        Assert.False(o.Ok);
        Assert.Contains("Validation Failed", o.Error);
        Assert.Contains("missing_field", o.Error);
    }

    [Fact]
    public async Task A_network_failure_fails_the_note_without_throwing()
    {
        var h = new FakeHandler((_, _) => throw new HttpRequestException("no route"));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, Choices, default);
        Assert.False(o.Ok);
        Assert.Contains("no route", o.Error);
    }
}

internal static class RequestExtensions
{
    public static string UserAgent(this HttpRequestMessage r) => r.Headers.UserAgent.ToString();
}

public class JiraTargetTests
{
    private static TargetConnection Conn(string site = "https://acme.atlassian.net", string key = "OPS", string type = "Task") => new(
        new Dictionary<string, string> { ["siteUrl"] = site, ["email"] = "sam@acme.test", ["projectKey"] = key, ["issueType"] = type },
        new Dictionary<string, string> { ["apiToken"] = "tok" });

    private static JiraTarget Target(FakeHandler h) => new(new Factory(h));

    private static void CollectText(JsonNode? n, List<string> into)
    {
        if (n is JsonObject o)
        {
            if (o["type"]?.GetValue<string>() == "text") into.Add(o["text"]!.GetValue<string>());
            foreach (var kv in o) CollectText(kv.Value, into);
        }
        else if (n is JsonArray a) foreach (var x in a) CollectText(x, into);
    }

    private static HttpResponseMessage Route(HttpRequestMessage r)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/project/search"))
            return Fake.Json(HttpStatusCode.OK, """{"isLast":true,"values":[{"key":"APP","name":"App"},{"key":"OPS","name":"Operations"},{"key":"bad key","name":"x"}]}""");
        return Fake.Json(HttpStatusCode.OK, """{"issueTypes":[{"id":"10001","name":"Story"},{"id":"10002","name":"Task"},{"id":"10003","name":"Sub-task","subtask":true},{"id":"10004","name":"Bug"}]}""");
    }

    [Fact]
    public async Task Options_list_projects_and_the_issue_types_of_the_default_project()
    {
        var h = new FakeHandler((r, _) => Route(r));
        var o = await Target(h).GetOptionsAsync(Conn(), null, default);

        Assert.Equal(["App (APP)", "Operations (OPS)"], o.Scopes!.Select(x => x.Label));    // malformed keys dropped
        Assert.Equal("OPS", o.Scope);                                                         // the saved project is pre-selected
        Assert.Equal(["Story", "Task", "Bug"], o.ItemTypes.Select(x => x.Label));             // sub-tasks excluded
        Assert.Equal("10002", o.DefaultItemType);
        Assert.Equal("Project", o.ScopeLabel);
        Assert.Equal("Issue type", o.ItemTypeLabel);
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue/createmeta/OPS/issuetypes?maxResults=100", h.Calls[1].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("sam@acme.test:tok")), h.Calls[0].Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task The_saved_issue_type_wins_over_task_when_it_exists()
    {
        var h = new FakeHandler((r, _) => Route(r));
        Assert.Equal("10004", (await Target(h).GetOptionsAsync(Conn(type: "bug"), "OPS", default)).DefaultItemType);
    }

    [Fact]
    public async Task Project_listing_follows_pages()
    {
        int page = 0;
        var h = new FakeHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/project/search")
            ? Fake.Json(HttpStatusCode.OK, page++ == 0
                ? """{"isLast":false,"values":[{"key":"AAA","name":"A"}]}"""
                : """{"isLast":true,"values":[{"key":"BBB","name":"B"}]}""")
            : Route(r));
        var o = await Target(h).GetOptionsAsync(Conn(key: ""), null, default);
        Assert.Equal(["A (AAA)", "B (BBB)"], o.Scopes!.Select(x => x.Label));
        Assert.Contains("startAt=1", h.Calls[1].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task A_default_project_is_used_when_the_account_cannot_list_projects()
    {
        var h = new FakeHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/project/search") ? Fake.Json(HttpStatusCode.Forbidden, "{}") : Route(r));
        var o = await Target(h).GetOptionsAsync(Conn(), null, default);
        Assert.Null(o.Error);
        Assert.Equal("OPS", o.Scope);
    }

    [Theory]
    [InlineData("https://acme.atlassian.net.evil.example")]
    [InlineData("http://acme.atlassian.net")]
    [InlineData("https://evil.example")]
    public async Task The_site_is_re_checked_so_credentials_only_go_to_jira_cloud(string site)
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, "{}"));
        Assert.NotNull((await Target(h).GetOptionsAsync(Conn(site), null, default)).Error);
        await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(site), Fake.Item, new("10002", "OPS", null), default));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Push_creates_an_issue_with_an_adf_description()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.Created, """{"id":"10500","key":"OPS-17"}"""));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new("10002", "OPS", null), default);

        Assert.True(o.Ok);
        Assert.Equal("OPS-17", o.ExternalId);
        Assert.Equal("https://acme.atlassian.net/browse/OPS-17", o.Url);
        var (request, body) = h.Calls.Single();
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue", request.RequestUri!.AbsoluteUri);
        var fields = JsonNode.Parse(body!)!["fields"]!;
        Assert.Equal("OPS", fields["project"]!["key"]!.GetValue<string>());
        Assert.Equal("10002", fields["issuetype"]!["id"]!.GetValue<string>());
        Assert.Equal("Send budget", fields["summary"]!.GetValue<string>());
        var doc = fields["description"]!;
        Assert.Equal("doc", doc["type"]!.GetValue<string>());
        Assert.Equal(1, doc["version"]!.GetValue<int>());
        var texts = new List<string>();
        CollectText(doc, texts);
        var text = string.Join("|", texts);
        Assert.Contains("Needs sign-off", text);
        Assert.Contains("Owner: |Sam", text);
        Assert.Contains("we must send it", text);
        Assert.Contains("W-4K7Q2M · N-9F2M8X", text);
        Assert.Contains("\"type\":\"rule\"", doc.ToJsonString());
    }

    [Fact]
    public void The_adf_has_no_empty_text_nodes_which_jira_rejects()
    {
        var bare = new ExportItem(Guid.NewGuid(), "T", null, null, null, null, null, "W");
        var nodes = new List<string>();
        CollectText(JiraTarget.BuildDescription(bare), nodes);
        Assert.NotEmpty(nodes);
        Assert.All(nodes, t => Assert.NotEmpty(t));
    }

    [Theory]
    [InlineData("", "10002")]
    [InlineData("OPS/../x", "10002")]
    [InlineData("OPS", "")]
    [InlineData("OPS", "Task")]
    public async Task Push_needs_a_valid_project_key_and_issue_type_id(string project, string type)
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, "{}"));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new(type, project, null), default);
        Assert.False(o.Ok);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task A_field_error_fails_only_that_note_and_names_the_field()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, """{"errorMessages":[],"errors":{"summary":"Summary is required."}}"""));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new("10002", "OPS", null), default);
        Assert.False(o.Ok);
        Assert.Contains("summary: Summary is required.", o.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "rejected the email or API token")]
    [InlineData(HttpStatusCode.Forbidden, "isn't allowed")]
    [InlineData(HttpStatusCode.NotFound, "couldn't find that site or project")]
    public async Task Failures_that_would_hit_every_note_throw(HttpStatusCode code, string expected)
    {
        var h = new FakeHandler((_, _) => Fake.Json(code, "{}"));
        var ex = await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(), Fake.Item, new("10002", "OPS", null), default));
        Assert.Contains(expected, ex.Message);
    }
}

public class PlannerTests
{
    private const string Plan1 = "xqQg5FS2LkCp935s-FIFm2QAFkHM", Plan2 = "yyQg5FS2LkCp935s-FIFm2QAFkHM";
    private const string Bucket1 = "hsOf2dhOJkqyYYZEM5SYPUAAAAAA", Bucket2 = "kkOf2dhOJkqyYYZEM5SYPUAAAAAA";
    private const string Task1 = "oIx3J4_aVE2oXJ7TeFLXqWQAFHyC";

    private static IOptions<PlannerOptions> Options(string? clientId = "CLIENT", string? secret = null, string? tokenUrl = null, string? apiBase = null) =>
        Microsoft.Extensions.Options.Options.Create(new PlannerOptions { ClientId = clientId, ClientSecret = secret, TokenUrl = tokenUrl, ApiBaseUrl = apiBase });

    private static PlannerOAuthClient OAuth(HttpMessageHandler h, IOptions<PlannerOptions>? o = null) => new(new Factory(h), o ?? Options(), new FixedClock(TrelloFakes.Now));

    private static PlannerTarget Target(HttpMessageHandler h, IOptions<PlannerOptions>? o = null) =>
        new(new Factory(h), o ?? Options(), OAuth(h, o), new FixedClock(TrelloFakes.Now)) { RetryDelay = TimeSpan.Zero };

    private static TargetConnection Conn(DateTimeOffset? expires = null) => new(new Dictionary<string, string>(), new Dictionary<string, string>
    {
        ["accessToken"] = "AT/1", ["refreshToken"] = "RT1", ["expiresAt"] = (expires ?? TrelloFakes.Now.AddHours(1)).ToString("O"),
    });

    private const string TokenJson = """{"token_type":"Bearer","scope":"Tasks.ReadWrite","expires_in":3599,"access_token":"AT1","refresh_token":"RT1"}""";

    // ---- OAuth client ----

    [Fact]
    public async Task Exchange_posts_a_form_with_pkce_and_no_secret_for_a_public_client()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, TokenJson));
        var t = await OAuth(h).ExchangeCodeAsync("CODE", "VERIFIER", "http://localhost:5189/trello-callback.html", default);

        Assert.Equal(new PlannerTokens("AT1", "RT1", TrelloFakes.Now.AddSeconds(3599)), t);
        var (request, body) = h.Calls.Single();
        Assert.Equal("https://login.microsoftonline.com/organizations/oauth2/v2.0/token", request.RequestUri!.AbsoluteUri);
        Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);
        var form = System.Web.HttpUtility.ParseQueryString(body!);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("CLIENT", form["client_id"]);
        Assert.Equal("CODE", form["code"]);
        Assert.Equal("VERIFIER", form["code_verifier"]);
        Assert.Equal("http://localhost:5189/trello-callback.html", form["redirect_uri"]);
        Assert.Null(form["client_secret"]);
    }

    [Fact]
    public async Task A_configured_secret_is_sent_for_a_web_registration()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, TokenJson));
        await OAuth(h, Options(secret: "S3CRET")).ExchangeCodeAsync("C", "V", "http://x/trello-callback.html", default);
        Assert.Equal("S3CRET", System.Web.HttpUtility.ParseQueryString(h.Calls.Single().Body!)["client_secret"]);
    }

    [Fact]
    public async Task Refresh_uses_the_refresh_grant_and_takes_the_rotated_token_or_keeps_the_old_one()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, """{"access_token":"AT2","refresh_token":"RT2","expires_in":3600}"""));
        var t = await OAuth(h).RefreshAsync("RT1", default);
        Assert.Equal(("AT2", "RT2"), (t.AccessToken, t.RefreshToken));
        var form = System.Web.HttpUtility.ParseQueryString(h.Calls.Single().Body!);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("RT1", form["refresh_token"]);

        var same = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, """{"access_token":"AT3","expires_in":3600}"""));
        Assert.Equal("RT1", (await OAuth(same).RefreshAsync("RT1", default)).RefreshToken);
        var ex = await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(same).ExchangeCodeAsync("C", "V", "http://x/trello-callback.html", default));
        Assert.Contains("offline_access", ex.Message);
    }

    [Fact]
    public async Task Failures_become_readable_messages()
    {
        var used = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"AADSTS70008: The provided authorization code has expired."}"""));
        Assert.Contains("expired or was already used", (await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(used).RefreshAsync("x", default))).Message);

        var spa = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, """{"error":"invalid_request","error_description":"AADSTS9002327: Tokens issued for the 'Single-Page Application' client-type may only be redeemed via cross-origin requests."}"""));
        Assert.Contains("Single-page application", (await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(spa).ExchangeCodeAsync("C", "V", "http://x/trello-callback.html", default))).Message);

        var multi = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_client\",\"error_description\":\"AADSTS7000218: Bad client.\\r\\nTrace ID: abc\\r\\nCorrelation ID: def\"}"));
        var msg = (await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(multi).RefreshAsync("x", default))).Message;
        Assert.Contains("Bad client", msg);
        Assert.DoesNotContain("Trace ID", msg);

        var down = new FakeHandler((_, _) => throw new HttpRequestException("no route"));
        Assert.Contains("no route", (await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(down).RefreshAsync("x", default))).Message);

        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, "{}"));
        await Assert.ThrowsAsync<PlannerOAuthException>(() => OAuth(h, Options(clientId: null)).RefreshAsync("x", default));
        Assert.Empty(h.Calls);
    }

    // ---- target ----

    [Fact]
    public async Task Options_list_plans_sorted_by_title_then_the_buckets_of_the_first()
    {
        var h = new FakeHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/me/planner/plans")
            ? Fake.Json(HttpStatusCode.OK, $$"""{"value":[{"id":"{{Plan2}}","title":"Zebra"},{"id":"{{Plan1}}","title":"Alpha"},{"id":"bad id","title":"Nope"}]}""")
            : Fake.Json(HttpStatusCode.OK, $$"""{"value":[{"id":"{{Bucket1}}","name":"To do"},{"id":"{{Bucket2}}","name":"Doing"}]}"""));
        var o = await Target(h).GetOptionsAsync(Conn(), null, default);

        Assert.Equal(["Alpha", "Zebra"], o.Scopes!.Select(x => x.Label));
        Assert.Equal(Plan1, o.Scope);
        Assert.Equal(["To do", "Doing"], o.ItemTypes.Select(x => x.Label));
        Assert.Equal(Bucket1, o.DefaultItemType);
        Assert.Equal("Plan", o.ScopeLabel);
        Assert.Equal("Add to bucket", o.ItemTypeLabel);
        Assert.Equal($"https://graph.microsoft.com/v1.0/planner/plans/{Plan1}/buckets", h.Calls[1].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer AT/1", h.Calls[0].Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Plan_listing_follows_next_links_on_the_graph_host_only()
    {
        int n = 0;
        var h = new FakeHandler((r, _) => n++ == 0
            ? Fake.Json(HttpStatusCode.OK, $$"""{"value":[{"id":"{{Plan1}}","title":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/planner/plans?$skiptoken=abc"}""")
            : r.RequestUri!.AbsolutePath.EndsWith("/plans")
                ? Fake.Json(HttpStatusCode.OK, $$"""{"value":[{"id":"{{Plan2}}","title":"B"}],"@odata.nextLink":"https://evil.example/v1.0/me/planner/plans"}""")
                : Fake.Json(HttpStatusCode.OK, "{\"value\":[]}"));
        var o = await Target(h).GetOptionsAsync(Conn(), null, default);

        Assert.Equal(["A", "B"], o.Scopes!.Select(x => x.Label));
        Assert.All(h.Calls, c => Assert.Equal("graph.microsoft.com", c.Request.RequestUri!.Host));   // the token never went elsewhere
        Assert.Contains("skiptoken=abc", h.Calls[1].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Plan_and_bucket_ids_from_the_client_must_look_like_graph_ids()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, "{}"));
        Assert.NotNull((await Target(h).GetOptionsAsync(Conn(), "../me/drive", default)).Error);
        Assert.False((await Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, "../x", null), default)).Ok);
        Assert.False((await Target(h).PushAsync(Conn(), Fake.Item, new("bad", Plan1, null), default)).Ok);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Push_creates_the_task_then_patches_the_description_with_the_etag()
    {
        var h = new FakeHandler((r, _) => r.Method == HttpMethod.Post ? Fake.Json(HttpStatusCode.Created, $$"""{"id":"{{Task1}}","title":"Send budget"}""")
            : r.Method == HttpMethod.Get ? Fake.Json(HttpStatusCode.OK, """{"@odata.etag":"W/\"JzEtVGFza0RldGFpbHM=\"","description":""}""")
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, Plan1, null), default);

        Assert.True(o.Ok);
        Assert.Equal(Task1, o.ExternalId);
        Assert.Equal($"https://tasks.office.com/Home/Planner/#/plantaskboard?planId={Plan1}", o.Url);
        Assert.Equal(3, h.Calls.Count);

        var create = JsonNode.Parse(h.Calls[0].Body!)!;
        Assert.Equal(Plan1, create["planId"]!.GetValue<string>());
        Assert.Equal(Bucket1, create["bucketId"]!.GetValue<string>());
        Assert.Equal("Send budget", create["title"]!.GetValue<string>());
        Assert.Equal($"https://graph.microsoft.com/v1.0/planner/tasks/{Task1}/details", h.Calls[2].Request.RequestUri!.AbsoluteUri);
        Assert.Equal(new HttpMethod("PATCH"), h.Calls[2].Request.Method);
        Assert.Equal("W/\"JzEtVGFza0RldGFpbHM=\"", h.Calls[2].Request.Headers.GetValues("If-Match").Single());
        var details = JsonNode.Parse(h.Calls[2].Body!)!;
        var text = details["description"]!.GetValue<string>();
        Assert.Contains("Owner: Sam", text);
        Assert.Contains("Source: “we must send it”", text);
        Assert.Contains("W-4K7Q2M · N-9F2M8X", text);
        Assert.Equal("description", details["previewType"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_details_read_is_retried_while_a_new_task_is_not_readable_yet()
    {
        int gets = 0;
        var h = new FakeHandler((r, _) => r.Method == HttpMethod.Post ? Fake.Json(HttpStatusCode.Created, $$"""{"id":"{{Task1}}"}""")
            : r.Method == HttpMethod.Get ? (gets++ < 2 ? Fake.Json(HttpStatusCode.NotFound, """{"error":{"code":"NotFound","message":"nope"}}""") : Fake.Json(HttpStatusCode.OK, """{"@odata.etag":"W/\"x\""}"""))
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, Plan1, null), default);
        Assert.True(o.Ok);
        Assert.Equal(new HttpMethod("PATCH"), h.Calls[^1].Request.Method);
    }

    [Fact]
    public async Task A_task_whose_description_could_not_be_added_still_counts_as_created()
    {
        var h = new FakeHandler((r, _) => r.Method == HttpMethod.Post ? Fake.Json(HttpStatusCode.Created, $$"""{"id":"{{Task1}}"}""")
            : Fake.Json(HttpStatusCode.NotFound, "{}"));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, Plan1, null), default);
        Assert.True(o.Ok);                       // failing it would invite a duplicate on retry
        Assert.Equal(Task1, o.ExternalId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "didn't accept the sign-in")]
    [InlineData(HttpStatusCode.Forbidden, "isn't allowed")]
    public async Task Rejected_credentials_throw_with_graphs_own_message(HttpStatusCode code, string expected)
    {
        var h = new FakeHandler((_, _) => Fake.Json(code, """{"error":{"code":"InvalidAuthenticationToken","message":"Access token has expired."}}"""));
        var ex = await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, Plan1, null), default));
        Assert.Contains(expected, ex.Message);
        Assert.Contains("Access token has expired.", ex.Message);
    }

    [Fact]
    public async Task A_note_level_refusal_fails_only_that_note()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, """{"error":{"code":"InvalidRequest","message":"Bucket not in plan."}}"""));
        var o = await Target(h).PushAsync(Conn(), Fake.Item, new(Bucket1, Plan1, null), default);
        Assert.False(o.Ok);
        Assert.Contains("Bucket not in plan.", o.Error);
    }

    // ---- token renewal ----

    [Fact]
    public async Task Refresh_does_nothing_while_the_access_token_is_good_and_renews_it_when_close_to_expiry()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.OK, """{"access_token":"AT2","refresh_token":"RT2","expires_in":3600}"""));
        Assert.Null(await Target(h).RefreshSecretsAsync(Conn(), default));
        Assert.Empty(h.Calls);

        var renewed = await Target(h).RefreshSecretsAsync(Conn(TrelloFakes.Now.AddSeconds(30)), default);
        Assert.Equal("AT2", renewed!["accessToken"]);
        Assert.Equal("RT2", renewed["refreshToken"]);
        Assert.Equal(TrelloFakes.Now.AddHours(1).ToString("O"), renewed["expiresAt"]);
    }

    [Fact]
    public async Task A_failed_renewal_asks_the_user_to_reconnect()
    {
        var h = new FakeHandler((_, _) => Fake.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        var ex = await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).RefreshSecretsAsync(Conn(TrelloFakes.Now.AddSeconds(-5)), default));
        Assert.Contains("Reconnect", ex.Message);
        await Assert.ThrowsAsync<ExportAuthException>(() => Target(h).RefreshSecretsAsync(new(new Dictionary<string, string>(), new Dictionary<string, string>()), default));
    }
}

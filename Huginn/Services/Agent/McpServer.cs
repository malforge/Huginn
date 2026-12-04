using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Huginn.Services.Agent;

/// <summary>
/// Serves the snapshot to agents as an MCP server: over stdio when started with <c>--mcp</c>, and
/// over HTTP from the running app through <see cref="McpHttpHost"/>.
/// </summary>
/// <remarks>
/// Works on the JSON document rather than the typed models: it keeps answering unchanged when the
/// snapshot gains fields, and stays clear of reflection-based serialisation, which a trimmed
/// build does not support.
/// </remarks>
public static class McpServer
{
    private const string ServerName = "huginn";

    /// <summary>Reads requests until stdin closes. Returns the process exit code.</summary>
    public static int Run()
    {
        Stream stdout = Console.OpenStandardOutput();
        StreamWriter writer = new(stdout, new UTF8Encoding(false)) { AutoFlush = true };
        TextReader reader = Console.In;

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;

            if (Respond(line) is { } response) writer.WriteLine(response);
        }

        return 0;
    }

    /// <summary>
    /// Answers one JSON-RPC message, whichever transport it came over. Null for a notification,
    /// which carries no id and takes no reply.
    /// </summary>
    public static string? Respond(string message)
    {
        JsonNode? response;
        try
        {
            response = Handle(JsonNode.Parse(message));
        }
        catch (Exception ex)
        {
            response = Error(null, -32603, ex.Message);
        }

        return response?.ToJsonString();
    }

    private static JsonNode? Handle(JsonNode? request)
    {
        if (request is not JsonObject call) return null;

        string method = call["method"]?.GetValue<string>() ?? "";
        JsonNode? id = call["id"]?.DeepClone();

        if (id == null) return null;

        return method switch
        {
            "initialize" => Result(id, Initialize(call)),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject { ["tools"] = Tools() }),
            "tools/call" => Result(id, CallTool(call["params"] as JsonObject)),
            _ => Error(id, -32601, $"Unknown method '{method}'"),
        };
    }

    /// <summary>
    /// What a client is told at connect time, before it has called anything.
    /// </summary>
    /// <remarks>
    /// This lands in every session’s context, so it carries only what changes what an agent
    /// does: where to start, and the Azure setup that is invisible until it fails.
    /// </remarks>
    private const string Instructions =
        """
        Huginn watches Azure DevOps, Sentry and Azure Application Insights, and holds its own
        sign-in to each. Call huginn_status first: it says what needs attention now, and which
        sources are readable at all.

        huginn_investigate answers why a single service finding is happening, using Huginn’s
        sign-in. Prefer it for a resource Huginn watches, since it needs no Azure access of your
        own.

        If you query Application Insights directly instead: an Azure MCP server holds one identity
        for its whole lifetime, and does not follow a later `az account set`. Two environments,
        such as test and production under separate accounts, therefore need two servers. The
        second needs both AZURE_CONFIG_DIR, pointing at its own `az login` profile directory, and
        AZURE_TOKEN_CREDENTIALS=AzureCliCredential. Without the second variable the first is
        ignored, because the default credential chain never reaches the CLI. The symptom is a 403
        on a query while the subscription list quietly shows the other profile’s subscriptions,
        which reads as a permissions problem and is not one.

        Query Application Insights with the classic table names, requests and exceptions, against
        the component’s own resource id. The workspace forms, AppRequests and AppExceptions, are
        a different schema. Stack traces live in the details column of exceptions; requests only
        says that something failed.
        """;

    private static JsonObject Initialize(JsonObject call)
    {
        // Echo the version the client asked for. Every version this server has anything to say
        // about behaves the same way here, and disagreeing about it just ends the session.
        string version = (call["params"] as JsonObject)?["protocolVersion"]?.GetValue<string>()
                         ?? "2024-11-05";

        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = Str(ReadSnapshot(), "huginnVersion"),
            },
            ["instructions"] = Instructions,
        };
    }

    /// <summary>
    /// Built through the constructor rather than a collection expression. The latter resolves to
    /// the generic <c>JsonArray.Add</c>, which is not trim safe and warns in a published build.
    /// </summary>
    private static JsonArray Tools() =>
        new(
        Tool("huginn_status",
            "What Huginn currently says needs attention: source health, raised crashes, service "
            + "findings and the pull request queues. Start here.",
            new JsonObject()),

        Tool("huginn_crashes",
            "Unresolved Sentry issues seen in the last 14 days, most people reached first. "
            + "users, events and firstSeen are lifetime totals, as Sentry shows them; "
            + "recentUsers and recentEvents cover recentWindow. kind is crash (fatal or error) or "
            + "report (warning or info, which the app sends on purpose). onCurrentRelease says "
            + "whether it was seen in the last 7 days on the newest release of any platform "
            + "(huginn_status names them), and currentReleaseUsers24h and currentReleaseUsers7d "
            + "count the people it reached there. false means only older releases have it; "
            + "absent means the current release is not known. Returns JSON.",
            new JsonObject
            {
                ["sort"] = Prop("string", "recent (default): most people in the last 14 days first. "
                                          + "allTime: most people since Sentry first saw it."),
                ["kind"] = Prop("string", "Filter: crash or report. Default both."),
                ["onlyRaised"] = Prop("boolean", "Only issues Huginn raised as new, regressed or worse. Default false."),
                ["includeMuted"] = Prop("boolean",
                    "Include muted issues, and those set aside for being assigned to someone. Default false."),
                ["limit"] = Prop("integer", "Maximum issues to return. Default 20."),
            }),

        Tool("huginn_services",
            "Application Insights findings, most severe first. Counts marked ~ are estimates "
            + "scaled up from sampling; context says how many requests were actually recorded, "
            + "the users seen failing and when it last failed. A route recorded by its ids is "
            + "one finding, with each id shown as {id}. Returns JSON.",
            new JsonObject
            {
                ["kind"] = Prop("string", "Filter: FailureRate, Latency, Dependency, Exception or NoTraffic."),
                ["includeMuted"] = Prop("boolean", "Include muted findings. Default false."),
                ["limit"] = Prop("integer", "Maximum findings to return. Default 20."),
                ["full"] = Prop("boolean",
                    "Include each finding's series and portalUrl, which are most of its size. "
                    + "trend already says what the series shows. Default false."),
            }),

        Tool("huginn_usage",
            "The numbers behind the strip, as JSON, for building statistics. activeUsers: per "
            + "source, distinct people over 24h, 7, 30 and 60 days, and daily (people per complete "
            + "day, oldest first, from firstDay), and for Sentry crashFreeDaily alongside it. "
            + "Sentry counts devices, whose ids reset on reinstall, so its 30- and 60-day counts "
            + "overstate people (countsPeopleOverTime false). An Application Insights "
            + "resource whose server emits the login gauge set in Huginn's settings gives its "
            + "exact count of people who logged in (quick login included, not a reopened app "
            + "still signed in), once per person, over windows trailing its daily run early in "
            + "the UTC morning, each day's value drawn on the day it covers; without the gauge "
            + "a resource gives no count. "
            + "currentReleases: each app and platform's current release with crashFreeUsers24h "
            + "and sessionUsers24h. health: the overall level and each release and the server "
            + "judged, with crashFree since release, baseline (the previous release at the same "
            + "age), crashingPerDay and the worst crash.",
            new JsonObject()),

        Tool("huginn_pull_requests",
            "Pull requests Huginn is tracking. Returns JSON.",
            new JsonObject
            {
                ["queue"] = Prop("string",
                    "Filter: ready-to-merge, awaiting-review, missing-reviewers, "
                    + "failed-validation (blocked: a failed gate, a gate that expired or never "
                    + "started, or a merge conflict, shown in mergeStatus), autocomplete-off, mine "
                    + "or acknowledged."),
            }),

        Tool("huginn_ready_to_merge",
            "Tell the person merging that a pull request is ready to merge, by your own "
            + "checks, on the head you checked. Huginn lists it first, counts it on its badge "
            + "and notifies them once. The mark holds only while that commit is the head: a "
            + "push, a failed gate, a merge conflict or a return to draft drops it, and you mark "
            + "the new head again once it is ready. Call with ready false to take a mark back, "
            + "as when a review finding turns up after all. Only pull requests Huginn tracks can "
            + "be marked: see huginn_pull_requests. Waits for Huginn to read the pull request "
            + "again and says whether it shows the mark.",
            new JsonObject
            {
                ["pullRequestId"] = Prop("integer", "The pull request, e.g. 57667."),
                ["agent"] = Prop("string",
                    "Who says so, as the person merging knows you, e.g. \"Lily (agent-2)\"."),
                ["head"] = Prop("string",
                    "The source commit you checked, in full or at least 7 characters. Required "
                    + "unless ready is false."),
                ["note"] = Prop("string",
                    "Anything they should know before merging, in one line, e.g. \"fallback "
                    + "review in place of CodeRabbit\". Leave out for nothing."),
                ["ready"] = Prop("boolean", "False takes the mark back. Default true."),
                ["waitSeconds"] = Prop("integer",
                    $"How long to wait for Huginn. Default 30, at most {MaxWait}."),
            },
            new JsonArray("pullRequestId", "agent")),

        Tool("huginn_investigate",
            "Why one service finding is happening rather than that it is: the result codes "
            + "behind a failing route and the exceptions under them, how a latency moved through "
            + "the window, or what a failing dependency returned. Huginn runs its own fixed "
            + "queries; there is no way to ask it anything else. Needs Huginn running and signed "
            + "in to Azure. Name a subject from huginn_services.",
            new JsonObject
            {
                ["subject"] = Prop("string",
                    "The route, dependency or exception problem, exactly as huginn_services gives it."),
                ["resource"] = Prop("string",
                    "Which resource, when the same subject is a finding on more than one."),
                ["kind"] = Prop("string",
                    "FailureRate, Latency, Dependency, Exception or NoTraffic, to pick between findings "
                    + "that share a subject."),
                ["waitSeconds"] = Prop("integer",
                    $"How long to wait for Huginn. Default {DefaultInvestigateWait}, at most "
                    + $"{MaxWait}. Queries that take longer keep running, and calling again with "
                    + "the same subject collects the answer."),
            },
            new JsonArray("subject")),

        Tool("huginn_builds", "Failing and retrying builds. Returns JSON.", new JsonObject()),

        Tool("huginn_refresh",
            "Ask a running Huginn to poll its sources now and wait for the new snapshot. Use when "
            + "the snapshot is stale, or after doing something you expect to show up. Azure DevOps "
            + "is always re-read; Sentry and Application Insights only if their interval elapsed.",
            new JsonObject
            {
                ["waitSeconds"] = Prop("integer",
                    $"How long to wait for Huginn. Default 30, at most {MaxWait}."),
            }));

    private static JsonObject Tool(
        string name, string description, JsonObject properties, JsonArray? required = null) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required ?? new JsonArray(),
        },
    };

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };

    private static JsonObject CallTool(JsonObject? parameters)
    {
        string name = parameters?["name"]?.GetValue<string>() ?? "";
        JsonObject args = parameters?["arguments"] as JsonObject ?? [];

        if (name == "huginn_refresh") return Text(Refresh(args));

        JsonNode? snapshot = ReadSnapshot();
        if (snapshot == null)
        {
            return Text(
                "Huginn has never written a snapshot. Either it has not run since this was "
                + "installed, or it is configured under a different HUGINN_PROFILE.");
        }

        string freshness = Freshness(snapshot);
        string gap = Environment.NewLine + Environment.NewLine;

        return name switch
        {
            "huginn_status" => Text(freshness + gap + Status(snapshot)),
            "huginn_crashes" => Text(freshness + gap + Crashes(snapshot, args)),
            "huginn_usage" => Text(freshness + gap + Usage(snapshot)),
            "huginn_services" => Text(freshness + gap + Services(snapshot, args)),
            "huginn_pull_requests" => Text(freshness + gap + PullRequests(snapshot, args)),
            "huginn_builds" => Text(freshness + gap + Dump(Array(snapshot, "builds"))),
            "huginn_investigate" => Text(Investigate(snapshot, args)),
            "huginn_ready_to_merge" => Text(MarkReady(snapshot, args)),
            _ => Text($"Unknown tool '{name}'."),
        };
    }

    /// <summary>
    /// Asks the running Huginn to poll, then waits for the snapshot to be rewritten. Only a newer
    /// timestamp proves anything: if Huginn is not running there is nobody to answer, and saying
    /// so is more use than a cheerful reply over unchanged data.
    /// </summary>
    private static string Refresh(JsonObject args)
    {
        int seconds = Wait(args, 30);
        string before = Str(ReadSnapshot(), "generatedAt");

        SnapshotStore.RequestRefresh();

        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);

            JsonNode? snapshot = ReadSnapshot();
            string now = Str(snapshot, "generatedAt");

            if (now.Length == 0 || now == before) continue;

            return Freshness(snapshot!) + Environment.NewLine + Environment.NewLine
                   + Status(snapshot!);
        }

        return $"Huginn did not answer within {seconds}s, so the snapshot below is unchanged. It "
               + "is probably not running; the request has been left for it to pick up when it "
               + "next starts." + Environment.NewLine + Environment.NewLine
               + (ReadSnapshot() is { } stale
                   ? Freshness(stale) + Environment.NewLine + Environment.NewLine + Status(stale)
                   : "No snapshot has ever been written.");
    }

    /// <summary>
    /// Hands one finding to the running Huginn to drill into, and waits for the answer.
    /// </summary>
    /// <remarks>
    /// The subject is matched against the findings in the snapshot before anything is asked, so
    /// what can be investigated is exactly what Huginn is already reporting. This process holds
    /// no credentials and runs no query of its own.
    /// </remarks>
    private static string Investigate(JsonNode snapshot, JsonObject args)
    {
        string subject = args["subject"]?.GetValue<string>() ?? "";
        string resource = args["resource"]?.GetValue<string>() ?? "";
        string kind = args["kind"]?.GetValue<string>() ?? "";
        int seconds = Wait(args, DefaultInvestigateWait);

        if (subject.Length == 0) return "Name a subject. " + Investigable(snapshot);

        List<JsonNode?> matches = Candidates(snapshot, subject, resource, kind);

        if (matches.Count == 0)
        {
            return $"Huginn has no finding for \"{subject}\". " + Investigable(snapshot);
        }

        if (matches.Count > 1)
        {
            return $"\"{subject}\" is a finding more than once. Say which, with the subject exactly "
                   + "as below, resource or kind:" + Environment.NewLine
                   + string.Join(Environment.NewLine, matches.Select(
                       m => $"  {Str(m, "kind")} on {Str(m, "resource")}: {Str(m, "subject")}"
                            + $" ({Str(m, "detail")}{(Bool(m, "muted") ? ", muted" : "")})"));
        }

        JsonNode? finding = matches[0];
        string id = Guid.NewGuid().ToString("N");
        string answerPath = InvestigationStore.ResponsePath(id);

        InvestigationStore.Ask(id, Str(finding, "subject"), Str(finding, "resource"),
            Str(finding, "kind"));

        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);

            JsonObject? answer = InvestigationStore.Read(answerPath);
            if (answer == null || Str(answer, "id") != id) continue;

            InvestigationStore.Discard(answerPath);
            return Str(answer, "text");
        }

        // A question Huginn took has left its file and is being answered. The answer is left
        // for Huginn to tidy away once nobody can collect it.
        if (!File.Exists(InvestigationStore.RequestPath(id)))
        {
            return $"Huginn is still running the queries for \"{Str(finding, "subject")}\" after "
                   + $"{seconds}s. It carries on without you, so call huginn_investigate again "
                   + "with the same subject to collect the answer. An answer is kept for 10 "
                   + "minutes, and a failure for 2, after which asking runs the queries again.";
        }

        InvestigationStore.Discard(InvestigationStore.RequestPath(id));
        return $"Huginn did not pick the question up within {seconds}s. It is probably not "
               + "running: a query against Application Insights needs the signed-in Huginn, so "
               + "there is nothing to read while it is closed.";
    }

    private const int DefaultInvestigateWait = 45;

    /// <summary>
    /// Under the minute Claude Code allows a call to an HTTP server. A longer wait is never
    /// answered: the client has hung up by the time the reply is written.
    /// </summary>
    private const int MaxWait = 50;

    /// <summary>How long a tool waits for the running Huginn, kept within what a client allows.</summary>
    private static int Wait(JsonObject args, int fallback) =>
        Math.Min(Count(args, "waitSeconds", fallback), MaxWait);

    /// <summary>
    /// The findings a question names. A subject spelled exactly as Huginn gave it is that
    /// finding, even beside another differing only in case.
    /// </summary>
    private static List<JsonNode?> Candidates(
        JsonNode snapshot, string subject, string resource, string kind)
    {
        List<JsonNode?> named = [.. Array(snapshot, "services")
            .Where(f => Same(Str(f, "subject"), subject) || SameRoute(f, subject))
            .Where(f => resource.Length == 0 || Same(Str(f, "resource"), resource))
            .Where(f => kind.Length == 0 || Same(Str(f, "kind"), kind))];

        List<JsonNode?> exact = [.. named.Where(f => Str(f, "subject") == subject)];
        return exact.Count > 0 ? exact : named;
    }

    /// <summary>Says what there is to investigate, for a subject that named nothing.</summary>
    private static string Investigable(JsonNode snapshot)
    {
        List<string> subjects = [.. Array(snapshot, "services")
            .Where(f => !Bool(f, "muted"))
            .Select(f => $"  {Str(f, "kind")} on {Str(f, "resource")}: {Str(f, "subject")}")
            .Take(20)];

        return subjects.Count == 0
            ? "Huginn is currently reporting no service findings."
            : "Findings that can be investigated:" + Environment.NewLine
              + string.Join(Environment.NewLine, subjects);
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>A route finding named in any of its spellings, as Huginn matches it itself.</summary>
    private static bool SameRoute(JsonNode? finding, string subject) =>
        Enum.TryParse(Str(finding, "kind"), out Models.FindingKind kind)
        && kind is Models.FindingKind.FailureRate or Models.FindingKind.Latency
        && Models.RouteName.KeyOfTemplate(Str(finding, "subject")) == Models.RouteName.KeyOfTemplate(subject);

    private static JsonNode? ReadSnapshot()
    {
        try
        {
            return File.Exists(SnapshotStore.Path)
                ? JsonNode.Parse(File.ReadAllText(SnapshotStore.Path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// How old the answer is. Everything else is only as true as Huginn's last poll, and a reader
    /// that does not know the age cannot tell a quiet system from a stopped one.
    /// </summary>
    private static string Freshness(JsonNode snapshot)
    {
        string raw = Str(snapshot, "generatedAt");
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out DateTimeOffset at))
            return "Snapshot age unknown.";

        TimeSpan age = DateTimeOffset.UtcNow - at;
        string ago = age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}h ago"
            : $"{(int)age.TotalDays}d ago";

        string warning = age.TotalMinutes > 45
            ? "  (stale: Huginn may not be running, so read this as history rather than now)"
            : "";

        return $"Huginn snapshot written {ago}{warning}.";
    }

    private static JsonArray Array(JsonNode snapshot, string name) =>
        snapshot[name] as JsonArray ?? [];

    private static string Status(JsonNode snapshot)
    {
        StringBuilder text = new();

        // The verdict first: how the shipped app is doing, before what feeds it.
        if (snapshot["health"] is JsonObject health)
        {
            text.AppendLine($"NOW  {Str(health, "level").ToUpperInvariant()}: {Str(health, "detail")}");
            foreach (JsonNode? release in Array(health, "releases"))
                text.AppendLine($"  [{Str(release, "level")}] {Str(release, "line")}");
            if (health["server"] is JsonObject server)
                text.AppendLine($"  [{Str(server, "level")}] {Str(server, "line")}");
            text.AppendLine();
        }

        JsonArray people = Array(snapshot, "activeUsers");
        if (people.Count > 0)
        {
            text.AppendLine("PEOPLE  (distinct, as each source counts them)");
            foreach (JsonNode? source in people)
            {
                var en = System.Globalization.CultureInfo.GetCultureInfo("en-US");
                string longer = !Bool(source, "countsPeopleOverTime")
                    ? " (a device count; not people over longer spans)"
                    : (source?["last30d"] is null ? "" : $", {Num(source, "last30d").ToString("N0", en)} in 30 days")
                      + (source?["last60d"] is null ? "" : $", {Num(source, "last60d").ToString("N0", en)} in {Num(source, "coveredDays")} days");
                text.AppendLine($"  {Str(source, "source")}, {Str(source, "counts")}: "
                                + $"{Num(source, "last24h").ToString("N0", en)} in 24h, "
                                + $"{Num(source, "last7d").ToString("N0", en)} in 7 days{longer}");
            }
            text.AppendLine();
        }

        text.AppendLine("SOURCES");
        foreach (JsonNode? source in Array(snapshot, "sources"))
        {
            if (source == null) continue;
            string flag = Bool(source, "needsAttention") ? "   <-- needs attention" : "";

            // The message, where there is one, already says everything the state does.
            string message = Str(source, "message");
            string said = message.Length > 0 ? message : Str(source, "state");

            text.AppendLine($"  {Str(source, "name")}: {said}{flag}");
        }

        JsonArray crashes = Array(snapshot, "crashes");
        List<JsonNode?> raised =
            [.. crashes.Where(c => Bool(c, "raised") && !Bool(c, "muted"))];

        // The same two lists the pane shows: what changed, then what is biggest right now.
        // Biggest on the shipped app: a crash only older releases have is counted, not listed,
        // and one that cannot be judged against a release is ranked by its fortnight's daily
        // average, as the pane does.
        List<JsonNode?> candidates =
        [
            .. crashes.Where(c => !Bool(c, "raised") && !Bool(c, "muted") && !Bool(c, "setAside")
                                  && Str(c, "kind") == "crash"),
        ];
        int oldOnly = candidates.Count(c => OnCurrentRelease(c) == false);
        List<JsonNode?> top =
        [
            .. candidates.Where(c => OnCurrentRelease(c) != false)
                .OrderByDescending(c => OnCurrentRelease(c) is null ? (Num(c, "recentUsers") + 13) / 14 : Num(c, "currentReleaseUsers24h"))
                .ThenByDescending(c => OnCurrentRelease(c) is null ? (Num(c, "recentUsers") + 1) / 2 : Num(c, "currentReleaseUsers7d"))
                .Take(5),
        ];

        List<string> releases =
        [
            .. Array(snapshot, "currentReleases")
                .GroupBy(r => Str(r, "project"))
                .Select(g => $"{g.Key}: {string.Join(", ", g.Select(ReleaseLabel))}"),
        ];
        if (releases.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("CURRENT RELEASES  (newest seen per platform in the last 7 days)");
            foreach (string line in releases) text.AppendLine($"  {line}");
        }

        text.AppendLine();
        text.AppendLine($"CRASHES  ({raised.Count} raised of {crashes.Count} unresolved, "
                        + "seen in the last 14 days)");
        foreach (JsonNode? crash in raised.Take(10))
            AppendCrash(text, crash, $"[{Str(crash, "raisedReason")}] ");

        if (top.Count > 0)
            text.AppendLine(releases.Count > 0
                ? "  Most people reached on the current releases:"
                : "  Most people reached in the last 14 days:");
        foreach (JsonNode? crash in top) AppendCrash(text, crash, "");
        if (oldOnly > 0)
            text.AppendLine($"  {oldOnly} seen only on older releases, left out above "
                            + "(huginn_crashes lists them with onCurrentRelease false).");

        JsonArray services = Array(snapshot, "services");
        List<JsonNode?> active = [.. services.Where(f => !Bool(f, "muted"))];

        text.AppendLine();
        text.AppendLine($"SERVICES  ({active.Count} findings)");
        foreach (JsonNode? finding in active.Take(10))
        {
            string resource = Str(finding, "resource");
            string subject = Str(finding, "subject");
            string where = subject == resource ? resource : $"{resource} · {subject}";

            text.AppendLine($"  [{Str(finding, "kind")}] {where}");
            text.AppendLine($"      {Str(finding, "detail")}{Suffix(finding, "context", " - ")}"
                            + Suffix(finding, "trend", " - "));
            if (Str(finding, "audience").Length > 0)
                text.AppendLine($"      {Str(finding, "audience")}");
        }

        text.AppendLine();
        text.AppendLine("PULL REQUESTS");
        foreach (IGrouping<string, JsonNode?> queue in Array(snapshot, "pullRequests")
                     .GroupBy(pr => Str(pr, "queue")))
        {
            text.AppendLine($"  {queue.Key}: {queue.Count()}");
            foreach (JsonNode? pr in queue.Take(5))
                text.AppendLine($"      !{Num(pr, "id")} {Str(pr, "title")} "
                                + $"({Str(pr, "repository")})");
        }

        JsonArray builds = Array(snapshot, "builds");
        if (builds.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("BUILDS");
            foreach (JsonNode? build in builds)
                text.AppendLine($"  [{Str(build, "status")}] {Str(build, "definition")} "
                                + $"on {Str(build, "branch")}"
                                + (Bool(build, "retrying") && Str(build, "status") != "retrying"
                                    ? ", retrying"
                                    : ""));
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>One crash as two lines: what it is, then how far it has reached.</summary>
    private static void AppendCrash(StringBuilder text, JsonNode? crash, string prefix)
    {
        string firstSeen = Str(crash, "firstSeen");
        string day = firstSeen.Length >= 10 ? firstSeen[..10] : firstSeen;

        text.AppendLine($"  {prefix}{Str(crash, "shortId")} {Str(crash, "title")}");
        text.AppendLine($"      {Num(crash, "users")} users since {day}, "
                        + $"{Num(crash, "recentUsers")} in the last {Str(crash, "recentWindow")}"
                        + Suffix(crash, "trend", " - ") + Suffix(crash, "releases", " - "));

        if (Str(crash, "fix").Length > 0) text.AppendLine($"      {Str(crash, "fix")}");
        if (Str(crash, "sameAs").Length > 0) text.AppendLine($"      {Str(crash, "sameAs")}");

        switch (OnCurrentRelease(crash))
        {
            case true:
                text.AppendLine($"      {Num(crash, "currentReleaseUsers24h")} on the current release in 24h, "
                                + $"{Num(crash, "currentReleaseUsers7d")} in 7d ({Str(crash, "currentReleases")})");
                break;
            case false:
                text.AppendLine("      not seen on the current releases in 7d");
                break;
        }
    }

    private static string ReleaseLabel(JsonNode? release)
    {
        string label = Str(release, "label");
        if (label.Length == 0) label = $"{Str(release, "platform")} {Str(release, "version")}";
        string health = Str(release, "health");
        return health.Length > 0 ? $"{label} ({health} in 24h)" : label;
    }

    /// <summary>Null when the crash could not be judged against a current release.</summary>
    private static bool? OnCurrentRelease(JsonNode? crash) =>
        crash?["onCurrentRelease"] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            ? v.GetValue<bool>()
            : null;

    /// <summary>Active users, current releases and the verdict, as one JSON object.</summary>
    private static string Usage(JsonNode snapshot) =>
        new JsonObject
        {
            ["activeUsers"] = snapshot["activeUsers"]?.DeepClone() ?? new JsonArray(),
            ["currentReleases"] = snapshot["currentReleases"]?.DeepClone() ?? new JsonArray(),
            ["health"] = snapshot["health"]?.DeepClone(),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static string Crashes(JsonNode snapshot, JsonObject args)
    {
        bool onlyRaised = Flag(args, "onlyRaised", false);
        bool includeMuted = Flag(args, "includeMuted", false);
        bool allTime = Str(args, "sort") == "allTime";
        string kind = Str(args, "kind");
        int limit = Count(args, "limit", 20);

        IEnumerable<JsonNode?> crashes = Array(snapshot, "crashes")
            .Where(c => !onlyRaised || Bool(c, "raised"))
            .Where(c => includeMuted || (!Bool(c, "muted") && (!Bool(c, "setAside") || Bool(c, "raised"))))
            .Where(c => kind.Length == 0 || Str(c, "kind") == kind);

        // The snapshot is in fortnight order already. Ordering is stable, so all time keeps it
        // as the tiebreak.
        if (allTime) crashes = crashes.OrderByDescending(c => Num(c, "users"));

        return Dump([.. crashes.Take(limit).Select(c => c?.DeepClone())]);
    }

    private static string Services(JsonNode snapshot, JsonObject args)
    {
        string kind = args["kind"]?.GetValue<string>() ?? "";
        bool includeMuted = Flag(args, "includeMuted", false);
        int limit = Count(args, "limit", 20);
        bool full = Flag(args, "full", false);

        return Dump([.. Array(snapshot, "services")
            .Where(f => kind.Length == 0
                        || string.Equals(Str(f, "kind"), kind, StringComparison.OrdinalIgnoreCase))
            .Where(f => includeMuted || !Bool(f, "muted"))
            .Take(limit)
            .Select(f => full ? f?.DeepClone() : Without(f, "series", "portalUrl"))]);
    }

    /// <summary>A copy of the node with the named properties left out.</summary>
    private static JsonNode? Without(JsonNode? node, params string[] names)
    {
        JsonNode? copy = node?.DeepClone();
        if (copy is JsonObject properties)
        {
            foreach (string name in names) properties.Remove(name);
        }
        return copy;
    }

    private static string PullRequests(JsonNode snapshot, JsonObject args)
    {
        string queue = args["queue"]?.GetValue<string>() ?? "";

        return Dump([.. Array(snapshot, "pullRequests")
            .Where(pr => queue.Length == 0
                         || string.Equals(Str(pr, "queue"), queue, StringComparison.OrdinalIgnoreCase))
            .Select(pr => pr?.DeepClone())]);
    }

    /// <summary>
    /// Sets or withdraws an agent's ready-to-merge mark, then has the running Huginn read the pull
    /// request again, so the answer says what it now shows rather than what was asked for.
    /// </summary>
    private static string MarkReady(JsonNode snapshot, JsonObject args)
    {
        int id = Count(args, "pullRequestId", 0);
        string agent = (args["agent"]?.ToString() ?? "").Trim();
        string head = (args["head"]?.ToString() ?? "").Trim();
        string note = (args["note"]?.ToString() ?? "").Trim().ReplaceLineEndings(" ");
        bool ready = args["ready"]?.GetValueKind() != JsonValueKind.False;

        if (id == 0) return "Name the pull request by its number, as pullRequestId.";
        if (agent.Length == 0) return "Say who you are, as agent, so the person merging knows whose word it is.";

        JsonArray prs = Array(snapshot, "pullRequests");
        if (!prs.Any(pr => Num(pr, "id") == id))
        {
            return $"Huginn does not track !{id}, so it has nowhere to show the mark. It tracks the "
                   + "pull requests its user created or is asked to review; if !" + id + " is one "
                   + "and was opened moments ago, call huginn_refresh and try again.";
        }

        if (!ready)
        {
            bool had = ReadyToMergeStore.Unmark(id);
            return had ? $"Took back the mark on !{id}." + Reread(id, args, withdrawn: true)
                       : $"!{id} had no ready mark to take back.";
        }

        if (head.Length < ReadyToMerge.MinimumHead)
            return $"Give the head you checked as head, at least {ReadyToMerge.MinimumHead} characters of its commit id.";

        HashSet<int> tracked = [.. prs.Select(pr => (int)Num(pr, "id"))];
        ReadyToMergeStore.Mark(new Models.ReadyMark
        {
            PullRequestId = id, Head = head, Agent = agent, Note = note, MarkedAt = DateTimeOffset.UtcNow,
        }, tracked);

        return $"Marked !{id} ready to merge on {head}, from {agent}." + Reread(id, args, withdrawn: false);
    }

    /// <summary>What the running Huginn shows of the pull request once it has read it again.</summary>
    private static string Reread(int id, JsonObject args, bool withdrawn)
    {
        int seconds = Wait(args, 30);
        string before = Str(ReadSnapshot(), "generatedAt");
        SnapshotStore.RequestRefresh();

        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            JsonNode? snapshot = ReadSnapshot();
            string now = Str(snapshot, "generatedAt");
            if (now.Length == 0 || now == before) continue;

            JsonNode? pr = Array(snapshot!, "pullRequests").FirstOrDefault(p => Num(p, "id") == id);
            if (pr is null) return $" Huginn no longer lists !{id}: it has probably merged or been abandoned.";
            if (withdrawn) return " Huginn no longer shows it as ready.";

            string dropped = Str(pr, "readyDropped");
            if (dropped.Length > 0) return $" Huginn has the mark but does not show it, since {dropped}.";
            return Str(pr, "queue") == "acknowledged"
                ? " Huginn shows it, among the pull requests its user has acknowledged."
                : " Huginn shows it first, as ready to merge.";
        }

        return $" Huginn did not answer within {seconds}s; the mark is saved and shows when it next reads the pull request.";
    }

    private static string Dump(JsonArray items) =>
        items.Count == 0
            ? "[]"
            : items.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static string Str(JsonNode? node, string name)
    {
        JsonNode? value = node?[name];
        return value == null ? "" : value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : value.ToString();
    }

    private static bool Bool(JsonNode? node, string name) =>
        node?[name]?.GetValueKind() == JsonValueKind.True;

    private static long Num(JsonNode? node, string name) =>
        node?[name] is { } value && long.TryParse(value.ToString(), out long parsed) ? parsed : 0;

    private static string Suffix(JsonNode? node, string name, string separator)
    {
        string value = Str(node, name);
        return value.Length == 0 ? "" : separator + value;
    }

    private static bool Flag(JsonObject args, string name, bool fallback)
    {
        JsonNode? node = args[name];
        return node == null ? fallback : node.GetValueKind() == JsonValueKind.True;
    }

    private static int Count(JsonObject args, string name, int fallback)
    {
        JsonNode? node = args[name];
        return node != null && int.TryParse(node.ToString(), out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }

    private static JsonObject Text(string body) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body }),
    };

    private static JsonObject Result(JsonNode? id, JsonNode payload) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = payload,
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}

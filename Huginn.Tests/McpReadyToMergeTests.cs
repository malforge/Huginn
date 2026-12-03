using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Huginn.Models;
using Huginn.Services;
using Huginn.Services.Agent;
using Xunit;

namespace Huginn.Tests;

/// <summary>
/// Marking a pull request ready to merge as an agent does, over a snapshot written where the
/// running app writes it, with this test standing in for the app when it reads it again.
/// </summary>
[Collection(SettingsFile.Name)]
public sealed class McpReadyToMergeTests : IDisposable
{
    private const string Head = "93228000c89aa1b2c3d4e5f60718293a4b5c6d7e";

    public McpReadyToMergeTests()
    {
        Directory.CreateDirectory(AppSettings.SettingsDir);
        Forget();
    }

    public void Dispose() => Forget();

    private static void Forget()
    {
        foreach (string path in new[] { SnapshotStore.Path, ReadyToMergeStore.Path, SnapshotStore.RefreshRequestPath })
            try { File.Delete(path); } catch { }
    }

    private static void WriteSnapshot(params JsonObject[] prs) => File.WriteAllText(SnapshotStore.Path, new JsonObject
    {
        ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        ["pullRequests"] = new JsonArray([.. prs]),
    }.ToJsonString());

    private static JsonObject Pr(int id, string queue = "mine", string? dropped = null) => new()
    {
        ["id"] = id, ["title"] = "Count the people who log in", ["queue"] = queue, ["head"] = Head,
        ["readyDropped"] = dropped,
    };

    private static string Call(JsonObject arguments)
    {
        JsonObject request = new()
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "huginn_ready_to_merge", ["arguments"] = arguments },
        };
        JsonNode response = JsonNode.Parse(McpServer.Respond(request.ToJsonString())!)!;
        return response["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }

    /// <summary>Plays the running app: on the refresh request, writes the snapshot it would then write.</summary>
    private static Task AnswerRefresh(JsonObject pr, CancellationToken ct) => Task.Run(() =>
    {
        while (!ct.IsCancellationRequested && !File.Exists(SnapshotStore.RefreshRequestPath)) Thread.Sleep(20);
        Thread.Sleep(20);
        WriteSnapshot(pr);
    }, ct);

    [Fact]
    public async Task A_mark_Huginn_shows_says_so_and_is_kept_on_the_head_given()
    {
        WriteSnapshot(Pr(57667));
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task app = AnswerRefresh(Pr(57667, queue: "ready-to-merge"), cts.Token);

        string answer = Call(new JsonObject
        {
            ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["head"] = "93228000c89",
            ["note"] = "fallback review\nin place of CodeRabbit", ["waitSeconds"] = 5,
        });
        await app;

        Assert.Equal("Marked !57667 ready to merge on 93228000c89, from Lily (agent-2). Huginn shows it first, as ready to merge.", answer);
        ReadyMark mark = Assert.Single(ReadyToMergeStore.Read());
        Assert.Equal((57667, "93228000c89", "fallback review in place of CodeRabbit"), (mark.PullRequestId, mark.Head, mark.Note));
    }

    [Fact]
    public async Task A_mark_Huginn_cannot_show_says_why()
    {
        WriteSnapshot(Pr(57667));
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task app = AnswerRefresh(Pr(57667, dropped: "its head is now aa11bb2, not the 9322800 that was checked"), cts.Token);

        string answer = Call(new JsonObject
        {
            ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["head"] = "93228000c89", ["waitSeconds"] = 5,
        });
        await app;

        Assert.EndsWith("Huginn has the mark but does not show it, since its head is now aa11bb2, not the 9322800 that was checked.", answer);
    }

    [Fact]
    public void A_new_mark_replaces_the_old_one_and_drops_those_on_pull_requests_gone()
    {
        WriteSnapshot(Pr(57667));
        ReadyToMergeStore.Mark(new ReadyMark { PullRequestId = 57667, Head = "1111111", Agent = "Lily (agent-2)" }, new System.Collections.Generic.HashSet<int> { 57667, 1 });
        ReadyToMergeStore.Mark(new ReadyMark { PullRequestId = 1, Head = "2222222", Agent = "Rose (agent-3)" }, new System.Collections.Generic.HashSet<int> { 57667, 1 });

        Call(new JsonObject { ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["head"] = "93228000c89", ["waitSeconds"] = 1 });

        ReadyMark mark = Assert.Single(ReadyToMergeStore.Read());
        Assert.Equal("93228000c89", mark.Head);
    }

    [Fact]
    public void A_mark_can_be_taken_back()
    {
        WriteSnapshot(Pr(57667));
        Call(new JsonObject { ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["head"] = "93228000c89", ["waitSeconds"] = 1 });

        string answer = Call(new JsonObject { ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["ready"] = false, ["waitSeconds"] = 1 });

        Assert.StartsWith("Took back the mark on !57667.", answer);
        Assert.Empty(ReadyToMergeStore.Read());
        Assert.Equal("!57667 had no ready mark to take back.",
            Call(new JsonObject { ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["ready"] = false }));
    }

    [Fact]
    public void A_pull_request_Huginn_does_not_track_or_a_head_too_short_is_refused()
    {
        WriteSnapshot(Pr(57667));

        Assert.StartsWith("Huginn does not track !1,",
            Call(new JsonObject { ["pullRequestId"] = 1, ["agent"] = "Lily (agent-2)", ["head"] = "93228000c89" }));
        Assert.StartsWith("Give the head you checked",
            Call(new JsonObject { ["pullRequestId"] = 57667, ["agent"] = "Lily (agent-2)", ["head"] = "932" }));
        Assert.Empty(ReadyToMergeStore.Read());
    }
}

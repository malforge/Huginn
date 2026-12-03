using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Huginn.Models;

namespace Huginn.Services.Agent;

/// <summary>
/// The ready-to-merge marks agents set, in a file beside the snapshot. Agents write it through
/// the MCP server, from as many sessions as are running; the app only reads it.
/// </summary>
public static class ReadyToMergeStore
{
    public static string Path => System.IO.Path.Combine(AppSettings.SettingsDir, "ready-to-merge.json");

    private static string LockPath => Path + ".lock";

    /// <summary>The marks as last written, newest per pull request. Empty when there are none or the file cannot be read.</summary>
    public static IReadOnlyList<ReadyMark> Read()
    {
        try
        {
            return File.Exists(Path)
                ? JsonSerializer.Deserialize(File.ReadAllText(Path), AgentJson.Default.ListReadyMark) ?? []
                : [];
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the ready-to-merge marks: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Sets or replaces the mark on one pull request, and drops those on any no longer tracked,
    /// which have merged or been abandoned.
    /// </summary>
    public static void Mark(ReadyMark mark, IReadOnlySet<int> tracked) =>
        Change(marks => [.. marks.Where(m => m.PullRequestId != mark.PullRequestId && tracked.Contains(m.PullRequestId)), mark]);

    /// <summary>Withdraws the mark on one pull request. False when it had none.</summary>
    public static bool Unmark(int pullRequestId)
    {
        bool had = false;
        Change(marks =>
        {
            had = marks.Any(m => m.PullRequestId == pullRequestId);
            return [.. marks.Where(m => m.PullRequestId != pullRequestId)];
        });
        return had;
    }

    /// <summary>
    /// Reads, changes and writes the marks under a lock, since two sessions may mark at once, and
    /// through a temporary file so the app never reads half of one.
    /// </summary>
    private static void Change(Func<List<ReadyMark>, List<ReadyMark>> change)
    {
        Directory.CreateDirectory(AppSettings.SettingsDir);
        using FileStream held = Hold();

        List<ReadyMark> marks = [.. Read()];
        string temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(change(marks), AgentJson.Default.ListReadyMark));
        File.Move(temp, Path, overwrite: true);
    }

    private static FileStream Hold()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }
}

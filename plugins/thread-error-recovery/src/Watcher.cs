using System.Text.Json.Nodes;

namespace ThreadErrorRecovery;

internal sealed partial class Watcher
{
    private const string Prompt =
        "请用 $thread-memory 恢复当前线程的上下文，从中断处继续完成任务。\n\n" +
        "查看 memory overview 和相关主题笔记，用 windows 和 transcript 从中断处往前跨窗口回读，按需用 search 和 read 补查原始记录。以最新有效指令为准，核对目标、约束和验收要求。\n\n" +
        "结合工作区、执行结果和进行中的任务核实进度，避免重复操作。涉及多 Agent 时查阅 Board 核对分工和交接。\n\n" +
        "在原有权限和限制内直接续做、验证并交付，无需例行确认。已完成则给出结果，确实受阻时说明原因和所需信息。";

    private readonly string home;
    private readonly Action<string, string, string> report;
    private long started;

    internal Watcher(string home, Action<string, string, string> report)
    {
        this.home = home;
        this.report = report;
        path = LocalStore.DatabasePath(home, "watcher");
        statistics = new Statistics(home);
    }

    internal async Task RunAsync(CancellationToken stop, WatcherConnection? prepared = null)
    {
        started = prepared?.Started ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool loaded = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!loaded)
                {
                    Load();
                    loaded = true;
                }
                await using var server = prepared ?? new WatcherConnection();
                bool connected = prepared is not null;
                prepared = null;
                try
                {
                    if (!connected)
                        await server.ConnectAsync(home, stop);
                    report("connected", "", "Connected to the local Codex server.");
                    await ListenAsync(server, stop);
                }
                finally { server.Drain(Observe); }
            }
            catch (Exception error)
            {
                if (stop.IsCancellationRequested)
                    return;
                string reason = !loaded || error is Microsoft.Data.Sqlite.SqliteException
                    ? $"Watcher database {Path.GetFileName(path)} unavailable"
                    : "Disconnected";
                report("disconnected", "", $"{reason} ({error.GetType().Name}). Retrying in 3 seconds.");
            }
            try { await Task.Delay(3000, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }

    private async Task ListenAsync(WatcherConnection server, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            server.Drain(Observe);
            long now = Now;
            if (recent.RemoveAll(attempt => attempt.Expires <= now) > 0)
                Save();
            var (thread, check) = pending.Count == 0 ? default : pending.MinBy(entry => entry.Value.Due);
            if (check is null || check.Due > now)
            {
                long wait = check is null ? 30_000 : Math.Min(30_000, check.Due - now);
                await server.PollAsync(TimeSpan.FromMilliseconds(wait), stop, Observe);
                continue;
            }

            Check? next = null;
            try
            {
                if (now >= check.Deadline)
                    report("skipped", thread, "The recovery deadline expired.");
                else if (check.Failure is null)
                    next = await CheckFailureAsync(server, thread, check, stop);
                else
                    next = await CheckCompactionAsync(server, thread, check, stop);
            }
            catch (WatcherConnection.Rejected error)
            {
                report("error", thread, error.Message);
            }
            if (next is null)
                Finish(thread, check);
            else
                pending[thread] = next;
            Save();
        }
    }

    private void Observe(JsonObject message)
    {
        if (message["params"] is not JsonObject args || Text(args["threadId"]) is not string thread || !IsThread(thread))
            return;
        string? method = Text(message["method"]);
        if (method == "thread/status/changed" && Text((args["status"] as JsonObject)?["type"]) == "systemError" ||
            method == "turn/completed" && args["turn"] is JsonObject turn && IsFailure(turn))
        {
            if (method == "turn/completed" && Text(args["turn"]?["id"]) is { Length: > 0 } id)
                Count(thread, id, completedAt: Number(args["turn"]?["completedAt"]));
            Schedule(thread, started);
            Save();
        }
    }

    private void Schedule(string thread, long since)
    {
        if (!pending.TryGetValue(thread, out var check))
        {
            long now = Now;
            pending[thread] = new Check(now + 350, now + FailureMs, since);
            report("checking", thread, "Checking the thread and its latest turn after an error.");
        }
        else if (check.Failure is not null)
            pending[thread] = check with { NewSignalSince = since };
    }

    private void Finish(string thread, Check check)
    {
        if (!pending.TryGetValue(thread, out var current) || !ReferenceEquals(current, check))
            return;
        pending.Remove(thread);
        if (check.NewSignalSince is long since)
            Schedule(thread, since);
    }

    // Reads remain recoverable until this point. Persist the decision before
    // sending, then allow just this bounded write to finish during handoff.
    private void Commit(string thread, Check check, CancellationToken stop, string? failure = null)
    {
        stop.ThrowIfCancellationRequested();
        if (failure is not null)
            Remember(thread, failure);
        Finish(thread, check);
        Save();
    }

    private static bool IsFailure(JsonObject turn) =>
        Text(turn["status"]) == "failed" && Text((turn["error"] as JsonObject)?["codexErrorInfo"]) == "cyberPolicy";

    private static bool Matches(JsonObject turn, string failure, long since) =>
        Text(turn["id"]) == failure && IsFailure(turn) && Number(turn["completedAt"]) >= since;

    private static bool HasUserRequest(JsonObject turn)
    {
        if (turn["items"] is not JsonArray items)
            return false;
        var user = items.OfType<JsonObject>().FirstOrDefault(item => Text(item["type"]) == "userMessage");
        return user?["content"] is JsonArray parts && parts.All(part => part is JsonObject obj && Text(obj["text"]) != Prompt);
    }

    private static async Task<string?> MainStatusAsync(WatcherConnection server, string thread, CancellationToken stop)
    {
        return MainStatus(await ReadThreadAsync(server, thread, stop));
    }

    private static string? MainStatus(JsonObject? info)
    {
        if (info is null ||
            Text(info["source"]) is not ("cli" or "vscode" or "appServer") ||
            info["threadSource"] is not null && Text(info["threadSource"]) != "user" ||
            Flag(info["ephemeral"]) != false || info["parentThreadId"] is not null ||
            info["attachedToThreadId"] is not null || info["agentRole"] is not null ||
            info["agentNickname"] is not null || Flag(info["canAcceptDirectInput"]) == false)
            return null;
        return Text((info["status"] as JsonObject)?["type"]);
    }

    private static async Task<JsonObject[]> LatestAsync(WatcherConnection server, string thread,
        string view, CancellationToken stop, int limit = 1)
    {
        var result = await server.RequestAsync("thread/turns/list", new JsonObject
        {
            ["threadId"] = thread, ["limit"] = limit, ["sortDirection"] = "desc", ["itemsView"] = view,
        }, stop);
        if (result["data"] is not JsonArray data || data.Any(item => item is not JsonObject))
            throw new InvalidDataException("Invalid turns list.");
        return data.Cast<JsonObject>().ToArray();
    }

    private Check? Skip(string thread, string detail)
    {
        report("skipped", thread, detail);
        return null;
    }

    private async Task<Check?> CheckFailureAsync(WatcherConnection server, string thread, Check check, CancellationToken stop)
    {
        var info = await ReadThreadAsync(server, thread, stop);
        bool eligible = MainStatus(info) is "systemError" or "idle";
        bool agent = info != null && IsAgent(info);
        if (!eligible && !agent)
        {
            if (info != null && Text(info["source"]) is "cli" or "vscode" or "appServer" &&
                info["attachedToThreadId"] == null && (info["threadSource"] == null || Text(info["threadSource"]) == "user"))
                Count(thread, null, MainIdentity(thread, info));
            return Skip(thread, "The thread is busy or ineligible for recovery.");
        }

        // A status signal alone does not identify the failure. Read only the
        // terminal metadata for subagents and never enter recovery for them.
        var identity = agent ? await AgentIdentityAsync(server, thread, info!, stop) : MainIdentity(thread, info!);
        Count(thread, null, identity);
        var turns = await LatestAsync(server, thread, agent ? "notLoaded" : "summary", stop);
        if (turns.Length > 0 && Text(turns[0]["id"]) is { Length: > 0 } id && Matches(turns[0], id, check.Since))
            Count(thread, id, identity, Number(turns[0]["completedAt"]), check.Deadline - FailureMs);

        // The notification can precede persistence of the terminal turn.
        if (turns.Length == 0 || turns[0]["completedAt"] is null)
            return check.Retry(500);
        if (!eligible)
            return Skip(thread, "Subagent errors are counted only.");
        var failed = turns[0];
        if (Text(failed["id"]) is not { Length: > 0 } failure || handled.Contains((thread, failure)) ||
            !Matches(failed, failure, check.Since) || !HasUserRequest(failed))
            return Skip(thread, "The latest turn is ineligible or was already handled.");

        var head = await LatestAsync(server, thread, "notLoaded", stop);
        if (head.Length == 0 || !Matches(head[0], failure, check.Since) ||
            await MainStatusAsync(server, thread, stop) is not ("systemError" or "idle") || Now >= check.Deadline)
            return Skip(thread, "The thread changed or the check timed out.");

        Commit(thread, check, stop, failure);
        report("compacting", thread, "Requesting context compaction.");
        await server.RequestAsync("thread/compact/start", new JsonObject { ["threadId"] = thread }, CancellationToken.None);
        long now = Now;
        return new Check(now + 500, now + CompactionMs, check.Since, failure);
    }

    private async Task<Check?> CheckCompactionAsync(WatcherConnection server, string thread, Check check, CancellationToken stop)
    {
        var turns = await LatestAsync(server, thread, "notLoaded", stop, 2);
        if (turns.Length == 0 || Text(turns[0]["id"]) is not { Length: > 0 } candidate ||
            check.Candidate is not null && check.Candidate != candidate)
            return Skip(thread, "The latest turn changed or is unavailable.");
        if (candidate == check.Failure)
            return check.Retry(1000);
        if (turns.Length != 2 || !Matches(turns[1], check.Failure!, check.Since))
            return Skip(thread, "The preceding turn no longer matches the original failure.");
        var latest = turns[0];
        if (latest["completedAt"] is null || Text(latest["status"]) == "inProgress")
            return check.Retry(1000) with { Candidate = candidate };
        if (Text(latest["status"]) != "completed" || latest["error"] is not null)
            return Skip(thread, "Compaction did not complete successfully.");

        // Summary projections omit contextCompaction. Only accept a pure
        // compaction turn directly following the same failure.
        var full = await LatestAsync(server, thread, "full", stop);
        if (full.Length == 0 || Text(full[0]["id"]) != candidate || Text(full[0]["status"]) != "completed" ||
            full[0]["error"] is not null || Number(full[0]["completedAt"]) is null ||
            full[0]["items"] is not JsonArray { Count: > 0 } items ||
            items.Any(item => Text((item as JsonObject)?["type"]) != "contextCompaction"))
            return Skip(thread, "Could not confirm that the latest turn contained only compaction.");

        string? status = await MainStatusAsync(server, thread, stop);
        long now = Now;
        if (now >= check.Deadline)
            return Skip(thread, "The recovery deadline expired.");
        if (status == "active")
        {
            long end = check.RecheckedActive ? check.Deadline : Math.Min(check.Deadline, now + 5000);
            return check with { Due = Math.Min(now + 500, end), Deadline = end, Candidate = candidate, RecheckedActive = true };
        }
        if (status != "idle")
            return Skip(thread, "The main thread is unavailable.");

        Commit(thread, check, stop);
        report("resuming", thread, "Asking Codex to resume the main thread.");
        var reply = await server.RequestAsync("turn/start", new JsonObject
        {
            ["threadId"] = thread,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Prompt, ["text_elements"] = new JsonArray() }),
        }, CancellationToken.None);
        if (Text((reply["turn"] as JsonObject)?["id"]) is { Length: > 0 } id)
            Remember(thread, id);
        report("resumed", thread, "Codex accepted the recovery request.");
        return null;
    }
}

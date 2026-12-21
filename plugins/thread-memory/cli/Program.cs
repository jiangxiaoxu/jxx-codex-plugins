using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using ThreadMemoryHook;

namespace ThreadMemoryCli;

internal static partial class Program
{
    internal const int MaxNoteBytes = TopicNotes.MaxNoteBytes;
    internal const int NoteNoticeThresholdKiB = 20;
    internal const int NoteUrgentThresholdKiB = 26;
    internal const int TopicDescriptionNoticeCharacters = 120;
    private const int StdOutputHandle = -11;
    private const string TopicDescriptionGuidance = "Use one brief sentence that says when to open the note.";
    private const string NoteCompactionRequirement = "Compaction required. Condense and save if maintenance is in scope.";
    private const string UrgentCompactionRequirement = "Urgent compaction required. If maintenance is in scope, condense and save before continuing.";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static int Main(string[] args)
    {
        bool plainMemory = args is ["memory", ..];
        try
        {
            var options = CliOptions.Parse(args);
            if (options.Help)
                return WriteStdout(output => output.Write(Utf8.GetBytes(options.Usage() + "\n")));
            Console.CancelKeyPress += (_, signal) =>
            {
                signal.Cancel = true;
                Environment.Exit(Fail("interrupted", "Interrupted by user.", 130));
            };
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
            if (options.Command == "memory")
            {
                if (!Guid.TryParse(options.Thread, out var id))
                    throw new CliInputException(options.Has("--parent")
                        ? "--parent requires CODEX_THREAD_ID with a subagent thread UUID."
                        : "memory requires --thread or CODEX_THREAD_ID with a thread UUID");
                return Memory(options, id);
            }
            options.ResolveStdin();
            return Query(options);
        }
        catch (CliInputException error)
        {
            return Fail(error.Code, error.Message, error.Code == "invalid_arguments" ? 2 : 1);
        }
        catch (RolloutReadException error)
        {
            return Fail("invalid_rollout", error.Message, path: error.Path, line: error.Line,
                hint: error.Message.StartsWith("invalid JSONL", StringComparison.Ordinal)
                    ? "Retry with --salvage to skip damaged records." : null);
        }
        catch (ThreadMemory.InheritanceUnavailable error)
        {
            return Fail("invalid_input", error.Message);
        }
        catch (ThreadMemory.InvalidNoteRollout error)
        {
            return Fail("invalid_rollout", error.Message, path: error.Path, line: 1);
        }
        catch (TopicNotes.TopicException error)
        {
            return Fail(error.Code, error.Message);
        }
        catch (FileNotFoundException error)
        {
            return Fail("not_found", error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            return Fail("permission_denied", error.Message);
        }
        catch (InvalidDataException error)
        {
            return Fail("invalid_rollout", error.Message);
        }
        catch (IOException error)
        {
            return Fail("io_error", error.Message);
        }
        catch (Exception error) when (error is ArgumentException or OverflowException)
        {
            return Fail("invalid_input", error.Message);
        }
        catch (Exception error)
        {
            return Fail("runtime_error", $"{error.GetType().Name}: {error.Message}");
        }

        int Fail(string code, string message, int status = 1, string? path = null, long? line = null, string? hint = null) =>
            WriteError(plainMemory, code, message, status, path, line, hint);
    }

    private static int Query(CliOptions options)
    {
        string? destination = options.One("--output") is string path ? Path.GetFullPath(path) : null;
        if (destination is not null && File.Exists(destination))
            throw new CliInputException($"Output already exists: {destination}", "output_exists");
        // A single attachment lookup completes index verification before any export writes.
        bool canRetry = options.Command switch
        {
            "export-image" or "export-audio" => options.Many("--id").Count == 1,
            "recover" => !options.Has("--export-images"),
            _ => true,
        };
        var source = HistorySource.Open(options, allowIndex: canRetry);
        JsonObject result;
        try
        {
            result = Dispatch(options, source);
        }
        catch (HistoryIndexUnavailable) when (canRetry)
        {
            source = HistorySource.Open(options, allowIndex: false);
            result = Dispatch(options, source);
        }
        var gaps = source.MissingBaseRollouts;
        var damaged = source.DamagedRecords;
        if (gaps.Count != 0)
            result["missing_base_rollouts"] = gaps.DeepClone();
        if (damaged.Count != 0)
        {
            int count = damaged.Count;
            int shown = destination is null ? Math.Min(count, 20) : count;
            result["damaged_records"] = new JsonObject
            {
                ["count"] = count,
                ["truncated"] = shown < count,
                ["items"] = new JsonArray(damaged.Take(shown).Select(item => item?.DeepClone()).ToArray()),
            };
        }

        bool markdown = options.Command == "transcript" && options.One("--format") == "markdown";
        void WriteOutput(Stream output)
        {
            if (markdown)
                output.Write(Utf8.GetBytes(HistoryChat.FormatMarkdown(result)));
            else
                WriteJson(output, writer => result.WriteTo(writer));
        }
        if (destination is null)
            return WriteStdout(WriteOutput);

        long length;
        try
        {
            using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteOutput(file);
            length = file.Position;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183)
        {
            throw new CliInputException($"Output already exists: {destination}", "output_exists");
        }
        var receipt = new JsonObject { ["output"] = destination, ["bytes"] = length };
        if (result.TryGetPropertyValue("next_cursor", out var cursor))
            receipt["next_cursor"] = cursor?.DeepClone();
        if (damaged.Count != 0)
            receipt["damaged_record_count"] = damaged.Count;
        if (gaps.Count != 0)
            receipt["missing_base_rollout_count"] = gaps.Count;
        return WriteDocument(receipt);
    }

    private static JsonObject Dispatch(CliOptions options, HistorySource source) => options.Command switch
    {
        "search" or "read" or "inventory" => HistoryRecords.Run(options, source),
        "tool-input" or "tool-output" => HistoryTools.Run(options, source),
        "transcript" => HistoryChat.Run(options, source),
        "recover" => HistoryRecovery.Run(options, source),
        "inspect" or "lineage" or "windows" or "context" or "tokens" or "instructions" => HistoryMetadata.Run(options, source),
        "images" or "attachments" or "export-image" or "export-audio" => HistoryMedia.Run(options, source),
        _ => throw new InvalidOperationException($"Unrouted command: {options.Command}."),
    };

    private static int Memory(CliOptions options, Guid selectedThread)
    {
        string home = options.Home;
        string threadId = selectedThread.ToString("D");
        if (options.Has("--parent"))
        {
            var header = ThreadMemory.ReadVerifiedHeader(home, threadId, ReadNoteHeader);
            if (!Guid.TryParse(SessionFiles.SpawnParent(header), out var parent) || parent == selectedThread)
                throw new CliInputException("--parent requires a subagent with a valid direct spawn parent.");
            threadId = parent.ToString("D");
        }
        var store = new HookStore(home);
        string action = options.Pattern!;
        string? noteId = options.One("--note");
        switch (action)
        {
            case "topics":
                var entries = TopicNotes.List(store, home, threadId, readHeader: ReadNoteHeader);
                int directoryStatus = WriteStdout(output =>
                {
                    output.Write("## Topic notes\n"u8);
                    if (entries.Count == 0)
                    {
                        output.Write("No topic notes.\n"u8);
                        return;
                    }
                    output.WriteByte((byte)'\n');
                    foreach (var entry in entries)
                        output.Write(Utf8.GetBytes($"- `{entry.Id}` — {entry.Description}\n"));
                });
                if (directoryStatus == 0)
                    WarnTopicDirectory(entries);
                return directoryStatus;
            case "read" when noteId is not null:
                TopicNotes.TopicNote? topic = null;
                string? savedMarkdown;
                if (noteId == "main")
                {
                    savedMarkdown = ThreadMemory.ReadForCli(store, home, threadId, ReadNoteHeader)?.Summary;
                }
                else
                {
                    topic = TopicNotes.Read(store, home, threadId, noteId, readHeader: ReadNoteHeader)
                        ?? throw MissingTopic(noteId, options.Has("--parent"));
                    savedMarkdown = topic.Markdown;
                }

                byte[] markdownBytes = Utf8.GetBytes(savedMarkdown ?? "");
                int status = WriteStdout(output => output.Write(markdownBytes));
                if (status == 0)
                    WarnNoteSize(noteId, markdownBytes.Length,
                        separateFromMarkdown: markdownBytes.Length > 0 && markdownBytes[^1] != (byte)'\n');
                if (status == 0 && savedMarkdown is { Length: > 0 } &&
                    Guid.TryParse(Environment.GetEnvironmentVariable("CODEX_THREAD_ID"), out Guid caller) &&
                    threadId == caller.ToString("D"))
                {
                    if (topic is null)
                        MemoryReads.Record(store, threadId);
                    else
                        TopicReads.Record(store, threadId, topic);
                }
                return status;
            case "write" when noteId is string writeId && writeId != "main":
                using (var topicInput = Console.OpenStandardInput())
                {
                    string markdown = ReadNote(topicInput, writeId);
                    var saved = TopicNotes.Write(store, home, threadId, writeId, markdown, readHeader: ReadNoteHeader);
                    return WriteNoteReceipt(saved.Note.Id, saved.Created ? "created" : "updated", saved.Note.Markdown,
                        descriptionLength: saved.Note.Description.EnumerateRunes().Count());
                }
            case "delete":
                string topicId = options.MemoryDeleteId!;
                if (!TopicNotes.Delete(store, home, threadId, topicId, readHeader: ReadNoteHeader))
                    throw MissingTopic(topicId);
                return WriteStdout(output => output.Write(Utf8.GetBytes($"Deleted topic note: {topicId}.\n")));
            case "write" when noteId == "main":
                break;
            default:
                throw new InvalidOperationException($"Unrouted memory action: {action}.");
        }

        string summary;
        using (var stdin = Console.OpenStandardInput())
            summary = ReadNote(stdin, "main");

        ThreadMemory.Note? current;
        string? inheritance = null;
        try
        {
            current = ThreadMemory.ReadForCli(store, home, threadId, ReadNoteHeader, prepareForWrite: true);
        }
        catch (ThreadMemory.InheritanceUnavailable error)
        {
            current = null;
            inheritance = error.Message;
        }

        if (ThreadMemory.SaveForCli(store, threadId, summary, current?.Revision ?? 0) is null)
            throw new ArgumentException("thread note changed before saving. Read the thread note again.");
        return WriteNoteReceipt("main", "saved", summary, inheritance);
    }

    private static CliInputException MissingTopic(string id, bool parent = false) =>
        new($"No topic note with ID '{id}'. Run memory topics{(parent ? " --parent" : "")} to list topic IDs.", "note_not_found");

    private static int WriteNoteReceipt(string noteId, string action, string markdown,
        string? inheritance = null, int descriptionLength = 0)
    {
        int bytes = Utf8.GetByteCount(markdown);
        double sizeKiB = bytes / 1024.0;
        var receipt = new StringBuilder();
        receipt.Append(FormattableString.Invariant($"Note '{noteId}' {action}. Stored size: {sizeKiB:F2} KiB."));
        if (inheritance is not null)
            receipt.Append(" Note inheritance was unavailable: ").Append(MediaText.OmitDataUrls(inheritance).ReplaceLineEndings(" "));
        receipt.Append('\n');
        int status = WriteStdout(output => output.Write(Utf8.GetBytes(receipt.ToString())));
        if (status == 0)
        {
            WarnNoteSize(noteId, bytes);
            if (descriptionLength > TopicDescriptionNoticeCharacters)
                Console.Error.Write(FormattableString.Invariant(
                    $"Warning [topic_description]: Topic '{noteId}' has {descriptionLength} description characters. {TopicDescriptionGuidance}\n"));
        }
        return status;
    }

    private static void WarnNoteSize(string noteId, int bytes, bool separateFromMarkdown = false)
    {
        if (bytes <= NoteNoticeThresholdKiB * 1024)
            return;

        string requirement = CompactionTier(bytes).Requirement;
        string separator = separateFromMarkdown ? "\n" : "";
        Console.Error.Write(FormattableString.Invariant(
            $"{separator}Warning [note_size]: Note '{noteId}' is {bytes / 1024.0:F2} KiB. {requirement}\n"));
    }

    private static (int ThresholdKiB, string Requirement) CompactionTier(long bytes) =>
        bytes > NoteUrgentThresholdKiB * 1024
            ? (NoteUrgentThresholdKiB, UrgentCompactionRequirement)
            : (NoteNoticeThresholdKiB, NoteCompactionRequirement);

    private static void WarnTopicDirectory(IReadOnlyList<TopicNotes.Entry> entries)
    {
        var largeNotes = entries.Where(entry => entry.SizeBytes > NoteNoticeThresholdKiB * 1024)
            .OrderByDescending(entry => entry.SizeBytes);
        int displayedThresholdKiB = 0;
        foreach (var entry in largeNotes)
        {
            var (thresholdKiB, requirement) = CompactionTier(entry.SizeBytes);
            if (thresholdKiB != displayedThresholdKiB)
            {
                Console.Error.Write(FormattableString.Invariant(
                    $"Warning [note_size]: Topic notes over {thresholdKiB} KiB. {requirement}\n"));
                displayedThresholdKiB = thresholdKiB;
            }
            Console.Error.Write(FormattableString.Invariant($"- '{entry.Id}' ({entry.SizeBytes / 1024.0:F2} KiB)\n"));
        }

        var longDescriptions = entries.Select(entry => (entry.Id, Length: entry.Description.EnumerateRunes().Count()))
            .Where(entry => entry.Length > TopicDescriptionNoticeCharacters).ToArray();
        if (longDescriptions.Length > 0)
        {
            Console.Error.Write(FormattableString.Invariant(
                $"Warning [topic_description]: Topic descriptions over {TopicDescriptionNoticeCharacters} characters. {TopicDescriptionGuidance}\n"));
            foreach (var entry in longDescriptions)
                Console.Error.Write(FormattableString.Invariant($"- '{entry.Id}' ({entry.Length} characters)\n"));
        }
    }

    private static JsonElement ReadNoteHeader(string path)
    {
        try
        {
            return HistorySource.ReadHeader(path);
        }
        catch (RolloutReadException error)
        {
            throw new ThreadMemory.InvalidNoteRollout(path, error.Message);
        }
    }

    private static string ReadNote(Stream stdin, string noteId)
    {
        bool topic = noteId != "main";
        byte[] initial = new byte[MaxNoteBytes + Encoding.UTF8.Preamble.Length];
        int length = stdin.ReadAtLeast(initial, initial.Length, false);
        var prefix = initial.AsSpan(0, length);
        if (prefix.StartsWith(Encoding.UTF8.Preamble))
            prefix = prefix[Encoding.UTF8.Preamble.Length..];

        if (length == initial.Length || prefix.Length > MaxNoteBytes)
        {
            byte[] buffer = new byte[initial.Length];
            char[] chars = new char[Utf8.GetMaxCharCount(initial.Length)];
            var decoder = Utf8.GetDecoder();
            long inputBytes = 0;
            long lastContentByte = 0;
            bool inputContainsText = false;
            Count(prefix);
            while ((length = stdin.Read(buffer)) != 0)
                Count(buffer.AsSpan(0, length));
            decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);

            if (!inputContainsText && !topic)
                throw new ArgumentException("memory write requires a nonempty UTF-8 note on stdin");
            // Only the main note strips trailing line endings before saving.
            long noteBytes = topic ? inputBytes : lastContentByte;
            if (noteBytes > MaxNoteBytes)
            {
                throw new CliInputException(FormattableString.Invariant(
                    $"Note '{noteId}' is {noteBytes / 1024.0:F2} KiB ({noteBytes} UTF-8 bytes) and exceeds the {MaxNoteBytes / 1024} KiB limit. Condense or split the note and retry."),
                    "note_too_large");
            }

            prefix = prefix[..(int)noteBytes];

            void Count(ReadOnlySpan<byte> bytes)
            {
                int decoded = decoder.GetChars(bytes, chars, flush: false);
                inputContainsText = inputContainsText || !MemoryExtensions.IsWhiteSpace(chars.AsSpan(0, decoded));
                int contentEnd = bytes.LastIndexOfAnyExcept((byte)'\r', (byte)'\n');
                if (contentEnd >= 0)
                    lastContentByte = inputBytes + contentEnd + 1;
                inputBytes += bytes.Length;
            }
        }

        string markdown = Utf8.GetString(prefix);
        if (topic)
            return markdown;

        markdown = markdown.TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(markdown))
            throw new ArgumentException("memory write requires a nonempty UTF-8 note on stdin");
        return markdown;
    }

    private static int WriteDocument(JsonObject result) =>
        WriteStdout(output => WriteJson(output, writer => result.WriteTo(writer)));

    private static int WriteStdout(Action<Stream> write)
    {
        try
        {
            // Console's standard stream suppresses Windows broken-pipe errors.
            using var handle = new SafeFileHandle(GetStdHandle(StdOutputHandle), ownsHandle: false);
            using var output = new FileStream(handle, FileAccess.Write);
            write(output);
            return 0;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 109 or 232)
        {
            return 141;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetStdHandle(int standardHandle);

    private static int WriteError(bool plain, string code, string message, int status, string? path,
        long? line, string? hint)
    {
        message = MediaText.OmitDataUrls(message);
        message = message.Length <= 400 ? message : message[..400] + "…";
        hint = hint is not null ? MediaText.OmitDataUrls(hint)
            : status == 2 ? "Run Thread-Memory COMMAND --help for valid options." : null;
        using var output = Console.OpenStandardError();
        if (plain)
        {
            var text = new StringBuilder().Append("Failed [").Append(code).Append("]: ")
                .Append(message.ReplaceLineEndings(" ")).Append('\n');
            if (path is not null)
                text.Append("Path: ").Append(MediaText.OmitDataUrls(path)).Append('\n');
            if (line is long position)
                text.Append("Line: ").Append(position).Append('\n');
            if (hint is not null)
                text.Append("Hint: ").Append(hint).Append('\n');
            output.Write(Encoding.UTF8.GetBytes(text.ToString()));
            return status;
        }
        WriteObject(output, writer =>
        {
            writer.WriteStartObject("error");
            writer.WriteString("code", code);
            writer.WriteString("message", message);
            if (hint is not null)
                writer.WriteString("hint", hint);
            if (path is not null)
                writer.WriteString("path", MediaText.OmitDataUrls(path));
            if (line is long position)
                writer.WriteNumber("line", position);
            writer.WriteEndObject();
        });
        return status;
    }

    private static void WriteObject(Stream output, Action<Utf8JsonWriter> fields) =>
        WriteJson(output, writer =>
        {
            writer.WriteStartObject();
            fields(writer);
            writer.WriteEndObject();
        });

    private static void WriteJson(Stream output, Action<Utf8JsonWriter> document)
    {
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        document(writer);
        writer.Flush();
        output.WriteByte((byte)'\n');
    }
}

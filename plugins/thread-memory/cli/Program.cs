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
    private const int NoteWritingLimitKiB = 26;
    private const int StdOutputHandle = -11;
    private const string Truncation = "\n\n[Summary truncated]";
    private static readonly string NoteSizeNotice = FormattableString.Invariant(
        $"Aim for {NoteNoticeThresholdKiB} KiB or less, with up to {NoteWritingLimitKiB} KiB for essential details.");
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
                    throw new CliInputException("memory requires --thread or CODEX_THREAD_ID with a thread UUID");
                return Memory(options, id.ToString("D"));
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
        "inspect" or "lineage" or "windows" or "tokens" or "instructions" => HistoryMetadata.Run(options, source),
        "images" or "attachments" or "export-image" or "export-audio" => HistoryMedia.Run(options, source),
        _ => throw new InvalidOperationException($"Unrouted command: {options.Command}."),
    };

    private static int Memory(CliOptions options, string threadId)
    {
        string home = options.Home;
        var store = new HookStore(home);
        string action = options.Pattern!;
        string? noteId = options.One("--note");
        switch (action)
        {
            case "topics":
                var entries = TopicNotes.List(store, home, threadId, readHeader: ReadNoteHeader);
                return WriteStdout(output =>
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
                        ?? throw MissingTopic(noteId);
                    savedMarkdown = topic.Markdown;
                }

                int status = WriteStdout(output => output.Write(Utf8.GetBytes(savedMarkdown ?? "")));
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
                    var (markdown, topicTruncated) = ReadNote(topicInput, topic: true);
                    var saved = TopicNotes.Write(store, home, threadId, writeId, markdown, readHeader: ReadNoteHeader);
                    return WriteNoteReceipt(saved.Note.Id, saved.Created ? "created" : "updated", saved.Note.Markdown, topicTruncated);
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
        bool truncated;
        using (var stdin = Console.OpenStandardInput())
            (summary, truncated) = ReadNote(stdin);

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
        return WriteNoteReceipt("main", "saved", summary, truncated, inheritance);
    }

    private static CliInputException MissingTopic(string id) =>
        new($"No topic note with ID '{id}'. Run memory topics to list topic IDs.", "note_not_found");

    private static int WriteNoteReceipt(string noteId, string action, string markdown, bool truncated = false, string? inheritance = null)
    {
        int bytes = Utf8.GetByteCount(markdown);
        double sizeKiB = bytes / 1024.0;
        var receipt = new StringBuilder();
        receipt.Append(FormattableString.Invariant($"Note '{noteId}' {action}. Stored size: {sizeKiB:F2} KiB."));
        if (truncated)
            receipt.Append(FormattableString.Invariant($" Input exceeded {MaxNoteBytes / 1024} KiB and was truncated."));
        if (bytes > NoteNoticeThresholdKiB * 1024)
            receipt.Append(' ').Append(NoteSizeNotice);
        if (inheritance is not null)
            receipt.Append(" Note inheritance was unavailable: ").Append(MediaText.OmitDataUrls(inheritance).ReplaceLineEndings(" "));
        receipt.Append('\n');
        int status = WriteStdout(output => output.Write(Utf8.GetBytes(receipt.ToString())));
        return status == 0 && truncated ? 3 : status;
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

    private static (string Markdown, bool Truncated) ReadNote(Stream stdin, bool topic = false)
    {
        byte[] initial = new byte[MaxNoteBytes + 5];
        int length = stdin.ReadAtLeast(initial, initial.Length, false);
        var value = WithoutBom(initial.AsSpan(0, length));
        bool truncated = false;
        bool inputContainsText = false;
        using var topicHeader = topic && value.Length > MaxNoteBytes ? new MemoryStream() : null;
        int headerLines = 0;
        int lineBytes = 0;
        byte[]? topicBodyPrefix = null;
        int topicBodyBytes = 0;
        if (value.Length > MaxNoteBytes)
        {
            byte[] buffer = new byte[initial.Length];
            char[] chars = new char[Utf8.GetMaxCharCount(initial.Length)];
            var decoder = Utf8.GetDecoder();
            CheckText(value);
            CaptureTopicInput(value);
            truncated = HasNonLineEndingBytes(value[MaxNoteBytes..]);
            int read;
            while ((read = stdin.Read(buffer)) != 0)
            {
                var overflow = buffer.AsSpan(0, read);
                CheckText(overflow);
                truncated |= HasNonLineEndingBytes(overflow);
                CaptureTopicInput(overflow);
            }
            decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
            value = value[..MaxNoteBytes];

            void CheckText(ReadOnlySpan<byte> bytes)
            {
                // Keep decoding after the storage limit to validate the entire input.
                int count = decoder.GetChars(bytes, chars, flush: false);
                inputContainsText = inputContainsText || !MemoryExtensions.IsWhiteSpace(chars.AsSpan(0, count));
            }
        }

        if (topicHeader is not null)
        {
            if (headerLines < 0)
                throw TopicNotes.InvalidDescription();
            int headerBytes = (int)topicHeader.Length;
            string header = Utf8.GetString(topicHeader.GetBuffer().AsSpan(0, headerBytes));
            var (description, _) = TopicNotes.ParseMarkdown(header);
            if (headerBytes > MaxNoteBytes)
            {
                string withoutLineEnding = header.TrimEnd('\r', '\n');
                if (Utf8.GetByteCount(withoutLineEnding) <= MaxNoteBytes)
                    return (withoutLineEnding, truncated);
                return (TruncateTopicBody(TruncateTopicHeader(description), topicBodyPrefix.AsSpan(0, topicBodyBytes)), true);
            }
            if (truncated)
            {
                if (headerBytes > MaxNoteBytes - Truncation.Length)
                    return (DecodeUtf8Prefix(value), true);
                return (TruncateTopicBody(header, value[headerBytes..]), true);
            }
        }

        if (topic)
            return (Utf8.GetString(value), false);

        string markdown = (truncated
            ? DecodeUtf8Prefix(value[..(MaxNoteBytes - Truncation.Length)])
            : Utf8.GetString(value)).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(markdown))
        {
            if (truncated && inputContainsText)
                return (Truncation.TrimStart(), true);
            throw new ArgumentException("memory write requires a nonempty UTF-8 note on stdin");
        }
        return (truncated ? markdown + Truncation : markdown, truncated);

        void CaptureTopicInput(ReadOnlySpan<byte> bytes)
        {
            if (topicHeader is null || headerLines < 0)
                return;
            int consumed = CaptureTopicHeader(topicHeader, bytes, ref headerLines, ref lineBytes);
            if (headerLines != 3 || topicHeader.Length <= MaxNoteBytes || consumed == bytes.Length)
                return;

            // Re-encoding an oversized header can leave room for some of the original body.
            topicBodyPrefix ??= new byte[MaxNoteBytes];
            int take = Math.Min(bytes.Length - consumed, topicBodyPrefix.Length - topicBodyBytes);
            bytes.Slice(consumed, take).CopyTo(topicBodyPrefix.AsSpan(topicBodyBytes));
            topicBodyBytes += take;
        }
    }

    private static int CaptureTopicHeader(MemoryStream header, ReadOnlySpan<byte> bytes, ref int lines, ref int lineBytes)
    {
        int available = bytes.Length;
        while (lines < 3 && !bytes.IsEmpty)
        {
            int newline = bytes.IndexOf((byte)'\n');
            int length = newline < 0 ? bytes.Length : newline + 1;
            if (lines != 1 && lineBytes + length > 5)
            {
                // A delimiter can occupy at most five bytes including CRLF.
                lines = -1;
                break;
            }
            header.Write(bytes[..length]);
            if (newline < 0)
            {
                lineBytes += length;
                return available;
            }
            lines++;
            lineBytes = 0;
            bytes = bytes[length..];
        }
        return available - bytes.Length;
    }

    private static string TruncateTopicHeader(string description)
    {
        const string opening = "---\ndescription: \"";
        const string closing = "\"\n---\n";
        int budget = MaxNoteBytes - opening.Length - closing.Length - Truncation.Length;
        byte[] utf8 = new byte[budget];
        Utf8.GetEncoder().Convert(description.AsSpan(), utf8, flush: true, out _, out int bytes, out _);
        byte[] escaped = new byte[budget];
        JavaScriptEncoder.UnsafeRelaxedJsonEscaping.EncodeUtf8(utf8.AsSpan(0, bytes), escaped, out _, out int written, isFinalBlock: true);
        return opening + Utf8.GetString(escaped.AsSpan(0, written)) + closing;
    }

    private static string TruncateTopicBody(string header, ReadOnlySpan<byte> body)
    {
        int budget = MaxNoteBytes - Utf8.GetByteCount(header) - Truncation.Length;
        return header + DecodeUtf8Prefix(body[..Math.Min(body.Length, budget)]).TrimEnd('\r', '\n') + Truncation;
    }

    private static string DecodeUtf8Prefix(ReadOnlySpan<byte> bytes)
    {
        // The byte limit can fall inside a UTF-8 character.
        char[] chars = new char[bytes.Length];
        int decoded = Utf8.GetDecoder().GetChars(bytes, chars, flush: false);
        return new string(chars, 0, decoded);
    }

    private static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;

    private static bool HasNonLineEndingBytes(ReadOnlySpan<byte> bytes) =>
        bytes.IndexOfAnyExcept((byte)'\r', (byte)'\n') >= 0;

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

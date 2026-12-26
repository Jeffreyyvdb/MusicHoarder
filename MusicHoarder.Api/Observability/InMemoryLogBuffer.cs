using System.Globalization;
using System.Text;

namespace MusicHoarder.Api.Observability;

public sealed record LogBufferEntry(
    long Id,
    DateTime TimestampUtc,
    LogLevel Level,
    string Category,
    string Message,
    string? Exception);

public sealed record LogBufferQueryResult(
    IReadOnlyList<LogBufferEntry> Entries,
    int TotalBuffered,
    int TotalMatched,
    int MaxEntries,
    int MaxBytes);

/// <summary>
/// Thread-safe, bounded in-memory ring buffer for recent structured application logs.
/// Enforces both a fixed entry ceiling and a fixed byte ceiling so verbose logging cannot
/// exhaust container memory.
/// </summary>
public sealed class InMemoryLogBuffer
{
    public const int DefaultMaxEntries = 2_000;
    public const int DefaultMaxBytes = 4 * 1024 * 1024; // 4 MiB
    public const int MaxSingleEntryChars = 8_192; // ~16 KiB UTF-16

    private readonly Lock _gate = new();
    private readonly LinkedList<(LogBufferEntry Entry, int ApproxBytes)> _entries = new();
    private readonly LogRedactor _redactor;
    private readonly TimeProvider _time;
    private int _currentBytes;
    private long _nextId;

    public InMemoryLogBuffer(
        LogRedactor redactor,
        TimeProvider? time = null,
        int maxEntries = DefaultMaxEntries,
        int maxBytes = DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBytes, 0);
        _redactor = redactor;
        _time = time ?? TimeProvider.System;
        MaxEntries = maxEntries;
        MaxBytes = maxBytes;
    }

    public int MaxEntries { get; }
    public int MaxBytes { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public int CurrentBytes
    {
        get
        {
            lock (_gate)
            {
                return _currentBytes;
            }
        }
    }

    public void Add(LogLevel level, string category, string message, Exception? exception = null)
    {
        if (IsExcludedCategory(category))
            return;

        var redactedMessage = Truncate(_redactor.Redact(message), MaxSingleEntryChars);
        var redactedException = exception is null
            ? null
            : Truncate(_redactor.Redact(exception.ToString()), MaxSingleEntryChars);

        var safeCategory = string.IsNullOrWhiteSpace(category) ? "Application" : category;
        var approxBytes = EstimateBytes(safeCategory, redactedMessage, redactedException);

        // If a single entry exceeds the entire byte ceiling, truncate it further so it still fits
        // without leaving the buffer permanently empty.
        if (approxBytes > MaxBytes)
        {
            var budgetChars = Math.Max(64, (MaxBytes / 2) - safeCategory.Length - 64);
            redactedMessage = Truncate(redactedMessage, budgetChars);
            redactedException = null;
            approxBytes = EstimateBytes(safeCategory, redactedMessage, null);
        }

        lock (_gate)
        {
            while (_entries.Count > 0 && (_entries.Count >= MaxEntries || _currentBytes + approxBytes > MaxBytes))
            {
                var oldest = _entries.First!;
                _currentBytes -= oldest.Value.ApproxBytes;
                _entries.RemoveFirst();
            }

            var entry = new LogBufferEntry(
                Id: ++_nextId,
                TimestampUtc: _time.GetUtcNow().UtcDateTime,
                Level: level,
                Category: safeCategory,
                Message: redactedMessage,
                Exception: redactedException);

            _entries.AddLast((entry, approxBytes));
            _currentBytes += approxBytes;
        }
    }

    public LogBufferQueryResult Query(LogLevel minLevel = LogLevel.Trace, string? search = null, int limit = 500)
    {
        var clampedLimit = Math.Clamp(limit, 1, MaxEntries);
        var needle = search?.Trim();
        var hasSearch = !string.IsNullOrEmpty(needle);

        List<LogBufferEntry> matched;
        int totalBuffered;

        lock (_gate)
        {
            totalBuffered = _entries.Count;
            matched = new List<LogBufferEntry>(Math.Min(totalBuffered, clampedLimit));
            foreach (var (entry, _) in _entries)
            {
                if (entry.Level < minLevel)
                    continue;

                if (hasSearch
                    && !entry.Category.Contains(needle!, StringComparison.OrdinalIgnoreCase)
                    && !entry.Message.Contains(needle!, StringComparison.OrdinalIgnoreCase)
                    && (entry.Exception is null || !entry.Exception.Contains(needle!, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                matched.Add(entry);
            }
        }

        var totalMatched = matched.Count;
        var tail = totalMatched > clampedLimit
            ? matched.GetRange(totalMatched - clampedLimit, clampedLimit)
            : matched;

        return new LogBufferQueryResult(
            Entries: tail,
            TotalBuffered: totalBuffered,
            TotalMatched: totalMatched,
            MaxEntries: MaxEntries,
            MaxBytes: MaxBytes);
    }

    public static string FormatPlainText(IReadOnlyList<LogBufferEntry> entries)
    {
        var sb = new StringBuilder(entries.Count * 128);
        foreach (var entry in entries)
        {
            var tag = FormatLevelTag(entry.Level);
            var shortCategory = ShortCategory(entry.Category);
            sb.Append(entry.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            sb.Append(" [");
            sb.Append(tag);
            sb.Append("] ");
            sb.Append(shortCategory);
            sb.Append(": ");
            sb.AppendLine(entry.Message);

            if (!string.IsNullOrWhiteSpace(entry.Exception))
            {
                sb.AppendLine(entry.Exception);
            }
        }
        return sb.ToString();
    }

    public static bool IsExcludedCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return false;

        // ConsoleMagicLinkSender logs live sign-in and invite links; they must never enter the
        // in-app log buffer or support bundles. Microsoft.AspNetCore.Hosting.Diagnostics logs
        // raw request URLs that may contain invite or share tokens.
        return category.Contains("ConsoleMagicLinkSender", StringComparison.OrdinalIgnoreCase)
            || category.Equals("Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatLevelTag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRCE",
        LogLevel.Debug => "DBG ",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERR ",
        LogLevel.Critical => "CRIT",
        _ => "INFO",
    };

    private static string ShortCategory(string category)
    {
        var dot = category.LastIndexOf('.');
        return dot >= 0 && dot + 1 < category.Length ? category[(dot + 1)..] : category;
    }

    private static string Truncate(string value, int maxChars)
    {
        if (value.Length <= maxChars)
            return value;
        return string.Concat(value.AsSpan(0, Math.Max(0, maxChars - 12)), "…[truncated]");
    }

    private static int EstimateBytes(string category, string message, string? exception) =>
        64 + ((category.Length + message.Length + (exception?.Length ?? 0)) * 2);
}

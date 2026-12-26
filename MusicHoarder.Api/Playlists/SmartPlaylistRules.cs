using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MusicHoarder.Api.Playlists;

/// <summary>
/// Structured rule tree for a smart playlist: a root <see cref="SmartRuleGroup"/> of nested
/// <c>all</c> (AND) / <c>any</c> (OR) groups and field predicates, plus sort order and an optional
/// track count cap. Validated against a strict allowlist by <see cref="SmartPlaylistValidator"/>
/// before being previewed, saved, or evaluated.
/// </summary>
public sealed record SmartPlaylistRules(
    SmartRuleGroup Root,
    string? SortBy = null,
    string? SortDirection = null,
    int? Limit = null);

public sealed record SmartRuleGroup(
    string Match,
    IReadOnlyList<SmartRuleNode> Rules);

public sealed record SmartRuleNode(
    string Type,
    string? Field = null,
    string? Operator = null,
    JsonElement? Value = null,
    string? Match = null,
    IReadOnlyList<SmartRuleNode>? Rules = null);

public enum SmartFieldKind
{
    String,
    Numeric,
    Date,
}

public static class SmartPlaylistLimits
{
    /// <summary>Maximum nesting depth of rule groups (root group = depth 1).</summary>
    public const int MaxNestingDepth = 3;

    /// <summary>Maximum total leaf condition nodes across the entire rule tree.</summary>
    public const int MaxConditions = 25;

    /// <summary>Maximum number of tracks returned by a smart playlist.</summary>
    public const int MaxResultLimit = 1000;

    /// <summary>Maximum length of a string predicate value.</summary>
    public const int MaxStringValueLength = 200;

    /// <summary>Maximum number of days for relative date predicates (<c>inLastDays</c>/<c>notInLastDays</c>).</summary>
    public const int MaxRelativeDays = 36_500;
}

public static class SmartPlaylistSerializer
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(SmartPlaylistRules rules) =>
        JsonSerializer.Serialize(rules, JsonOptions);

    public static SmartPlaylistRules? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<SmartPlaylistRules>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool UsesRelativeTime(SmartPlaylistRules rules) =>
        GroupUsesRelativeTime(rules.Root.Rules);

    private static bool GroupUsesRelativeTime(IReadOnlyList<SmartRuleNode>? nodes)
    {
        if (nodes is null) return false;
        foreach (var node in nodes)
        {
            if (string.Equals(node.Type, "group", StringComparison.OrdinalIgnoreCase))
            {
                if (GroupUsesRelativeTime(node.Rules))
                    return true;
            }
            else if (string.Equals(node.Operator, "inLastDays", StringComparison.OrdinalIgnoreCase)
                || string.Equals(node.Operator, "notInLastDays", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Strict allowlist validator and normalizer for <see cref="SmartPlaylistRules"/>. Rejects unknown
/// fields, unsupported operators, malformed values, invalid sort keys, and excessive complexity
/// (nesting depth &gt; 3, conditions &gt; 25, or limit &gt; 1000).
/// </summary>
public static class SmartPlaylistValidator
{
    private static readonly Dictionary<string, (string Canonical, string Label, SmartFieldKind Kind, bool Nullable)> AllowedFields =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["genre"] = ("genre", "Genre", SmartFieldKind.String, true),
            ["artist"] = ("artist", "Artist", SmartFieldKind.String, true),
            ["album"] = ("album", "Album", SmartFieldKind.String, true),
            ["title"] = ("title", "Title", SmartFieldKind.String, true),
            ["year"] = ("year", "Year", SmartFieldKind.Numeric, true),
            ["durationSeconds"] = ("durationSeconds", "Duration (sec)", SmartFieldKind.Numeric, true),
            ["acquiredAtUtc"] = ("acquiredAtUtc", "Date added", SmartFieldKind.Date, true),
            ["indexedAtUtc"] = ("indexedAtUtc", "Date indexed", SmartFieldKind.Date, false),
            ["likedAtUtc"] = ("likedAtUtc", "Favourite", SmartFieldKind.Date, true),
            ["rating"] = ("rating", "Rating", SmartFieldKind.Numeric, true),
            ["playCount"] = ("playCount", "Play count", SmartFieldKind.Numeric, false),
            ["lastPlayedAtUtc"] = ("lastPlayedAtUtc", "Last played", SmartFieldKind.Date, true),
        };

    private static readonly Dictionary<string, string> OperatorLabels =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["equals"] = "is",
            ["notEquals"] = "is not",
            ["contains"] = "contains",
            ["notContains"] = "does not contain",
            ["startsWith"] = "starts with",
            ["endsWith"] = "ends with",
            ["eq"] = "is",
            ["neq"] = "is not",
            ["gt"] = "is greater than",
            ["gte"] = "is at least",
            ["lt"] = "is less than",
            ["lte"] = "is at most",
            ["before"] = "before date",
            ["after"] = "after date",
            ["inLastDays"] = "in the last",
            ["notInLastDays"] = "not in the last",
            ["isEmpty"] = "is empty",
            ["isNotEmpty"] = "is set",
        };

    private static string FormatOperator(string field, string op)
    {
        var trimmed = op.Trim();
        if (string.Equals(field, "likedAtUtc", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(trimmed, "isNotEmpty", StringComparison.OrdinalIgnoreCase))
                return "is liked";
            if (string.Equals(trimmed, "isEmpty", StringComparison.OrdinalIgnoreCase))
                return "is not liked";
            if (string.Equals(trimmed, "inLastDays", StringComparison.OrdinalIgnoreCase))
                return "liked in the last";
            if (string.Equals(trimmed, "notInLastDays", StringComparison.OrdinalIgnoreCase))
                return "not liked in the last";
            if (string.Equals(trimmed, "after", StringComparison.OrdinalIgnoreCase))
                return "liked after";
            if (string.Equals(trimmed, "before", StringComparison.OrdinalIgnoreCase))
                return "liked before";
        }

        if (AllowedFields.TryGetValue(field, out var info) && info.Kind == SmartFieldKind.Date
            && string.Equals(trimmed, "isEmpty", StringComparison.OrdinalIgnoreCase))
        {
            return "is not set";
        }

        return OperatorLabels.TryGetValue(trimmed, out var label) ? label : trimmed;
    }

    private static readonly HashSet<string> StringOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "equals", "notEquals", "contains", "notContains", "startsWith", "endsWith", "isEmpty", "isNotEmpty",
    };

    private static readonly HashSet<string> NumericOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "neq", "gt", "gte", "lt", "lte", "isEmpty", "isNotEmpty",
    };

    private static readonly HashSet<string> DateOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "before", "after", "inLastDays", "notInLastDays", "isEmpty", "isNotEmpty",
    };



    public static (SmartPlaylistRules? Rules, string? Error) Validate(SmartPlaylistRules? rules)
    {
        if (rules is null)
            return (null, "Smart playlist rules are required.");
        if (rules.Root is null)
            return (null, "Smart playlist rules must include a root group.");

        var conditionCount = 0;
        var (normalizedRoot, rootError) = ValidateGroup(rules.Root.Match, rules.Root.Rules, depth: 1, ref conditionCount);
        if (rootError is not null || normalizedRoot is null)
            return (null, rootError ?? "Invalid rule group.");

        if (conditionCount == 0)
            return (null, "Smart playlist rules must include at least one condition.");

        string sortBy = "acquiredAtUtc";
        if (!string.IsNullOrWhiteSpace(rules.SortBy))
        {
            if (!AllowedFields.TryGetValue(rules.SortBy.Trim(), out var sortInfo))
                return (null, $"Unsupported sort field '{rules.SortBy}'.");
            sortBy = sortInfo.Canonical;
        }

        string sortDirection;
        if (string.IsNullOrWhiteSpace(rules.SortDirection))
        {
            var sortKind = AllowedFields[sortBy].Kind;
            sortDirection = sortKind == SmartFieldKind.String ? "asc" : "desc";
        }
        else
        {
            var dir = rules.SortDirection.Trim();
            if (string.Equals(dir, "asc", StringComparison.OrdinalIgnoreCase))
                sortDirection = "asc";
            else if (string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase))
                sortDirection = "desc";
            else
                return (null, "Sort direction must be Ascending or Descending.");
        }

        int? limit = rules.Limit;
        if (limit is { } l)
        {
            if (l < 1 || l > SmartPlaylistLimits.MaxResultLimit)
                return (null, $"Track limit must be between 1 and {SmartPlaylistLimits.MaxResultLimit.ToString("N0", CultureInfo.InvariantCulture)}.");
        }

        return (new SmartPlaylistRules(normalizedRoot, sortBy, sortDirection, limit), null);
    }

    private static (SmartRuleGroup? Group, string? Error) ValidateGroup(
        string? match,
        IReadOnlyList<SmartRuleNode>? nodes,
        int depth,
        ref int conditionCount)
    {
        if (depth > SmartPlaylistLimits.MaxNestingDepth)
            return (null, $"Rule nesting exceeds the maximum depth of {SmartPlaylistLimits.MaxNestingDepth}.");

        var normalizedMatch = NormalizeMatch(match);
        if (normalizedMatch is null)
            return (null, $"Group match mode must be 'all' or 'any' (got '{match ?? ""}').");

        if (nodes is null || nodes.Count == 0)
            return (null, "Each rule group must contain at least one rule.");

        var normalizedNodes = new List<SmartRuleNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node is null)
                return (null, "Rule entry cannot be null.");

            if (string.Equals(node.Type, "group", StringComparison.OrdinalIgnoreCase))
            {
                var (childGroup, childError) = ValidateGroup(node.Match, node.Rules, depth + 1, ref conditionCount);
                if (childError is not null || childGroup is null)
                    return (null, childError);

                normalizedNodes.Add(new SmartRuleNode(
                    Type: "group",
                    Match: childGroup.Match,
                    Rules: childGroup.Rules));
            }
            else if (string.Equals(node.Type, "condition", StringComparison.OrdinalIgnoreCase))
            {
                conditionCount++;
                if (conditionCount > SmartPlaylistLimits.MaxConditions)
                    return (null, $"Smart playlist rules cannot exceed {SmartPlaylistLimits.MaxConditions} conditions.");

                var (normalizedCond, condError) = ValidateCondition(node);
                if (condError is not null || normalizedCond is null)
                    return (null, condError);

                normalizedNodes.Add(normalizedCond);
            }
            else
            {
                return (null, $"Unsupported rule node type '{node.Type}'. Use 'condition' or 'group'.");
            }
        }

        return (new SmartRuleGroup(normalizedMatch, normalizedNodes), null);
    }

    private static (SmartRuleNode? Node, string? Error) ValidateCondition(SmartRuleNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Field))
            return (null, "Condition field is required.");
        if (!AllowedFields.TryGetValue(node.Field.Trim(), out var fieldInfo))
            return (null, $"Unsupported field '{node.Field}'.");

        if (string.IsNullOrWhiteSpace(node.Operator))
            return (null, $"Choose an operator for {fieldInfo.Label}.");

        var opMap = fieldInfo.Kind switch
        {
            SmartFieldKind.String => StringOperators,
            SmartFieldKind.Numeric => NumericOperators,
            SmartFieldKind.Date => DateOperators,
            _ => StringOperators,
        };

        if (!opMap.TryGetValue(node.Operator.Trim(), out var canonicalOp))
            return (null, $"Operator '{FormatOperator(fieldInfo.Canonical, node.Operator)}' is not supported for {fieldInfo.Label}.");

        if (!fieldInfo.Nullable && (canonicalOp is "isEmpty" or "isNotEmpty"))
            return (null, $"Operator '{FormatOperator(fieldInfo.Canonical, canonicalOp)}' is not supported for {fieldInfo.Label}.");

        if (canonicalOp is "isEmpty" or "isNotEmpty")
        {
            return (new SmartRuleNode(
                Type: "condition",
                Field: fieldInfo.Canonical,
                Operator: canonicalOp,
                Value: null), null);
        }

        if (node.Value is not { } rawValue || rawValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (null, $"Enter a value for {fieldInfo.Label} ({FormatOperator(fieldInfo.Canonical, canonicalOp)}).");

        return fieldInfo.Kind switch
        {
            SmartFieldKind.String => ValidateStringValue(fieldInfo.Canonical, fieldInfo.Label, canonicalOp, rawValue),
            SmartFieldKind.Numeric => ValidateNumericValue(fieldInfo.Canonical, fieldInfo.Label, canonicalOp, rawValue),
            SmartFieldKind.Date => ValidateDateValue(fieldInfo.Canonical, fieldInfo.Label, canonicalOp, rawValue),
            _ => (null, "Unsupported field kind."),
        };
    }

    private static (SmartRuleNode?, string?) ValidateStringValue(string field, string fieldLabel, string op, JsonElement rawValue)
    {
        if (rawValue.ValueKind != JsonValueKind.String)
            return (null, $"{fieldLabel} requires a text value.");

        var text = rawValue.GetString()?.Trim();
        if (string.IsNullOrEmpty(text))
            return (null, $"Enter a value for {fieldLabel}.");
        if (text.Length > SmartPlaylistLimits.MaxStringValueLength)
            return (null, $"{fieldLabel} must be {SmartPlaylistLimits.MaxStringValueLength} characters or fewer.");

        var normalized = JsonSerializer.SerializeToElement(text);
        return (new SmartRuleNode(Type: "condition", Field: field, Operator: op, Value: normalized), null);
    }

    private static (SmartRuleNode?, string?) ValidateNumericValue(string field, string fieldLabel, string op, JsonElement rawValue)
    {
        if (!TryReadInt(rawValue, out var number))
            return (null, $"Enter a whole number for {fieldLabel}.");

        if (number < 0)
            return (null, $"{fieldLabel} cannot be negative.");

        if (field == "rating" && (number < 1 || number > 5))
            return (null, "Field 'rating' must be between 1 and 5.");

        var normalized = JsonSerializer.SerializeToElement(number);
        return (new SmartRuleNode(Type: "condition", Field: field, Operator: op, Value: normalized), null);
    }

    /// <summary>Reads a whole number given as a JSON number or as text.</summary>
    private static bool TryReadInt(JsonElement value, out int number)
    {
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt32(out number);
        number = 0;
        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
    }

    private static (SmartRuleNode?, string?) ValidateDateValue(string field, string fieldLabel, string op, JsonElement rawValue)
    {
        if (op is "inLastDays" or "notInLastDays")
        {
            var opLabel = FormatOperator(field, op);
            if (!TryReadInt(rawValue, out var days))
                return (null, $"Enter a whole number of days for {fieldLabel} ({opLabel}).");

            if (days < 1 || days > SmartPlaylistLimits.MaxRelativeDays)
                return (null, $"Enter between 1 and {SmartPlaylistLimits.MaxRelativeDays.ToString("N0", CultureInfo.InvariantCulture)} days for {fieldLabel} ({opLabel}).");

            var normalizedDays = JsonSerializer.SerializeToElement(days);
            return (new SmartRuleNode(Type: "condition", Field: field, Operator: op, Value: normalizedDays), null);
        }

        if (rawValue.ValueKind != JsonValueKind.String)
            return (null, $"Choose a valid date for {fieldLabel} ({FormatOperator(field, op)}).");

        var raw = rawValue.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw) || !TryParseUtcDate(raw, out var parsedUtc))
            return (null, $"Enter a valid date (e.g. 2024-01-15) for {fieldLabel}.");

        // Preserve YYYY-MM-DD if date-only, otherwise ISO-8601 UTC.
        var canonicalDate = raw.Length == 10 && raw[4] == '-' && raw[7] == '-'
            ? parsedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : parsedUtc.ToString("O", CultureInfo.InvariantCulture);

        var normalized = JsonSerializer.SerializeToElement(canonicalDate);
        return (new SmartRuleNode(Type: "condition", Field: field, Operator: op, Value: normalized), null);
    }

    internal static bool TryParseUtcDate(string raw, out DateTime utc)
    {
        if (DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dto))
        {
            utc = dto.UtcDateTime;
            return true;
        }
        utc = default;
        return false;
    }

    private static string? NormalizeMatch(string? match)
    {
        if (string.Equals(match?.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return "all";
        if (string.Equals(match?.Trim(), "any", StringComparison.OrdinalIgnoreCase))
            return "any";
        return null;
    }
}

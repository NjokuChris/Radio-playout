using System.Globalization;
using System.Text.RegularExpressions;

namespace KrystalPlayout.Core;

public sealed record ParsedLibraryQuery
{
    public string RawQuery { get; init; } = string.Empty;
    public string? CategoryCode { get; init; }
    public string? AssetIdFilter { get; init; }
    public string? TextFilter { get; init; }
    public double? MinDurationSeconds { get; init; }
    public double? MaxDurationSeconds { get; init; }
    public bool IsValid { get; init; } = true;
    public string? ValidationMessage { get; init; }
}

/// <summary>
/// Parses WideOrbit-style broadcast media library queries:
/// - Literal text search across metadata fields ("Madonna", "com")
/// - Category prefix ("COM/", "MUS/")
/// - Category + numeric Asset ID ("COM/1234")
/// - Category + space + metadata search ("COM/ Madonna")
/// - Category + duration or range ("MUS/3:00-3:30", "MUS/3 minutes to 3 minutes 30 seconds", "ADV/30s")
/// - Standalone duration or range ("3:00-3:30")
/// </summary>
public static partial class LibrarySearchParser
{
    private static readonly Dictionary<string, string> CategoryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["COM"] = "ADV",
        ["COMM"] = "ADV",
        ["AD"] = "ADV",
        ["ADS"] = "ADV"
    };

    public static ParsedLibraryQuery Parse(string? rawInput, IReadOnlyCollection<string> validCategoryCodes)
    {
        string raw = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return new ParsedLibraryQuery { RawQuery = string.Empty, IsValid = true };

        var knownCodes = new HashSet<string>(validCategoryCodes, StringComparer.OrdinalIgnoreCase);

        int slashIdx = raw.IndexOf('/');
        if (slashIdx > 0)
        {
            string prefix = raw[..slashIdx].Trim();
            string remainderRaw = raw[(slashIdx + 1)..];
            string remainder = remainderRaw.Trim();

            bool isKnownCode = knownCodes.Contains(prefix) ||
                               (CategoryAliases.TryGetValue(prefix, out var aliasTarget) && knownCodes.Contains(aliasTarget));

            // Only treat as category query if prefix matches a configured category code (or alias)
            // OR looks explicitly like a category prefix (2-4 uppercase/alpha chars followed by empty remainder, space, digits, or duration)
            bool looksLikeCategoryQuery = prefix.Length is >= 2 and <= 4 &&
                                          prefix.All(char.IsLetter) &&
                                          (remainder.Length == 0 || remainderRaw.StartsWith(' ') || char.IsDigit(remainder[0]));

            if (isKnownCode)
            {
                string resolvedCode = knownCodes.Contains(prefix)
                    ? knownCodes.First(c => c.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                    : CategoryAliases[prefix];

                if (string.IsNullOrEmpty(remainder))
                {
                    return new ParsedLibraryQuery
                    {
                        RawQuery = raw,
                        CategoryCode = resolvedCode,
                        IsValid = true
                    };
                }

                // Space immediately after slash -> metadata text search (unless it's a natural duration expression)
                if (remainderRaw.StartsWith(' '))
                {
                    if (TryParseDurationExpression(remainder, out double? minS, out double? maxS, out string? durErr))
                    {
                        return new ParsedLibraryQuery
                        {
                            RawQuery = raw,
                            CategoryCode = resolvedCode,
                            MinDurationSeconds = minS,
                            MaxDurationSeconds = maxS,
                            IsValid = durErr == null,
                            ValidationMessage = durErr
                        };
                    }

                    return new ParsedLibraryQuery
                    {
                        RawQuery = raw,
                        CategoryCode = resolvedCode,
                        TextFilter = remainder,
                        IsValid = true
                    };
                }

                // Check duration range / exact duration (e.g., 3:00-3:30, 3 minutes to 3 minutes 30 seconds, 30s-60s)
                if (TryParseDurationExpression(remainder, out double? minSec, out double? maxSec, out string? durationError))
                {
                    return new ParsedLibraryQuery
                    {
                        RawQuery = raw,
                        CategoryCode = resolvedCode,
                        MinDurationSeconds = minSec,
                        MaxDurationSeconds = maxSec,
                        IsValid = durationError == null,
                        ValidationMessage = durationError
                    };
                }

                // Numeric value immediately after slash -> Asset ID search within category
                if (remainder.All(char.IsDigit))
                {
                    return new ParsedLibraryQuery
                    {
                        RawQuery = raw,
                        CategoryCode = resolvedCode,
                        AssetIdFilter = remainder,
                        IsValid = true
                    };
                }

                // Otherwise treat remainder as metadata text within that category
                return new ParsedLibraryQuery
                {
                    RawQuery = raw,
                    CategoryCode = resolvedCode,
                    TextFilter = remainder,
                    IsValid = true
                };
            }
            else if (looksLikeCategoryQuery && (remainder.Length == 0 || remainderRaw.StartsWith(' ') || remainder.All(char.IsDigit) || remainder.Contains(':')))
            {
                string available = string.Join(", ", knownCodes.OrderBy(x => x));
                return new ParsedLibraryQuery
                {
                    RawQuery = raw,
                    IsValid = false,
                    ValidationMessage = $"Category code '{prefix.ToUpperInvariant()}' does not exist. Valid codes: {available}"
                };
            }
        }

        // Check if entire query is a standalone duration range (e.g. "3:00-3:30")
        if (TryParseDurationExpression(raw, out double? sMin, out double? sMax, out string? sErr))
        {
            return new ParsedLibraryQuery
            {
                RawQuery = raw,
                MinDurationSeconds = sMin,
                MaxDurationSeconds = sMax,
                IsValid = sErr == null,
                ValidationMessage = sErr
            };
        }

        // Standard literal search across all searchable metadata fields
        return new ParsedLibraryQuery
        {
            RawQuery = raw,
            TextFilter = raw,
            IsValid = true
        };
    }

    public static bool TryParseDurationExpression(string input, out double? minSeconds, out double? maxSeconds, out string? validationError)
    {
        minSeconds = null;
        maxSeconds = null;
        validationError = null;

        string trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        // 1. Range with "-" or " to "
        string[] parts;
        if (trimmed.Contains(" to ", StringComparison.OrdinalIgnoreCase))
        {
            parts = Regex.Split(trimmed, @"\s+to\s+", RegexOptions.IgnoreCase);
        }
        else if (trimmed.Contains('-') && (trimmed.Contains(':') || Regex.IsMatch(trimmed, @"\d\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes)\b", RegexOptions.IgnoreCase)))
        {
            parts = trimmed.Split('-', 2, StringSplitOptions.TrimEntries);
        }
        else
        {
            parts = new[] { trimmed };
        }

        if (parts.Length == 2)
        {
            bool ok1 = TryParseSingleDuration(parts[0], out double d1, out string? err1);
            bool ok2 = TryParseSingleDuration(parts[1], out double d2, out string? err2);
            if (!ok1 && !ok2) return false;
            if (!ok1 || !ok2)
            {
                validationError = err1 ?? err2 ?? $"Invalid duration range '{trimmed}'. Use format like 3:00-3:30 or '3 minutes to 3 minutes 30 seconds'.";
                return true;
            }
            if (d1 > d2)
            {
                validationError = $"Invalid duration range '{trimmed}': minimum ({parts[0]}) cannot be greater than maximum ({parts[1]}).";
                return true;
            }
            minSeconds = d1;
            maxSeconds = d2;
            return true;
        }

        if (TryParseSingleDuration(parts[0], out double single, out string? singleErr))
        {
            minSeconds = Math.Max(0, single - 0.5);
            maxSeconds = single + 0.999;
            return true;
        }
        if (singleErr != null)
        {
            validationError = singleErr;
            return true;
        }

        return false;
    }

    private static bool TryParseSingleDuration(string token, out double seconds, out string? error)
    {
        seconds = 0;
        error = null;
        string t = token.Trim();
        if (string.IsNullOrEmpty(t)) return false;

        // mm:ss or hh:mm:ss
        var colonMatch = ColonDurationRegex().Match(t);
        if (colonMatch.Success)
        {
            string[] segs = t.Split(':');
            if (segs.Length == 2 &&
                int.TryParse(segs[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                int.TryParse(segs[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
            {
                if (s >= 60 || m < 0 || s < 0)
                {
                    error = $"Invalid time value '{t}': seconds must be between 00 and 59.";
                    return false;
                }
                seconds = m * 60 + s;
                return true;
            }
            if (segs.Length == 3 &&
                int.TryParse(segs[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                int.TryParse(segs[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m3) &&
                int.TryParse(segs[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s3))
            {
                if (m3 >= 60 || s3 >= 60)
                {
                    error = $"Invalid time value '{t}': minutes and seconds must be < 60.";
                    return false;
                }
                seconds = h * 3600 + m3 * 60 + s3;
                return true;
            }
        }

        // Natural expressions: "3 minutes 30 seconds", "3m 30s", "45 seconds", "2 mins"
        var natMatches = NaturalUnitRegex().Matches(t);
        if (natMatches.Count > 0)
        {
            string stripped = NaturalUnitRegex().Replace(t, string.Empty).Replace("and", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (stripped.Length == 0)
            {
                double total = 0;
                foreach (Match match in natMatches)
                {
                    double val = double.Parse(match.Groups["val"].Value, CultureInfo.InvariantCulture);
                    string unit = match.Groups["unit"].Value.ToLowerInvariant();
                    if (unit.StartsWith('h')) total += val * 3600;
                    else if (unit.StartsWith('m')) total += val * 60;
                    else total += val;
                }
                seconds = total;
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^\d{1,2}:\d{2}(:\d{2})?$")]
    private static partial Regex ColonDurationRegex();

    [GeneratedRegex(@"(?<val>\d+(?:\.\d+)?)\s*(?<unit>hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NaturalUnitRegex();
}

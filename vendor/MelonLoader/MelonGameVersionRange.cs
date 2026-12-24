// Adapted from AnomalyLabsIO/MelonLoader, MelonLoader/Attributes/MelonGameVersionRange.cs
// (Apache-2.0). ModLaunch uses System.Version for the three numeric components
// so it can inspect mods without a loader dependency. See PROVENANCE.md.
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace SCPSL.ModLaunch.Core;

internal sealed record MelonGameVersionRange
{
    private Version? lower, upper;
    private bool includeLower, includeUpper;
    private readonly bool numeric;

    internal string Definition { get; }
    internal string Display { get; }

    internal MelonGameVersionRange(string definition)
    {
        Definition = Display = definition;
        if (string.IsNullOrEmpty(definition) || !Parse(definition.Trim()))
            return;
        if (lower is not null && upper is not null &&
            (lower > upper || (lower == upper && !(includeLower && includeUpper))))
            return;

        numeric = true;
        if (lower == upper)
            Display = lower!.ToString();
        else
        {
            var min = lower is null ? "" : (includeLower ? ">=" : ">") + lower;
            var max = upper is null ? "" : (includeUpper ? "<=" : "<") + upper;
            Display = (min + " " + max).Trim();
        }
    }

    internal bool Matches(string? actual)
    {
        if (!numeric)
            return string.IsNullOrEmpty(Definition) || string.Equals(Definition, actual, StringComparison.Ordinal);

        return actual != null && Number(actual, out var version)
            && (lower is null || (includeLower ? version >= lower : version > lower))
            && (upper is null || (includeUpper ? version <= upper : version < upper));
    }

    // Game-specific suffixes (e.g. -publicbeta.2) only match literally. SemVer
    // build metadata does not contribute to the numeric comparison.
    private static bool Number(string text, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        var match = Regex.Match(text, @"^([0-9]+)(\.[0-9]+)?(\.[0-9]+)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$");
        if (!match.Success) return false;
        var parts = match.Groups;
        return Version.TryParse(parts[1].Value + (parts[2].Success ? parts[2].Value : ".0")
            + (parts[3].Success ? parts[3].Value : ".0"), out version);
    }

    private bool Parse(string text)
    {
        if (text.Length == 0)
            return false;
        if (text[0] is '[' or '(')
        {
            if (text.Length < 3 || text[text.Length - 1] is not (']' or ')'))
                return false;
            includeLower = text[0] == '[';
            includeUpper = text[text.Length - 1] == ']';
            var bounds = text.Substring(1, text.Length - 2).Split(',');
            if (bounds.Length == 1)
                return includeLower && includeUpper && Exact(bounds[0].Trim());
            if (bounds.Length != 2)
                return false;
            string min = bounds[0].Trim(), max = bounds[1].Trim();
            return (min.Length == 0 ? !includeLower : Number(min, out lower))
                && (max.Length == 0 ? !includeUpper : Number(max, out upper))
                && (lower is not null || upper is not null);
        }
        if (text[0] is '>' or '<')
        {
            int next = text.IndexOfAny(new[] { '<', '>' }, 1);
            return next < 0 ? Comparator(text)
                : Comparator(text.Substring(0, next)) && Comparator(text.Substring(next));
        }
        if (text[0] is '^' or '~')
            return Compatible(text.Substring(1).Trim(), text[0] == '^');
        if (text is "*" or "x" or "X")
            return Comparator(">=0");
        var wildcard = Regex.Match(text, @"^([0-9]+(?:\.[0-9]+)?)\.[xX*]\z");
        if (wildcard.Success)
            return Compatible(wildcard.Groups[1].Value, false);
        return Exact(text[0] == '=' ? text.Substring(1).Trim() : text);
    }

    private bool Exact(string text)
    {
        includeLower = includeUpper = true;
        if (!Number(text, out lower))
            return false;
        upper = lower;
        return true;
    }

    private bool Comparator(string text)
    {
        bool inclusive = text.Length > 1 && text[1] == '=';
        if (!Number(text.Substring(inclusive ? 2 : 1).Trim(), out var limit))
            return false;
        if (text[0] == '>' && lower is null)
        {
            lower = limit;
            includeLower = inclusive;
        }
        else if (text[0] == '<' && upper is null)
        {
            upper = limit;
            includeUpper = inclusive;
        }
        else return false;
        return true;
    }

    private bool Compatible(string text, bool caret)
    {
        if (!Number(text, out lower))
            return false;
        includeLower = true;
        // Caret increments the first nonzero component, or the last supplied
        // component for all-zero prefixes. Tilde preserves the supplied minor.
        int parts = text.Split('+')[0].Split('.').Length;
        if (parts == 1 || caret && lower.Major != 0)
            upper = lower.Major == int.MaxValue ? null : new Version(lower.Major + 1, 0, 0);
        else if (parts == 2 || !caret || lower.Minor != 0)
            upper = lower.Minor == int.MaxValue ? null : new Version(lower.Major, lower.Minor + 1, 0);
        else
            upper = lower.Build == int.MaxValue ? null : new Version(0, 0, lower.Build + 1);
        return upper is not null;
    }
}

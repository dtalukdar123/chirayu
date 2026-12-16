using System.Globalization;
using System.Text.RegularExpressions;

namespace Hmis.Api.Lab;

/// <summary>
/// Smart reporting (change 061): the note for one value from its flag, and the rules over several values of a test.
/// A rule's condition is clauses joined by &amp;: CODE:L (low or critically low), CODE:H, CODE:LL, CODE:HH, CODE:N (entered, no flag),
/// CODE:A (any flag), or CODE&gt;=n, CODE&gt;n, CODE&lt;=n, CODE&lt;n, CODE=n on the number entered. The same rules run in the browser (lab.js).
/// </summary>
public static partial class LabInterp
{
    [GeneratedRegex(@"^([A-Z0-9_]{1,20})\s*(?::\s*(LL|HH|L|H|N|A)|(>=|<=|>|<|=)\s*(-?\d+(?:\.\d+)?))$")]
    private static partial Regex ClauseRx();

    public sealed record Clause(string Code, string? Flag, string? Op, decimal Number);

    /// <summary>Parses a condition; null with an error message when it cannot be read.</summary>
    public static List<Clause>? Parse(string? condition, out string? error)
    {
        error = null;
        var parts = (condition ?? "").ToUpperInvariant().Split('&', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { error = "Give the condition, e.g. HB:L & MCV:L"; return null; }
        if (parts.Length > 8) { error = "Up to 8 parts joined by &"; return null; }
        var list = new List<Clause>();
        foreach (var p in parts)
        {
            var m = ClauseRx().Match(p);
            if (!m.Success) { error = $"Cannot read '{p}'. Write CODE:L, CODE:H, CODE:LL, CODE:HH, CODE:N, CODE:A or CODE>=number"; return null; }
            list.Add(m.Groups[2].Success
                ? new Clause(m.Groups[1].Value, m.Groups[2].Value, null, 0)
                : new Clause(m.Groups[1].Value, null, m.Groups[3].Value, decimal.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    public static string? Note(ResultLine l, string? flag) => flag switch
    {
        "LL" => l.NoteCritLow ?? l.NoteLow,
        "HH" => l.NoteCritHigh ?? l.NoteHigh,
        "L" => l.NoteLow,
        "H" => l.NoteHigh,
        "A" => l.NoteAbnormal,
        _ => null
    };

    private static bool Holds(Clause c, ResultLine l)
    {
        if (string.IsNullOrWhiteSpace(l.Value)) return false;
        if (l.ResultType == "NUMERIC" && !LabService.TryNumber(l.Value, out _)) return false;   // e.g. "Haemolysed": neither normal nor abnormal
        if (c.Flag is { } f) return f switch
        {
            "L" => l.Flag is "L" or "LL",
            "H" => l.Flag is "H" or "HH",
            "N" => l.Flag is null,
            "A" => l.Flag is not null,
            _ => l.Flag == f
        };
        if (!LabService.TryNumber(l.Value, out var v)) return false;
        return c.Op switch { ">=" => v >= c.Number, "<=" => v <= c.Number, ">" => v > c.Number, "<" => v < c.Number, _ => v == c.Number };
    }

    /// <summary>The rules that apply to a test: every code they name is a parameter of the test.</summary>
    public static List<InterpRuleDto> ForTest(IEnumerable<InterpRuleDto> rules, IReadOnlyCollection<ResultLine> lines)
    {
        var codes = lines.Select(l => l.Code.ToUpperInvariant()).ToHashSet();
        return rules.Where(r => Parse(r.Condition, out _) is { } cs && cs.All(c => codes.Contains(c.Code))).ToList();
    }

    /// <summary>The suggested interpretation: the texts of the matching rules, one per line.</summary>
    public static string? Suggest(IEnumerable<InterpRuleDto> rules, IReadOnlyCollection<ResultLine> lines)
    {
        var byCode = lines.GroupBy(l => l.Code.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
        var texts = rules.Where(r => Parse(r.Condition, out _) is { } cs && cs.All(c => byCode.TryGetValue(c.Code, out var l) && Holds(c, l)))
                         .Select(r => r.Text.Trim()).Distinct().ToList();
        return texts.Count == 0 ? null : string.Join("\n", texts);
    }
}

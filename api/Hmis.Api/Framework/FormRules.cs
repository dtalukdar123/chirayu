using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hmis.Api.Framework;

/// <summary>
/// Rules for form designs and the values entered in them. Mirrors assets/fx.js so the browser and
/// the server agree; the server's answer is the one that counts.
/// </summary>
public static partial class FormRules
{
    public static readonly string[] Types =
        { "text", "textarea", "number", "date", "time", "datetime", "yesno", "select", "radio", "multi", "search", "mobile", "email",
          "patient", "doctor", "department", "employee", "calc", "grid", "heading", "note" };
    public static readonly string[] GridTypes = { "text", "number", "date", "select", "yesno" };
    private static readonly HashSet<string> NoValue = new() { "heading", "note" };
    private static readonly HashSet<string> Choice = new() { "select", "radio", "multi", "search" };
    /// <summary>Field types whose value can filter a data list ("filter by").</summary>
    private static readonly HashSet<string> ParentTypes = new() { "select", "radio", "search", "doctor", "department", "employee", "patient", "text", "number", "date" };
    public const int MaxText = 200, MaxTextarea = 2000, MaxGridRows = 100, MaxFields = 150;

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")] public static partial Regex KeyRx();
    [GeneratedRegex(@"\{([a-z0-9_]+)\}")] private static partial Regex RefRx();
    [GeneratedRegex(@"^[0-9+\-*/().\s{}a-z_]*$")] private static partial Regex FormulaCharsRx();
    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex MobileRx();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]{2,}$")] private static partial Regex EmailRx();
    [GeneratedRegex("^([01][0-9]|2[0-3]):[0-5][0-9]$")] private static partial Regex TimeRx();

    public static bool HasValue(FieldDef f) => !NoValue.Contains(f.Type);
    public static IEnumerable<FieldDef> AllFields(FormDef d) => d.Sections.SelectMany(s => s.Fields);

    // ================================================================== designs

    /// <summary>Cuts text to size so a stored design stays tidy. Does not judge it; Check does that.</summary>
    public static void Tidy(FormDef d)
    {
        d.Sections ??= new();
        d.Sections.RemoveAll(s => s is null);   // JSON [null] would otherwise fail later
        foreach (var s in d.Sections)
        {
            s.Title = Cut(s.Title, 80);
            s.Id = Cut(s.Id, 20);
            s.Fields ??= new();
            s.Fields.RemoveAll(f => f is null);
            foreach (var f in s.Fields) TidyField(f);
        }
    }
    private static void TidyField(FieldDef f)
    {
        f.Id = Cut(f.Id, 20); f.Key = (f.Key ?? "").Trim(); f.Label = (f.Label ?? "").Trim(); f.Type = (f.Type ?? "").Trim();
        f.Help = Cut(f.Help, 150); f.Placeholder = Cut(f.Placeholder, 80); f.Unit = Cut(f.Unit, 12); f.Text = Cut(f.Text, 500);
        f.Formula = Cut(f.Formula, 300); f.List = Cut(f.List, 30); f.DataList = Cut(f.DataList, 20)?.ToUpperInvariant(); f.ParentKey = Cut(f.ParentKey, 40);
        if (f.ShowIf is not null) { f.ShowIf.Key = Cut(f.ShowIf.Key, 40); f.ShowIf.Value = Cut(f.ShowIf.Value, 20) ?? ""; }
        if (f.Options is not null) { f.Options.RemoveAll(o => o is null); foreach (var o in f.Options) { o.Code = (o.Code ?? "").Trim(); o.Name = (o.Name ?? "").Trim(); } }
        if (f.Columns is not null) { f.Columns.RemoveAll(c => c is null); foreach (var c in f.Columns) TidyField(c); }
    }
    private static string? Cut(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }

    /// <summary>
    /// Everything that stops a design from being published. lists = the Lists-and-codes types that exist;
    /// dataLists = the codes of the active data lists (null = do not check them).
    /// </summary>
    public static List<DesignProblem> Check(FormDef d, ISet<string> lists, FormDef? previous, ISet<string>? dataLists = null)
    {
        var out_ = new List<DesignProblem>();
        void Add(FieldDef? f, string m) => out_.Add(new DesignProblem(f?.Id, m));
        if (d.Sections.Count == 0) Add(null, "Add at least one section");
        var fields = AllFields(d).ToList();
        if (!fields.Any(HasValue)) Add(null, "Add at least one field that takes a value");
        if (fields.Count > MaxFields) Add(null, $"A form can have at most {MaxFields} fields");
        var patients = fields.Where(f => f.Type == "patient").ToList();
        if (patients.Count > 1) Add(patients[1], "A form can have only one Patient field");
        var prev = previous is null ? new Dictionary<string, string>() : AllFields(previous).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.First().Type);
        var numberKeys = fields.Where(f => f.Type == "number").Select(f => f.Key).ToList();
        var keys = new HashSet<string>();

        void CheckOptions(FieldDef f, string where, bool inTable)
        {
            if (!string.IsNullOrEmpty(f.DataList))
            {
                if (inTable) { Add(f, $"{where}: table columns cannot use a data list yet; pick a list in Lists and codes"); return; }
                if (!string.IsNullOrEmpty(f.List)) Add(f, $"{where}: pick either a list or a data list, not both");
                if (dataLists is not null && !dataLists.Contains(f.DataList)) Add(f, $"{where}: the data list {f.DataList} does not exist or is inactive");
                return;
            }
            if (!string.IsNullOrEmpty(f.List)) { if (!lists.Contains(f.List)) Add(f, $"{where}: the list {f.List} does not exist"); return; }
            var opts = f.Options ?? new();
            if (opts.Count == 0) Add(f, $"{where}: add the choices, or pick a list");
            if (opts.Count > 100) Add(f, $"{where}: at most 100 choices");
            if (opts.Any(o => o.Name.Length == 0 || o.Name.Length > 80)) Add(f, $"{where}: a choice has no name or a name longer than 80 characters");
            if (opts.Any(o => o.Code.Length == 0 || o.Code.Length > 20)) Add(f, $"{where}: a choice has no code");
            if (opts.Select(o => o.Code).Distinct().Count() != opts.Count) Add(f, $"{where}: two choices are the same");
        }

        foreach (var f in fields)
        {
            var where = f.Label.Length > 0 ? f.Label : "(no label)";
            if (!Types.Contains(f.Type)) { Add(f, $"{where}: unknown field type"); continue; }
            if (f.Label.Length == 0) Add(f, "A field has no label");
            else if (f.Label.Length > 80) Add(f, $"{where}: label is longer than 80 characters");
            if (!KeyRx().IsMatch(f.Key)) Add(f, $"{where}: data name is not valid");
            else if (!keys.Add(f.Key)) Add(f, $"{where}: two fields have the same data name");
            if (f.W is null or < 1 or > 12) Add(f, $"{where}: width must be 1 to 12");
            if (prev.TryGetValue(f.Key, out var oldType) && oldType != f.Type)
                Add(f, $"{where}: the type cannot change after publishing (saved records hold this field). Add a new field instead.");
            if (Choice.Contains(f.Type)) CheckOptions(f, where, false);
            if (f.Type == "search" && f.MinChars is < 1 or > 3) Add(f, $"{where}: letters before searching must be 1 to 3");
            if (!string.IsNullOrEmpty(f.ParentKey))
            {
                var pf = fields.FirstOrDefault(x => x.Key == f.ParentKey);
                if (string.IsNullOrEmpty(f.DataList)) Add(f, $"{where}: \"filter by\" works only with a data list");
                else if (pf is null || ReferenceEquals(pf, f) || !ParentTypes.Contains(pf.Type) || (pf.Type == "search" && pf.Multiple == true))
                    Add(f, $"{where}: \"filter by\" must point to another single-choice field on the form");
                else if (pf.ParentKey == f.Key) Add(f, $"{where}: two fields cannot filter each other");
            }
            if (f.Type == "number" && f.Min is not null && f.Max is not null && f.Min > f.Max) Add(f, $"{where}: lowest is more than highest");
            if (f.Decimals is < 0 or > 4) Add(f, $"{where}: decimals must be 0 to 4");
            if (f.MaxLength is < 1) Add(f, $"{where}: most characters must be 1 or more");
            if (f.Type == "calc") { var m = CheckFormula(f.Formula, numberKeys); if (m is not null) Add(f, $"{where}: {m}"); }
            if (f.Type == "grid")
            {
                var cols = f.Columns ?? new();
                if (cols.Count == 0) Add(f, $"{where}: add at least one column");
                if (cols.Count > 12) Add(f, $"{where}: at most 12 columns");
                var ck = new HashSet<string>();
                foreach (var c in cols)
                {
                    if (c.Label.Length == 0) Add(f, $"{where}: a column has no name");
                    if (!GridTypes.Contains(c.Type)) Add(f, $"{where}: column {c.Label} has a type tables cannot hold");
                    if (!KeyRx().IsMatch(c.Key) || !ck.Add(c.Key)) Add(f, $"{where}: column {c.Label} has a data name that is not valid or is repeated");
                    if (c.Type == "select") CheckOptions(c, $"{where} › {c.Label}", true);
                }
            }
            if (!string.IsNullOrEmpty(f.ShowIf?.Key))
            {
                var t = fields.FirstOrDefault(x => x.Key == f.ShowIf.Key);
                if (t is null || ReferenceEquals(t, f) || !HasValue(t)) Add(f, $"{where}: \"show only when\" points to a field that is not on the form");
            }
        }
        return out_;
    }

    // ================================================================== formulas

    public static string? CheckFormula(string? formula, IList<string> numberKeys)
    {
        if (string.IsNullOrWhiteSpace(formula)) return "Enter the formula";
        if (!FormulaCharsRx().IsMatch(formula)) return "Use only numbers, fields, + - * / and brackets";
        foreach (Match m in RefRx().Matches(formula))
            if (!numberKeys.Contains(m.Groups[1].Value)) return $"{{{m.Groups[1].Value}}} is not a number field on this form";
        // Distinct: two number fields with the same data name are reported elsewhere, and must not crash this.
        try { Evaluate(formula, numberKeys.Distinct().ToDictionary(k => k, _ => (decimal?)7m)); }
        catch (FormatException e) { return e.Message; }
        return null;
    }

    /// <summary>+ - * / and brackets over numbers and {data_name}. Null when an input is empty or the sum is undefined.</summary>
    public static double? Evaluate(string? formula, IReadOnlyDictionary<string, decimal?> values)
    {
        if (string.IsNullOrWhiteSpace(formula)) return null;
        var missing = false;
        var text = RefRx().Replace(formula, m =>
        {
            if (!values.TryGetValue(m.Groups[1].Value, out var v) || v is null) { missing = true; return "0"; }
            return "(" + v.Value.ToString(CultureInfo.InvariantCulture) + ")";
        });
        if (missing) return null;
        var p = new Parser(text);
        var r = p.Expr();
        p.End();
        return double.IsFinite(r) ? r : null;
    }

    private sealed class Parser
    {
        private readonly string _s; private int _i;
        public Parser(string s) { _s = s; }
        private char Peek() { while (_i < _s.Length && _s[_i] == ' ') _i++; return _i < _s.Length ? _s[_i] : '\0'; }
        private static FormatException Bad() => new("Formula is not valid");
        public void End() { if (Peek() != '\0') throw Bad(); }
        public double Expr()
        {
            var v = Term();
            for (;;) { var c = Peek(); if (c == '+') { _i++; v += Term(); } else if (c == '-') { _i++; v -= Term(); } else return v; }
        }
        private double Term()
        {
            var v = Factor();
            for (;;)
            {
                var c = Peek();
                if (c == '*') { _i++; v *= Factor(); }
                else if (c == '/') { _i++; var d = Factor(); v = d == 0 ? double.NaN : v / d; }
                else return v;
            }
        }
        private double Factor()
        {
            var c = Peek();
            if (c == '-') { _i++; return -Factor(); }
            if (c == '(') { _i++; var v = Expr(); if (Peek() != ')') throw Bad(); _i++; return v; }
            var start = _i;
            while (_i < _s.Length && (char.IsAsciiDigit(_s[_i]) || _s[_i] == '.')) _i++;
            if (_i == start) throw Bad();
            return double.TryParse(_s.AsSpan(start, _i - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : throw Bad();
        }
    }

    // ================================================================== values

    /// <summary>Names used to check and show values: active list choices, and the people and places picked.</summary>
    public sealed class Sources
    {
        public Dictionary<string, Dictionary<string, string>> Lists { get; } = new();
        /// <summary>Data list choices looked up for this record, keyed by the field's data name (code → name).</summary>
        public Dictionary<string, Dictionary<string, string>> DataLists { get; } = new();
    }

    public static IEnumerable<OptionDef> OptionsOf(FieldDef f, Sources src) =>
        !string.IsNullOrEmpty(f.DataList)
            ? (src.DataLists.TryGetValue(f.Key, out var dl) ? dl.Select(kv => new OptionDef { Code = kv.Key, Name = kv.Value }) : Enumerable.Empty<OptionDef>())
        : !string.IsNullOrEmpty(f.List)
            ? (src.Lists.TryGetValue(f.List, out var l) ? l.Select(kv => new OptionDef { Code = kv.Key, Name = kv.Value }) : Enumerable.Empty<OptionDef>())
            : (f.Options ?? new());

    public static bool IsEmpty(object? v) => v switch
    {
        null => true,
        string s => s.Length == 0,
        bool b => !b,
        System.Collections.ICollection c => c.Count == 0,
        _ => false
    };

    public static bool Visible(FieldDef f, IReadOnlyDictionary<string, object?> vals)
    {
        if (string.IsNullOrEmpty(f.ShowIf?.Key)) return true;
        vals.TryGetValue(f.ShowIf.Key, out var v);
        var want = f.ShowIf.Value ?? "";
        return v switch
        {
            null => false,
            List<string> list => list.Contains(want),
            Dictionary<string, object?> one => Convert.ToString(one.GetValueOrDefault("code") ?? one.GetValueOrDefault("id"), CultureInfo.InvariantCulture) == want,
            List<Dictionary<string, object?>> many => many.Any(x => Convert.ToString(x.GetValueOrDefault("code"), CultureInfo.InvariantCulture) == want),
            bool b => (b ? "true" : "false") == want,
            decimal d => d.ToString(CultureInfo.InvariantCulture) == want,
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) == want
        };
    }

    /// <summary>Reads one plain value from JSON into a .NET value (string, decimal, bool, list). Returns an error message for a wrong shape.</summary>
    public static object? ReadPlain(FieldDef f, JsonElement? e, out string? error)
    {
        error = null;
        if (e is null || e.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return f.Type switch { "yesno" => false, "multi" => new List<string>(), "number" or "calc" => null, _ => "" };
        var j = e.Value;
        switch (f.Type)
        {
            case "yesno": return j.ValueKind == JsonValueKind.True;
            case "number":
                if (j.ValueKind == JsonValueKind.Number && j.TryGetDecimal(out var n)) return n;
                if (j.ValueKind == JsonValueKind.String)
                {
                    var t = j.GetString()!.Trim();
                    if (t.Length == 0) return null;
                    if (decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n2)) return n2;
                }
                error = "Enter a number"; return null;
            case "multi":
                if (j.ValueKind != JsonValueKind.Array) { error = "Choose from the list"; return new List<string>(); }
                return j.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(100).ToList();
            default:
                if (j.ValueKind == JsonValueKind.String) return j.GetString()!.Trim();
                if (j.ValueKind == JsonValueKind.Number) return j.GetRawText();
                error = "This value is not valid"; return "";
        }
    }

    /// <summary>Checks one value that is already in .NET form. Returns an error message or null.</summary>
    public static string? CheckValue(FieldDef f, object? v, Sources src, DateOnly today)
    {
        if (IsEmpty(v))
        {
            if (f.Required != true) return null;
            if (f.Type == "yesno") return "Tick this box";
            if (f.Type == "grid") return "Add at least one row";
            var pick = f.Type is "select" or "radio" or "multi" or "search" or "patient" or "doctor" or "department" or "employee";
            return (pick ? "Choose " : "Enter ") + f.Label.ToLowerInvariant();
        }
        switch (f.Type)
        {
            case "text":
            case "textarea":
            {
                var cap = f.Type == "text" ? MaxText : MaxTextarea;
                var max = Math.Min(f.MaxLength ?? cap, cap);
                return ((string)v!).Length > max ? $"Use at most {max} characters" : null;
            }
            case "number":
            {
                if (v is not decimal n) return "Enter a number";
                if (f.Min is not null && n < f.Min) return $"Must be at least {f.Min}";
                if (f.Max is not null && n > f.Max) return $"Must be at most {f.Max}";
                var d = f.Decimals ?? 0;
                if (decimal.Round(n, Math.Clamp(d, 0, 4)) != n) return d == 0 ? "Enter a whole number" : $"Use at most {d} decimal places";
                return null;
            }
            case "date":
            {
                if (!DateOnly.TryParseExact((string)v!, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return "Enter a date";
                if (f.NoFuture == true && dt > today) return "Cannot be in the future";
                if (f.NoPast == true && dt < today) return "Cannot be in the past";
                return null;
            }
            case "time": return TimeRx().IsMatch((string)v!) ? null : "Enter a time as HH:MM";
            case "datetime": return DateTime.TryParseExact((string)v!, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? null : "Enter a date and time";
            case "mobile": return MobileRx().IsMatch((string)v!) ? null : "Enter a 10-digit mobile number";
            case "email": return ((string)v!).Length <= 120 && EmailRx().IsMatch((string)v!) ? null : "Enter a valid email address";
            case "select":
            case "radio": return OptionsOf(f, src).Any(o => o.Code == (string)v!) ? null : "Choose from the list";
            case "multi": return ((List<string>)v!).All(c => OptionsOf(f, src).Any(o => o.Code == c)) ? null : "Choose from the list";
            case "grid":
            {
                var rows = (List<Dictionary<string, object?>>)v!;
                if (rows.Count > MaxGridRows) return $"At most {MaxGridRows} rows";
                for (var r = 0; r < rows.Count; r++)
                    foreach (var c in f.Columns ?? new())
                    {
                        var m = CheckValue(c, rows[r].GetValueOrDefault(c.Key), src, today);
                        if (m is not null) return $"Row {r + 1}, {c.Label}: {char.ToLowerInvariant(m[0])}{m[1..]}";
                    }
                return null;
            }
            default: return null;
        }
    }

    /// <summary>A value as text, for the records list summary and search.</summary>
    public static string Display(FieldDef f, object? v, Sources src)
    {
        if (IsEmpty(v) && f.Type != "yesno") return "";
        string Opt(string code) => OptionsOf(f, src).FirstOrDefault(o => o.Code == code)?.Name ?? code;
        return f.Type switch
        {
            "select" or "radio" => Opt((string)v!),
            "multi" => string.Join(", ", ((List<string>)v!).Select(Opt)),
            "yesno" => v is true ? "Yes" : "No",
            "date" => DateOnly.TryParseExact((string)v!, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) : (string)v!,
            "datetime" => ((string)v!).Replace('T', ' '),
            "number" or "calc" => Convert.ToString(v, CultureInfo.InvariantCulture) + (f.Unit is null ? "" : " " + f.Unit),
            "search" => v switch
            {
                Dictionary<string, object?> one => Convert.ToString(one.GetValueOrDefault("name"), CultureInfo.InvariantCulture) ?? "",
                List<Dictionary<string, object?>> many => string.Join(", ", many.Select(x => Convert.ToString(x.GetValueOrDefault("name"), CultureInfo.InvariantCulture))),
                _ => ""
            },
            "patient" => v is Dictionary<string, object?> p ? $"{p.GetValueOrDefault("name")} ({p.GetValueOrDefault("uhid")})" : "",
            "doctor" or "department" or "employee" => v is Dictionary<string, object?> o ? Convert.ToString(o.GetValueOrDefault("name"), CultureInfo.InvariantCulture) ?? "" : "",
            "grid" => ((System.Collections.ICollection)v!).Count + " row(s)",
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
        };
    }
}

using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Emr;

/// <summary>An allergen class (sulfa drugs, penicillins, latex, egg ...) with the medicines that belong to it.</summary>
public sealed class AllergenDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "DRUG";          // DRUG, FOOD, OTHER
    public int SortOrder { get; set; }
    public List<string> Synonyms { get; set; } = new();  // words in the free-text allergy note that mean this class
    public List<AllergenRuleDto> Rules { get; set; } = new();
}

/// <summary>Pattern: part of a medicine's name or generic (lower case). ALLERGY = must not be given; CROSS = caution.</summary>
public sealed class AllergenRuleDto
{
    public string Pattern { get; set; } = "";
    public string Level { get; set; } = "ALLERGY";
    public string? Note { get; set; }
}

/// <summary>A medicine to consider instead of one stopped by an allergy. ForPattern "" = any medicine of the class.</summary>
public sealed class SubstituteDto
{
    public string AllergenCode { get; set; } = "";
    public string ForPattern { get; set; } = "";
    public string Generic { get; set; } = "";
    public string? Note { get; set; }
    public int SortOrder { get; set; }
}

public sealed record AllergyHit(string Code, string Name, string Level, string Pattern, string? Note);

/// <summary>
/// Drug allergy check, shared by the prescription save (server) and mirrored in the browser (emr.js).
///   classes of the patient = the classes ticked + the classes named in the free-text note
///   a medicine hits a class when its name or generic contains one of the class's patterns
/// </summary>
public static class Allergy
{
    internal sealed class AllergenRow
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public int SortOrder { get; set; }
        public string? Synonyms { get; set; }
    }
    internal sealed class RuleRow
    {
        public string AllergenCode { get; set; } = "";
        public string Pattern { get; set; } = "";
        public string Level { get; set; } = "";
        public string? Note { get; set; }
    }

    public static async Task<List<AllergenDto>> LoadAsync(SqlConnection c, IDbTransaction? tx = null)
    {
        using var multi = await c.QueryMultipleAsync(@"
            SELECT Code, Name, Kind, SortOrder, Synonyms FROM emr.Allergen WHERE IsActive = 1 ORDER BY SortOrder, Name;
            SELECT AllergenCode, LOWER(Pattern) AS Pattern, Level, Note FROM emr.AllergenRule;", transaction: tx);
        var al = (await multi.ReadAsync<AllergenRow>()).ToList();
        var rules = (await multi.ReadAsync<RuleRow>()).ToLookup(r => r.AllergenCode, StringComparer.OrdinalIgnoreCase);
        return al.Select(a => new AllergenDto
        {
            Code = a.Code, Name = a.Name, Kind = a.Kind, SortOrder = a.SortOrder,
            Synonyms = (a.Synonyms ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToLowerInvariant()).ToList(),
            Rules = rules[a.Code].Select(r => new AllergenRuleDto { Pattern = r.Pattern, Level = r.Level, Note = r.Note }).ToList()
        }).ToList();
    }

    public static async Task<List<SubstituteDto>> SubstitutesAsync(SqlConnection c) =>
        (await c.QueryAsync<SubstituteDto>(@"SELECT AllergenCode, LOWER(ForPattern) AS ForPattern, Generic, Note, SortOrder
            FROM emr.DrugSubstitute WHERE IsActive = 1 ORDER BY AllergenCode, ForPattern, SortOrder, Generic")).ToList();

    public static List<string> Codes(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.ToUpperInvariant()).Distinct().ToList();

    /// <summary>Classes named in the free-text note: a synonym as a whole word ("sulphur", not "sulphate"), or a medicine of the class ("amoxicillin").</summary>
    public static IEnumerable<string> FromNote(string? note, IEnumerable<AllergenDto> all)
    {
        var t = (note ?? "").ToLowerInvariant();
        if (t.Length == 0 || Regex.IsMatch(t, @"^\s*nkda\s*$")) yield break;
        foreach (var a in all)
        {
            var hit = a.Synonyms.Any(s => Regex.IsMatch(t, @"(?<![\p{L}])" + Regex.Escape(s) + @"(?![\p{L}])"))
                      || a.Rules.Any(r => r.Level == "ALLERGY" && r.Pattern.Length >= 5 && t.Contains(r.Pattern));
            if (hit) yield return a.Code;
        }
    }

    /// <summary>The patient's classes that this medicine belongs to (ALLERGY first).</summary>
    public static List<AllergyHit> Check(string? drugName, string? generic, IEnumerable<string> patientCodes, IEnumerable<AllergenDto> all)
    {
        var text = ((drugName ?? "") + " " + (generic ?? "")).ToLowerInvariant();
        var codes = patientCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hits = new List<AllergyHit>();
        foreach (var a in all.Where(a => codes.Contains(a.Code)))
        {
            var r = a.Rules.Where(x => text.Contains(x.Pattern)).OrderBy(x => x.Level == "ALLERGY" ? 0 : 1).FirstOrDefault();
            if (r is not null) hits.Add(new AllergyHit(a.Code, a.Name, r.Level, r.Pattern, r.Note));
        }
        return hits.OrderBy(h => h.Level == "ALLERGY" ? 0 : 1).ToList();
    }
}

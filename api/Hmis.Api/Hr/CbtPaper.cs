using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hmis.Api.Hr;

/// <summary>
/// The CBT paper (change 084), ported from the JMCHRC recruitment portal (lib/cbt/score.ts): blueprint sections, the
/// paper served to one candidate (least-shown questions first), what the browser may see (never the answers), scoring with
/// negative marking and unscored sections, and the psychometric scale / facet / domain / trait-pattern scores.
/// Pure: no database; CbtService reads and writes.
/// </summary>
public static partial class CbtPaper
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public sealed class Section
    {
        public string Category { get; set; } = "";
        public string Source { get; set; } = "exam";        // exam | common
        public int Count { get; set; }
        public bool All { get; set; }
        public bool Subject { get; set; }                   // subject-specific: the set matching the candidate's department
        public List<string> Subjects { get; set; } = new();
        public bool Scored { get; set; } = true;
        public int Part { get; set; } = 1;                  // 2 = the questionnaire after Part 1 (cannot go back)
        public int Order { get; set; }
    }
    public sealed class Q
    {
        public int Id { get; set; }
        public bool Common { get; set; }
        public string Type { get; set; } = "MCQ";
        public string Category { get; set; } = "";
        public string Difficulty { get; set; } = "";
        public string Text { get; set; } = "";
        public string? A { get; set; }
        public string? B { get; set; }
        public string? C { get; set; }
        public string? D { get; set; }
        public string? Correct { get; set; }
        public decimal Marks { get; set; } = 1;
        public string? ImageUrl { get; set; }
        public string? ScaleId { get; set; }
        public string? Facet { get; set; }
        public string? Domain { get; set; }
        public int Shown { get; set; }
        public string? Opt(char k) => k switch { 'A' => A, 'B' => B, 'C' => C, 'D' => D, _ => null };
    }
    public sealed class ExamDef
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int QuestionCount { get; set; }
        public bool RandomizeQuestions { get; set; }
        public bool RandomizeOptions { get; set; }
        public bool NegativeMarking { get; set; }
        public decimal NegativeFactor { get; set; } = 1;
        public List<Section> Blueprint { get; set; } = new();
        public List<Q> Questions { get; set; } = new();     // the exam's active questions
        public List<Q> CommonPool { get; set; } = new();    // the common pool's active questions
    }
    public sealed record Served(int Id, string O);

    // ------------------------------------------------------------------ scales (psychometric items)
    public static readonly Dictionary<string, (string Name, (int V, string Label)[] Points)> Scales = new()
    {
        ["RES5"] = ("Resilience", new[] { (1, "Never"), (2, "Rarely"), (3, "Sometimes"), (4, "Often"), (5, "Always") }),
        ["PID4"] = ("Personality (PID-5, adapted)", new[] { (0, "Very False / Often False"), (1, "Sometimes / Somewhat False"), (2, "Sometimes / Somewhat True"), (3, "Very True / Often True") }),
    };
    public static bool ScaleValid(string? id, string? v) => id is not null && Scales.TryGetValue(id, out var s) && s.Points.Any(p => p.V.ToString() == v);

    public static string Norm(string? s) => Regex.Replace((s ?? "").Trim().ToLowerInvariant(), @"\s+", " ");

    // ------------------------------------------------------------------ blueprint
    public static List<Section> NormBlueprint(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        List<Section>? raw;
        try { raw = JsonSerializer.Deserialize<List<Section>>(json, Json); } catch (JsonException) { return new(); }
        return NormBlueprint(raw ?? new());
    }
    public static List<Section> NormBlueprint(List<Section> raw)
    {
        var list = raw.Select((b, i) =>
        {
            var subj = b.Subject;
            var subjects = subj ? b.Subjects.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList() : new List<string>();
            return (i, s: new Section
            {
                Category = subj ? (string.IsNullOrWhiteSpace(b.Category) ? "Subject specific" : b.Category.Trim()) : (b.Category ?? "").Trim(),
                Source = !subj && (b.Source ?? "").Trim().ToLowerInvariant() == "common" ? "common" : "exam",
                Count = Math.Max(0, b.Count), All = b.All, Subject = subj, Subjects = subjects, Scored = b.Scored,
                Part = !subj && b.Part == 2 ? 2 : 1, Order = b.Order > 0 ? b.Order : 0
            });
        })
        .Where(x => x.s.Category.Length > 0 && (x.s.Count > 0 || x.s.All) && (!x.s.Subject || x.s.Subjects.Count > 0))
        .OrderBy(x => x.s.Part).ThenBy(x => x.s.Order == 0 ? 1_000_000 : x.s.Order).ThenBy(x => x.i)
        .Select(x => x.s).ToList();
        for (var k = 0; k < list.Count; k++) if (list[k].Order == 0) list[k].Order = k + 1;
        return list;
    }

    /// <summary>Checks a blueprint against the questions available; returns the cleaned sections and the paper size.</summary>
    public static (List<Section> Sections, int Total, string Message) CheckBlueprint(List<Section> rows, Dictionary<string, int> have)
    {
        var bp = NormBlueprint(rows);
        var subjects = bp.Where(b => b.Subject).ToList();
        if (subjects.Count > 1) throw new ArgumentException("Only one subject-specific section is allowed.");
        var seen = new HashSet<string>(); var inSubject = new HashSet<string>();
        foreach (var c in subjects.SelectMany(b => b.Subjects))
        {
            if (!have.ContainsKey("exam|" + Norm(c))) throw new ArgumentException($"There are no active questions in the subject category \"{c}\" of this exam.");
            inSubject.Add("exam|" + Norm(c));
        }
        foreach (var b in bp.Where(b => !b.Subject))
        {
            var k = b.Source + "|" + Norm(b.Category);
            var where = b.Source == "common" ? "the common pool" : "this exam";
            if (!seen.Add(k)) throw new ArgumentException($"The category \"{b.Category}\" ({where}) is listed twice.");
            if (inSubject.Contains(k)) throw new ArgumentException($"The category \"{b.Category}\" is used both as a section and in the subject-specific set.");
            if (!have.TryGetValue(k, out var n)) throw new ArgumentException($"There are no active questions in the category \"{b.Category}\" in {where}.");
            if (!b.All && b.Count > n) throw new ArgumentException($"The category \"{b.Category}\" in {where} has only {n} active questions but {b.Count} are asked for.");
            if (b.All) b.Count = n;
        }
        var subjMax = 0;
        if (subjects.FirstOrDefault() is { } sj)
        {
            subjMax = sj.Subjects.Max(c => have.GetValueOrDefault("exam|" + Norm(c)));
            if (sj.Count > 0) subjMax = Math.Min(subjMax, sj.Count);
        }
        var total = bp.Sum(b => b.Subject ? subjMax : b.Count);
        var common = bp.Where(b => b.Source == "common").Sum(b => b.Count);
        return (bp, total, bp.Count > 0 ? $"Blueprint saved: {total} questions for each candidate ({common} from the common pool, {total - common} from this exam)."
                                         : "Blueprint cleared: the exam uses the question count setting.");
    }

    // ------------------------------------------------------------------ subject-specific sets
    private static List<string> Words(string? v) =>
        Regex.Replace(Norm(v), "[^a-z0-9 ]+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("and" or "the" or "of")).Select(w => w.Length > 3 && w.EndsWith('s') ? w[..^1] : w).ToList();

    /// <summary>A category label may list aliases ("Nursing | Nursing Staff"): it matches when all words of one side occur in the other.</summary>
    public static bool SubjectMatch(string? label, IEnumerable<string> keys)
    {
        var aliases = (label ?? "").Split('|', ';', ',').Select(Words).Where(a => a.Count > 0).ToList();
        bool Sub(List<string> x, List<string> y) => x.All(y.Contains);
        return aliases.Any(aw => keys.Any(k => { var kw = Words(k); return kw.Count > 0 && (Sub(aw, kw) || Sub(kw, aw)); }));
    }
    public static List<Q> SubjectPool(ExamDef d, Section s, List<string> keys)
    {
        var cats = s.Subjects.Select(Norm).ToHashSet();
        return d.Questions.Where(q => cats.Contains(Norm(q.Category)) && SubjectMatch(q.Category, keys)).ToList();
    }

    // ------------------------------------------------------------------ the paper
    private static void Shuffle<T>(IList<T> a, Random r) { for (var i = a.Count - 1; i > 0; i--) { var j = r.Next(i + 1); (a[i], a[j]) = (a[j], a[i]); } }

    /// <summary>Fixes the paper for ONE attempt. Blueprint papers take each section's quota from its pool, least-shown first
    /// (random among equals), shuffled inside the section. Returns the served list (the caller adds 1 to ShownCount of each).</summary>
    public static List<Served> Build(ExamDef d, List<string> keys, Random? rnd = null)
    {
        var r = rnd ?? Random.Shared;
        var ids = new List<int>();
        if (d.Blueprint.Count > 0)
        {
            foreach (var b in d.Blueprint)
            {
                List<Q> pool;
                if (b.Subject)
                {
                    pool = SubjectPool(d, b, keys);
                    if (pool.Count == 0) throw new InvalidOperationException("No subject-specific questions are available for your department" + (keys.Count > 0 ? $" ({keys[0]})" : "") + ". Please contact the invigilator.");
                }
                else pool = (b.Source == "common" ? d.CommonPool : d.Questions).Where(q => Norm(q.Category) == Norm(b.Category)).ToList();
                Shuffle(pool, r);
                var take = pool.OrderBy(q => q.Shown).Take(b.All || b.Count == 0 ? pool.Count : Math.Min(b.Count, pool.Count)).ToList();
                foreach (var q in take) q.Shown++;
                Shuffle(take, r);
                ids.AddRange(take.Select(q => q.Id));
            }
        }
        else
        {
            var idx = Enumerable.Range(0, d.Questions.Count).ToList();
            var n = d.QuestionCount; var subset = n > 0 && n < idx.Count;
            if (subset || d.RandomizeQuestions) Shuffle(idx, r);
            if (subset) { idx = idx.Take(n).ToList(); if (!d.RandomizeQuestions) idx.Sort(); }
            ids = idx.Select(i => d.Questions[i].Id).ToList();
        }
        return ids.Select(id =>
        {
            var letters = new List<char> { 'A', 'B', 'C', 'D' };
            if (d.RandomizeOptions) Shuffle(letters, r);
            return new Served(id, new string(letters.ToArray()));
        }).ToList();
    }

    public static Dictionary<int, Q> ById(ExamDef d)
    {
        var m = new Dictionary<int, Q>();
        foreach (var q in d.Questions) m[q.Id] = q;
        foreach (var q in d.CommonPool) m.TryAdd(q.Id, q);
        return m;
    }
    private static HashSet<string> Part2Cats(ExamDef d) => d.Blueprint.Where(b => b.Part == 2 && !b.Subject).Select(b => Norm(b.Category)).ToHashSet();
    public static bool HasPart2(ExamDef d) => Part2Cats(d).Count > 0;

    /// <summary>What the candidate's browser receives: never the correct answers.</summary>
    public static List<object> ForBrowser(ExamDef d, List<Served> served)
    {
        var by = ById(d); var p2 = Part2Cats(d);
        var outp = new List<object>();
        foreach (var s in served)
        {
            if (!by.TryGetValue(s.Id, out var q)) continue;
            var part = p2.Contains(Norm(q.Category)) ? 2 : 1;
            if (q.Type == "SCALE")
            {
                var pts = Scales.TryGetValue(q.ScaleId ?? "", out var sc) ? sc.Points : Array.Empty<(int, string)>();
                outp.Add(new { id = q.Id, part, category = q.Category, type = "scale", question = q.Text, imageUrl = q.ImageUrl, marks = 0,
                    options = pts.Select(p => new { key = p.Item1.ToString(), text = $"{p.Item1} - {p.Item2}" }) });
                continue;
            }
            var keys = (string.IsNullOrEmpty(s.O) ? "ABCD" : s.O).Where(k => !string.IsNullOrEmpty(q.Opt(k)));
            outp.Add(new { id = q.Id, part, category = q.Category, type = "mcq", difficulty = q.Difficulty, question = q.Text, imageUrl = q.ImageUrl, marks = q.Marks,
                options = keys.Select(k => new { key = k.ToString(), text = q.Opt(k) }) });
        }
        return outp;
    }

    // ------------------------------------------------------------------ scoring
    public sealed record Row(int QuestionId, string Selected, string? Right, bool? Ok, decimal Awarded);
    public sealed class Result
    {
        public int Attempted { get; set; }
        public int Correct { get; set; }
        public int Wrong { get; set; }
        public decimal Score { get; set; }
        public decimal MaxScore { get; set; }
        public decimal Percentage { get; set; }
        public List<Row> Rows { get; set; } = new();
        public Psych? Psych { get; set; }
    }
    private static readonly string[] Letters = { "A", "B", "C", "D" };

    public static Result Score(ExamDef d, List<Served> served, Dictionary<string, string> answers)
    {
        var by = ById(d);
        var unscored = new HashSet<string>();
        foreach (var b in d.Blueprint.Where(b => !b.Scored))
            foreach (var c in b.Subject ? b.Subjects : new List<string> { b.Category }) unscored.Add(b.Source + "|" + Norm(c));
        var res = new Result();
        decimal total = 0, max = 0;
        foreach (var s in served)
        {
            if (!by.TryGetValue(s.Id, out var q)) continue;
            var sel = (answers.GetValueOrDefault(q.Id.ToString()) ?? "").Trim().ToUpperInvariant();
            if (q.Type == "SCALE")
            {
                if (ScaleValid(q.ScaleId, sel)) res.Rows.Add(new Row(q.Id, sel, null, null, 0));
                continue;
            }
            if (unscored.Contains((q.Common ? "common" : "exam") + "|" + Norm(q.Category)))
            {
                if (Letters.Contains(sel)) res.Rows.Add(new Row(q.Id, sel, null, null, 0));
                continue;
            }
            var mk = q.Marks > 0 ? q.Marks : 1;
            max += mk;
            if (!Letters.Contains(sel)) continue;
            res.Attempted++;
            var ok = sel == q.Correct;
            decimal aw;
            if (ok) { res.Correct++; aw = mk; }
            else { res.Wrong++; aw = d.NegativeMarking ? -d.NegativeFactor * mk : 0; }
            total += aw;
            res.Rows.Add(new Row(q.Id, sel, q.Correct, ok, aw));
        }
        res.Score = total; res.MaxScore = max;
        res.Percentage = max > 0 ? Math.Round(Math.Max(0, total / max * 100), 2) : 0;
        res.Psych = PsychScores(d, served, answers);
        return res;
    }

    // ------------------------------------------------------------------ psychometric scores (descriptive screening aid, never a diagnosis)
    public static readonly Dictionary<string, (string[] Facets, bool Approx)> TraitPatterns = new()
    {
        ["Antisocial"] = (new[] { "Manipulativeness", "Deceitfulness", "Callousness", "Hostility", "Risk Taking", "Impulsivity", "Irresponsibility" }, false),
        ["Avoidant"] = (new[] { "Anxiousness", "Withdrawal", "Anhedonia", "Intimacy Avoidance" }, false),
        ["Borderline"] = (new[] { "Emotional Lability", "Anxiousness", "Separation Insecurity", "Depressivity", "Impulsivity", "Risk Taking", "Hostility" }, false),
        ["Dependent"] = (new[] { "Submissiveness", "Separation Insecurity", "Anxiousness" }, true),
        ["Histrionic"] = (new[] { "Attention Seeking", "Emotional Lability", "Manipulativeness" }, true),
        ["Narcissistic"] = (new[] { "Grandiosity", "Attention Seeking" }, false),
        ["Obsessive-Compulsive"] = (new[] { "Rigid Perfectionism", "Perseveration", "Intimacy Avoidance", "Restricted Affectivity" }, false),
        ["Paranoid"] = (new[] { "Suspiciousness", "Hostility" }, true),
        ["Schizoid"] = (new[] { "Withdrawal", "Intimacy Avoidance", "Restricted Affectivity", "Anhedonia" }, true),
        ["Schizotypal"] = (new[] { "Perceptual Dysregulation", "Unusual Beliefs & Experiences", "Eccentricity", "Restricted Affectivity", "Withdrawal", "Suspiciousness" }, false),
    };
    public sealed class Agg { public decimal Score { get; set; } public int Answered { get; set; } public int Of { get; set; } public decimal Max { get; set; } public string? Name { get; set; } public bool? Approx { get; set; } }
    public sealed class Psych
    {
        public Dictionary<string, Agg> Scales { get; set; } = new();
        public Dictionary<string, Agg> Facets { get; set; } = new();
        public Dictionary<string, Agg> Domains { get; set; } = new();
        public Dictionary<string, Agg> Patterns { get; set; } = new();
    }

    public static Psych? PsychScores(ExamDef d, List<Served> served, Dictionary<string, string> answers)
    {
        var by = ById(d); var p = new Psych(); var any = false;
        static void Bump(Agg a, int top, bool has, int val) { a.Of++; a.Max += top; if (has) { a.Answered++; a.Score += val; } }
        foreach (var s in served)
        {
            if (!by.TryGetValue(s.Id, out var q) || q.Type != "SCALE" || q.ScaleId is null || !Scales.TryGetValue(q.ScaleId, out var sc)) continue;
            any = true;
            var raw = answers.GetValueOrDefault(q.Id.ToString());
            var has = ScaleValid(q.ScaleId, raw);
            var val = has ? int.Parse(raw!) : 0;
            var top = sc.Points[^1].V;
            if (!p.Scales.TryGetValue(q.ScaleId, out var sa)) p.Scales[q.ScaleId] = sa = new Agg { Name = sc.Name };
            Bump(sa, top, has, val);
            if (!string.IsNullOrWhiteSpace(q.Facet)) { if (!p.Facets.TryGetValue(q.Facet, out var f)) p.Facets[q.Facet] = f = new Agg(); Bump(f, top, has, val); }
            if (!string.IsNullOrWhiteSpace(q.Domain) && !Regex.IsMatch(q.Domain, "not domain", RegexOptions.IgnoreCase))
            { if (!p.Domains.TryGetValue(q.Domain, out var dm)) p.Domains[q.Domain] = dm = new Agg(); Bump(dm, top, has, val); }
        }
        if (!any) return null;
        foreach (var (name, t) in TraitPatterns)
        {
            var a = new Agg { Approx = t.Approx };
            foreach (var fn in t.Facets) if (p.Facets.TryGetValue(fn, out var f)) { a.Score += f.Score; a.Answered += f.Answered; a.Of += f.Of; a.Max += f.Max; }
            if (a.Of > 0) p.Patterns[name] = a;
        }
        return p;
    }

    public const int PsyFavourable = 65, PsyAttention = 45, PsyHigh = 67;
    public sealed record Pct(string Name, decimal? Value, bool Approx = false);
    public sealed class Profile
    {
        public List<object> Scales { get; set; } = new();
        public List<Pct> Domains { get; set; } = new();
        public List<Pct> Facets { get; set; } = new();
        public List<Pct> Patterns { get; set; } = new();
        public decimal? Resilience { get; set; }
        public decimal? Concern { get; set; }
        public decimal? Index { get; set; }
        public string? Band { get; set; }
        public List<string> Elevated { get; set; } = new();
        public bool Flagged { get; set; }
    }
    /// <summary>The profile of one attempt: % of maximum per domain / pattern / facet, resilience 0–100, personality concern %,
    /// the overall index and band (Favourable ≥ 65, Average ≥ 45, else Needs attention).</summary>
    public static Profile? ProfileOf(string? psychJson)
    {
        if (string.IsNullOrWhiteSpace(psychJson)) return null;
        var ps = JsonSerializer.Deserialize<Psych>(psychJson, Json);
        if (ps is null) return null;
        static decimal? P(Agg a) => a.Max > 0 ? Math.Round(a.Score / a.Max * 100, 0) : null;
        var pr = new Profile
        {
            Facets = ps.Facets.Select(x => new Pct(x.Key, P(x.Value))).ToList(),
            Domains = ps.Domains.Select(x => new Pct(x.Key, P(x.Value))).ToList(),
            Patterns = ps.Patterns.Select(x => new Pct(x.Key, P(x.Value), x.Value.Approx == true)).ToList(),
            Scales = ps.Scales.Select(x => (object)new { id = x.Key, name = x.Value.Name ?? x.Key, avg = x.Value.Answered > 0 ? Math.Round(x.Value.Score / x.Value.Answered, 2) : (decimal?)null,
                max = x.Value.Of > 0 ? Math.Round(x.Value.Max / x.Value.Of, 0) : (decimal?)null, answered = x.Value.Answered, of = x.Value.Of }).ToList()
        };
        var parts = new List<decimal>();
        if (ps.Scales.TryGetValue("RES5", out var rs) && rs.Answered > 0) { pr.Resilience = Math.Round((rs.Score / rs.Answered - 1) / 4 * 100, 0); parts.Add(pr.Resilience.Value); }
        if (ps.Scales.TryGetValue("PID4", out var pd) && pd.Answered > 0 && pd.Of > 0) { pr.Concern = Math.Round(pd.Score / (pd.Max / pd.Of * pd.Answered) * 100, 0); parts.Add(100 - pr.Concern.Value); }
        if (parts.Count > 0)
        {
            pr.Index = Math.Round(parts.Average(), 0);
            pr.Band = pr.Index >= PsyFavourable ? "Favourable" : pr.Index >= PsyAttention ? "Average" : "Needs attention";
        }
        pr.Elevated = pr.Domains.Concat(pr.Patterns).Where(x => x.Value >= PsyHigh).OrderByDescending(x => x.Value).Select(x => x.Name).ToList();
        pr.Flagged = pr.Band == "Needs attention" || pr.Resilience < 40 || pr.Elevated.Count > 0;
        return pr;
    }
}

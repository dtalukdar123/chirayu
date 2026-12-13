using System.Text.Json;

namespace Hmis.Api.Framework;

// ---------------------------------------------------------------- report design (stored as JSON)

public sealed class ReportDef
{
    public string Source { get; set; } = "";
    public List<ReportColDef> Columns { get; set; } = new();
    public List<ReportFilterDef> Filters { get; set; } = new();
    public List<ReportParamDef> Params { get; set; } = new();
    public List<ReportSortDef> Sort { get; set; } = new();
    public string? DateKey { get; set; }
    public string? DefaultRange { get; set; }   // today, yesterday, last7, mtd, lastMonth, last3m, last6m, ytd, lastYear
    public bool? Totals { get; set; }
    public ReportAbout? About { get; set; }
    /// <summary>Group the rows (up to 3 levels), each group with a heading and a subtotal row.</summary>
    public List<ReportGroupDef> Groups { get; set; } = new();
    /// <summary>With groups: false shows only the group headings and subtotals.</summary>
    public bool? GroupDetail { get; set; }
    /// <summary>A cross-tab instead of a list: row headings, one column per value of a field, and a number in each cell.</summary>
    public ReportPivotDef? Pivot { get; set; }
    /// <summary>Clicking a row (or a pivot cell) opens this report with the row's values and the same dates.</summary>
    public ReportDrillDef? Drill { get; set; }
}

public sealed class ReportGroupDef
{
    public string Key { get; set; } = "";
    public string? Bucket { get; set; }        // date columns: day, month, year, fy, weekday, hour
    public string? Label { get; set; }
    public bool? Desc { get; set; }
}

public sealed class ReportPivotDef
{
    public List<ReportGroupDef> Rows { get; set; } = new();
    public ReportGroupDef Column { get; set; } = new();
    public List<ReportPivotValue> Values { get; set; } = new();
    public bool? Totals { get; set; }
    /// <summary>Order rows by their total, highest first (otherwise by the row headings).</summary>
    public bool? SortByTotal { get; set; }
}

public sealed class ReportPivotValue
{
    public string Key { get; set; } = "*";      // "*" = number of rows
    public string Agg { get; set; } = "count";
    public string? Label { get; set; }
}

public sealed class ReportDrillDef
{
    public string? Report { get; set; }         // code of the report to open, e.g. R0002
}

public sealed class ReportColDef
{
    public string Key { get; set; } = "";
    public string? Label { get; set; }
    public string? Agg { get; set; }            // sum, count, avg, min, max
    public string? Bucket { get; set; }         // date columns: day, month, year, fy, weekday, hour
    public string? Total { get; set; }          // subtotal and total row: null = automatic, none, sum, avg, count, min, max
}

public sealed class ReportFilterDef
{
    public string Key { get; set; } = "";
    public string Op { get; set; } = "eq";      // eq, ne, in, notIn, contains, startsWith, gt, ge, lt, le, between, empty, notEmpty
    public string? Value { get; set; }
    public List<string>? Values { get; set; }
}

public sealed class ReportParamDef
{
    public string Key { get; set; } = "";
    public string? Label { get; set; }
    public string Op { get; set; } = "in";      // in (pick one or many), contains (typed text), between (from–to: numbers and dates)
    public bool? Required { get; set; }
    /// <summary>"Pick from a list": a Studio data list (DL0001) whose names are offered; null = the column's own list or the values in the data.</summary>
    public string? List { get; set; }
}

public sealed class ReportSortDef
{
    public string Key { get; set; } = "";
    public bool? Desc { get; set; }
}

public sealed class ReportAbout
{
    public string? What { get; set; }
    public string? Verify { get; set; }
}

// ---------------------------------------------------------------- API shapes

/// <summary>Module: the menu module that lists it under Reports (modules.js id); empty = Report library only.</summary>
public sealed record ReportSave(string? Name, string? Description, string[]? Roles, bool? Active, ReportDef? Definition, string? Module = null);

/// <summary>Values for one run: the date range and the answers to the report's questions (one value or several).</summary>
public sealed record ReportRunInput(DateOnly? From, DateOnly? To, Dictionary<string, JsonElement>? Params, int? Limit);
public sealed record ReportPreviewInput(ReportDef? Definition, DateOnly? From, DateOnly? To, Dictionary<string, JsonElement>? Params);

public sealed class ReportListDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Source { get; set; } = "";
    public string? SourceName { get; set; }
    public string? Module { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    public bool Active { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class ReportDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Module { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    public bool Active { get; set; }
    public ReportDef Definition { get; set; } = new();
}

public sealed record SourceColDto(string Key, string Label, string Type, string? Pick, string[]? Options);
public sealed record SourceDto(string Key, string Name, string Description, string DateKey, IReadOnlyList<SourceColDto> Columns, bool UsesDates = false, bool IsQuery = false,
    IReadOnlyList<QueryParamDef>? QueryParams = null);   // a SQL query's own @parameters (dashboard tiles ask them as $name)

/// <summary>What the report screen needs before running: the questions, the date field and the column list.</summary>
public sealed record ReportRunInfo(string Code, string Name, string? Description, ReportAbout? About, string? DateKey, string? DefaultRange,
    IReadOnlyList<RunParamDto> Params, IReadOnlyList<SourceColDto> Columns, string? Drill = null);
public sealed record RunParamDto(string Key, string Label, string Op, bool Required, string Type, string? Pick, string[]? Options, string? List = null);

/// <param name="Role">group (a group heading), row (pivot row heading), value (pivot cell), total (pivot row total); null = ordinary column.</param>
/// <param name="Band">Pivot: the value of the pivot field this column is for (shown as a heading above the value name).</param>
public sealed record ResultCol(string Key, string Label, string Type, string? Agg, string? Total = null, string? Role = null, string? Bucket = null, object? Band = null);

/// <param name="Kind">table or pivot.</param>
/// <param name="Groups">How many leading columns are group headings.</param>
/// <param name="PivotCol">Pivot: the field the columns are made from (key, label, type, bucket).</param>
public sealed record ReportResult(IReadOnlyList<ResultCol> Columns, IReadOnlyList<object?[]> Rows, object?[]? Totals, bool Truncated, int Count, long Ms,
    string Kind = "table", int Groups = 0, bool GroupDetail = true, string? Drill = null, ResultCol? PivotCol = null, bool UsesDates = false);

// ---------------------------------------------------------------- SQL queries (change 031)

/// <summary>A @parameter of a SQL query: asked when a report built on it runs.</summary>
public sealed class QueryParamDef
{
    public string Name { get; set; } = "";      // without @
    public string? Label { get; set; }
    public string Type { get; set; } = "text";  // text, number, date
    public string? Pick { get; set; }           // doctor, department, payer, lookup:TYPE
    public bool? Required { get; set; }
}

public sealed class QueryColDef
{
    public string Key { get; set; } = "";
    public string? Label { get; set; }
    public string? Type { get; set; }           // text, number, money, date, datetime (null = from SQL Server)
    public string? Pick { get; set; }
}

public sealed record QuerySave(string? Name, string? Description, string? Sql, List<QueryParamDef>? Params, List<QueryColDef>? Columns, bool? Active);
public sealed record QueryTest(string? Sql, List<QueryParamDef>? Params, List<QueryColDef>? Columns, Dictionary<string, JsonElement>? Values, DateOnly? From, DateOnly? To);
public sealed record QueryTestResult(IReadOnlyList<QueryParamDef> Params, IReadOnlyList<QueryColDef> Columns, bool UsesDates, ReportResult Result);

public sealed class QueryDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Sql { get; set; } = "";
    public List<QueryParamDef> Params { get; set; } = new();
    public List<QueryColDef> Columns { get; set; } = new();
    public bool UsesDates { get; set; }
    public bool Active { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Reports { get; set; }
}

public sealed record ValuesInput(string? Source, string? Key, string? Q, DateOnly? From, DateOnly? To);

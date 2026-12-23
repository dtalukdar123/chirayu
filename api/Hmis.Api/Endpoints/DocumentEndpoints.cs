using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;

namespace Hmis.Api.Endpoints;

/// <summary>A patient document as listed on screen (no file content).</summary>
public sealed class DocumentInfo
{
    public long Id { get; set; }
    public string DocType { get; set; } = "";
    public string DocumentName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int SizeBytes { get; set; }
    /// <summary>The date on the report (change 017), if given.</summary>
    public DateOnly? ReportDate { get; set; }
    public DateTime UploadedAt { get; set; }
    public string UploadedBy { get; set; } = "";
}

public sealed class DocumentOwner
{
    public string Uhid { get; set; } = "";
    public string DocTypeCode { get; set; } = "";
    public string DocumentName { get; set; } = "";
    public string FileName { get; set; } = "";
}

public sealed class DocumentFile
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Content { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Patient documents: scanned ID proof, insurance letter, BPL card and so on.
///   GET    /api/patients/documents?uhid=        list
///   POST   /api/patients/documents?uhid=        upload (multipart form: file, docType, documentName)
///   GET    /api/patients/documents/file?id=     view the file
///   DELETE /api/patients/documents?id=          remove (kept in the audit history)
/// The UHID travels in the query string because it contains a colon.
/// </summary>
public static class DocumentEndpoints
{
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>Identifies the file by its first bytes, so a renamed .exe is not accepted as a .pdf.</summary>
    private static string? Sniff(byte[] b)
    {
        if (b.Length >= 4 && b[0] == 0x25 && b[1] == 0x50 && b[2] == 0x44 && b[3] == 0x46) return "application/pdf";        // %PDF
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
        return null;
    }

    public static void MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/patients/documents");

        g.MapGet("", async (string uhid, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var pid = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @uhid", new { uhid });
            if (pid is null) return Results.Problem(title: $"No patient with UHID {uhid}", statusCode: 404);
            var rows = await c.QueryAsync<DocumentInfo>(@"
                SELECT DocumentId AS Id, DocTypeCode AS DocType, DocumentName, FileName, ContentType, SizeBytes, ReportDate, UploadedAt, UploadedBy
                  FROM pat.PatientDocument WHERE PatientId = @pid AND IsDeleted = 0 ORDER BY UploadedAt, DocumentId", new { pid });
            return Results.Ok(rows);
        }).RequireAuthorization(Permissions.PatientsRead);

        g.MapPost("", async (string uhid, HttpRequest req, Db db, HttpContext http) =>
        {
            if (!req.HasFormContentType) return Results.Problem(title: "Send the file as a form upload", statusCode: 400);
            var form = await req.ReadFormAsync();
            var file = form.Files.GetFile("file");
            var docType = form["docType"].ToString().Trim();
            var docName = form["documentName"].ToString().Trim();
            DateOnly? reportDate = DateOnly.TryParse(form["reportDate"].ToString(), out var rd) ? rd : null;

            var errors = new Dictionary<string, string[]>();
            if (file is null || file.Length == 0) errors["file"] = new[] { "Attach a file" };
            else if (file.Length > MaxBytes) errors["file"] = new[] { "The file is larger than 10 MB" };
            if (docType.Length == 0) errors["docType"] = new[] { "Choose the document type" };
            if (docName.Length > 150) errors["documentName"] = new[] { "Up to 150 characters" };
            if (reportDate is { } rdt && (rdt > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)) || rdt.Year < 1950)) errors["reportDate"] = new[] { "Check the report date" };
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            byte[] bytes;
            await using (var s = file!.OpenReadStream())
            using (var ms = new MemoryStream((int)file.Length))
            {
                await s.CopyToAsync(ms);
                bytes = ms.ToArray();
            }
            var contentType = Sniff(bytes);
            if (contentType is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = new[] { "Only PDF, JPG and PNG files can be attached" } });

            await using var c = await db.OpenAsync();
            var pid = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @uhid", new { uhid });
            if (pid is null) return Results.Problem(title: $"No patient with UHID {uhid}", statusCode: 404);
            var typeName = await c.ExecuteScalarAsync<string?>(
                "SELECT Name FROM core.LookupValue WHERE TypeCode = 'DOC_TYPE' AND Code = @docType AND IsActive = 1", new { docType });
            if (typeName is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["docType"] = new[] { "This document type is not in the list any more; pick another" } });
            if (docName.Length == 0) docName = typeName;

            var fileName = Path.GetFileName(file.FileName);
            if (fileName.Length > 255) fileName = fileName[^255..];
            var by = http.User.Username();

            var info = await c.QuerySingleAsync<DocumentInfo>(@"
                INSERT pat.PatientDocument (PatientId, DocTypeCode, DocumentName, FileName, ContentType, SizeBytes, Content, Sha256, ReportDate, UploadedBy)
                OUTPUT INSERTED.DocumentId AS Id, INSERTED.DocTypeCode AS DocType, INSERTED.DocumentName, INSERTED.FileName,
                       INSERTED.ContentType, INSERTED.SizeBytes, INSERTED.ReportDate, INSERTED.UploadedAt, INSERTED.UploadedBy
                VALUES (@pid, @docType, @docName, @fileName, @contentType, @size, @bytes, @sha, @reportDate, @by)",
                new { pid, docType, docName, fileName, contentType, size = bytes.Length, bytes, sha = SHA256.HashData(bytes), reportDate, by });

            await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy)
                VALUES ('PatientDocument', @uhid, 'C', @json, @by)",
                new { uhid, by, json = JsonSerializer.Serialize(new { info.Id, docType, documentName = docName, fileName, sizeBytes = bytes.Length }) });

            return Results.Created($"/api/patients/documents/file?id={info.Id}", info);
        })
        .RequireAuthorization(Permissions.DocumentsUpload)   // front desk, and doctors during the consultation
        .DisableAntiforgery();   // the API uses bearer tokens, not cookies, so cross-site form posts cannot act as the user

        // removed=1 (change 086): a removed document, for the history on the Patient documents screen
        g.MapGet("/file", async (long id, string? removed, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var f = await c.QuerySingleOrDefaultAsync<DocumentFile>(
                "SELECT FileName, ContentType, Content FROM pat.PatientDocument WHERE DocumentId = @id AND (IsDeleted = 0 OR @removed = 1)", new { id, removed = removed is "1" ? 1 : 0 });
            return f is null
                ? Results.Problem(title: "Document not found", statusCode: 404)
                : Results.File(f.Content, f.ContentType);   // shown in the browser, not downloaded
        }).RequireAuthorization(Permissions.PatientsRead);

        g.MapDelete("", async (long id, string? reason, Db db, HttpContext http) =>
        {
            var by = http.User.Username();
            await using var c = await db.OpenAsync();
            var d = await c.QuerySingleOrDefaultAsync<DocumentOwner>(@"
                SELECT p.Uhid, d.DocTypeCode, d.DocumentName, d.FileName
                  FROM pat.PatientDocument d JOIN pat.Patient p ON p.PatientId = d.PatientId
                 WHERE d.DocumentId = @id AND d.IsDeleted = 0", new { id });
            if (d is null) return Results.Problem(title: "Document not found", statusCode: 404);
            await c.ExecuteAsync(@"
                UPDATE pat.PatientDocument SET IsDeleted = 1, DeletedAt = SYSUTCDATETIME(), DeletedBy = @by, DeleteReason = @reason WHERE DocumentId = @id;
                INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, ChangedBy) VALUES ('PatientDocument', @uhid, 'D', @json, @by);",
                new { id, by, uhid = d.Uhid, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(300, reason.Trim().Length)], json = JsonSerializer.Serialize(new { id, docType = d.DocTypeCode, documentName = d.DocumentName, fileName = d.FileName, reason }) });
            return Results.NoContent();
        }).RequireAuthorization(Permissions.PatientEdit);
    }
}

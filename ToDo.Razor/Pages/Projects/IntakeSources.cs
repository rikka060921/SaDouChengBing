using System.IO.Compression;
using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Projects;

public sealed record IntakeSource(string Key, string Kind, string Label, IntakeSeed? Seed = null,
    int? DocumentId = null, string? Body = null, int? MeetingId = null);

/// <summary>Load only project-scoped choices. No remote Git pull and no raw transcripts or Git diffs.</summary>
internal sealed class IntakeSources(ApplicationDbContext db, ProjectDocumentService files)
{
    public List<IntakeSource> Choices { get; } = [];
    public List<string> Warnings { get; } = [];
    internal const string Work = "现有任务";
    internal const string Meeting = "已确认会议";
    internal const string Git = "Git 开发记录";
    internal const string History = "历史档案";
    internal const string Material = "项目资料";
    private static readonly string[] Formats = [".txt", ".md", ".markdown", ".csv", ".docx", ".xlsx", ".pdf"];

    public async Task LoadAsync(IntakeScope scope, int actor, CancellationToken ct)
    {
        var project = scope.ProjectId;
        foreach (var t in scope.Tasks.Where(t => t.Editable).OrderBy(t => t.Due.HasValue).ThenBy(t => t.Due))
            Choices.Add(new($"t:{t.Id}", Work, $"#{t.Id} {t.Title} · {scope.Owner(t.OwnerId)} · {t.Due?.ToString("yyyy-MM-dd") ?? "未排期"}",
                new($"任务 #{t.Id}", t.Title, TaskId: t.Id)));

        var items = await db.MeetingActionItems.AsNoTracking().Where(a => a.MeetingMinutes != null
            && !a.MeetingMinutes.IsDeleted && !a.MeetingMinutes.IsDraft
            && (a.ProjectId ?? a.MeetingMinutes.ProjectId) == project
            && (a.MeetingMinutes.ProjectId == project || a.MeetingMinutes.MeetingProjects.Any(m => m.ProjectId == project)))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.MeetingMinutesId, a.IsConfirmed, a.Title,
                a.AssigneeId, a.AssigneeText, a.Deadline, a.MatchedTaskId, a.Priority, a.GroupName }).ToListAsync(ct);
        foreach (var a in items.Where(a => a.IsConfirmed && a.MatchedTaskId != null))
        {
            var owner = a.AssigneeId.HasValue
                ? scope.People.Find(p => p.Id == a.AssigneeId)?.Account ?? "" : a.AssigneeText ?? "";
            Choices.Add(new($"m:{a.Id}:{a.MatchedTaskId}", Meeting, $"会议 #{a.MeetingMinutesId} · {a.Title} → #{a.MatchedTaskId}",
                new($"会议 #{a.MeetingMinutesId} 行动项 #{a.Id}", a.Title, owner, a.Deadline?.ToString("yyyy-MM-dd") ?? "",
                    a.Priority, a.GroupName ?? "", TaskId: a.MatchedTaskId), MeetingId: a.MeetingMinutesId));
        }
        var pending = items.Count(a => !a.IsConfirmed);
        if (pending > 0) Warnings.Add($"{pending} 条未确认行动项请在会议纪要中处理，此处不绕过确认流程。");

        // Meetings without structured tasks may be used as text only for a single project.
        var minutes = await db.MeetingMinutes.AsNoTracking().Where(m => m.ProjectId == project
            && !m.IsDeleted && !m.IsDraft && m.ConfirmedAt != null && !m.ActionItems.Any()
            && !m.MeetingProjects.Any(p => p.ProjectId != project))
            .OrderByDescending(m => m.MeetingDate).Select(m => new { m.Id, m.MeetingTitle, m.MeetingDate }).ToListAsync(ct);
        foreach (var m in minutes)
            Choices.Add(new($"minutes:{m.Id}", Meeting, $"{m.MeetingDate:yyyy-MM-dd} · {m.MeetingTitle}（正文）"));

        var docs = await files.GetDocumentsAsync(project, ct);
        foreach (var d in docs.Where(d => Formats.Contains(Path.GetExtension(d.FileName).ToLowerInvariant())
                     && !ProjectHistoricalDocumentPolicy.IsReserved(d.FileName)))
            Choices.Add(new($"d:{d.Id}", Material, $"{d.FileName} · v{d.VersionNumber}", DocumentId: d.Id));

        var archive = docs.Where(d => d.FileName == ProjectArchivePackage.FileName)
            .OrderByDescending(d => d.VersionNumber).ThenByDescending(d => d.Id).FirstOrDefault();
        if (archive != null)
        {
            try
            {
                var file = await files.ResolveDownloadAsync(archive.Id, project, ct);
                if (file == null || new FileInfo(file.Value.FullPath).Length > ProjectArchivePackage.MaximumBytes)
                    throw new InvalidDataException();
                var records = ProjectArchivePackage.Parse(await File.ReadAllTextAsync(file.Value.FullPath, ct), project);
                foreach (var r in records.Records)
                {
                    var label = $"历史{(r.Kind == "task" ? "任务" : "会议")} · {r.DateLabel} {r.Title} {r.Status}";
                    var key = $"archive:{archive.Id}:{r.Key}";
                    var source = $"档案 #{archive.Id} · {r.Key}";
                    Choices.Add(r.Kind == "task"
                        ? new(key, History, label, new(source, r.Title, r.Owner, History: true, Reference: source))
                        : new(key, History, label, Body: r.Body));
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException)
            { Warnings.Add("历史档案无法读取或校验失败，不影响其他来源。"); }
        }
        var recent = await db.ProjectGitCommits.AsNoTracking().Where(c => c.ProjectId == project)
            .OrderByDescending(c => c.CommittedAt).Take(500).ToListAsync(ct);
        var seen = recent.Select(c => c.Sha).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in recent)
            Choices.Add(new($"push:{c.Sha}", Git, $"{c.CommittedAt:yyyy-MM-dd} · {c.Sha[..8]} {c.Subject}",
                IntakeParser.Git("仓库推送", c.Sha, c.Subject)));
        if (docs.Any(d => d.FileName == ProjectDevelopmentLedger.FileName))
        {
            try
            {
                var ledger = await new ProjectDevelopmentLedgerReader(db, files).ReadAsync(project, actor, ct);
                if (ledger != null)
                    foreach (var c in ledger.Value.Ledger.Changes.Where(c => !seen.Contains(c.Commit)).OrderByDescending(c => c.CommittedAt))
                        Choices.Add(new($"git:{ledger.Value.Document.Id}:{c.Commit}", Git,
                            $"{c.CommittedAt:yyyy-MM-dd} · {c.Commit[..8]} {c.Subject}",
                            IntakeParser.Git("开发记录", c.Commit, c.Subject)));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            { Warnings.Add("开发记录无法读取或校验失败，可粘贴 git log --oneline 结果。"); }
        }
    }

    public async Task<IntakeText> TextAsync(IntakeSource item, int projectId, CancellationToken ct)
    {
        if (item.DocumentId is int id)
        {
            var path = await files.ResolveDownloadAsync(id, projectId, ct);
            var name = await db.ProjectDocuments.AsNoTracking()
                .Where(d => d.Id == id && d.ProjectId == projectId && d.IsCurrent).Select(d => d.FileName).SingleOrDefaultAsync(ct);
            if (path == null || name == null) throw new IntakeValidationException("资料已变化，请刷新后重新选择。");
            if (Path.GetExtension(name).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path.Value.FullPath);
                CheckOfficeSize(stream);
                return new($"资料 #{id} · {name}", ReadTable(stream));
            }
            var result = await ProjectDocumentIndexService.ReadContentAsync(path.Value.FullPath, name, ct);
            if (!result.CanUseForAI || result.IsTruncated) throw new IntakeValidationException(result.Notice);
            return new($"资料 #{id} · {name}", result.Content);
        }
        if (item.Body != null) return new(item.Key, item.Body);
        var meetingId = int.Parse(item.Key["minutes:".Length..]);
        var meeting = await db.MeetingMinutes.AsNoTracking().Where(m => m.Id == meetingId && m.ProjectId == projectId
            && !m.IsDeleted && !m.IsDraft && m.ConfirmedAt != null && !m.ActionItems.Any()
            && !m.MeetingProjects.Any(p => p.ProjectId != projectId)).Select(m => m.MeetingContent).SingleOrDefaultAsync(ct);
        return new($"会议 #{meetingId}", meeting ?? throw new IntakeValidationException("会议已变化，请重新选择。"));
    }

    public static async Task<IntakeText> FileAsync(IFormFile upload, CancellationToken ct)
    {
        var name = Path.GetFileName(upload.FileName.Replace('\\', '/'));
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (name.Length > 200 || !Formats.Contains(ext) || upload.Length is < 1 or > 5 * 1024 * 1024)
            throw new IntakeValidationException("请检查文件类型和大小。支持 TXT、Markdown、CSV、DOCX、XLSX、PDF，每份限 5 MB。");
        var source = "临时文件 · " + name;
        if (ext is ".txt" or ".md" or ".markdown" or ".csv")
        {
            using var reader = new StreamReader(upload.OpenReadStream(), new UTF8Encoding(false, true));
            var text = await reader.ReadToEndAsync(ct);
            if (text.Contains('\0')) throw new IntakeValidationException("请上传 UTF-8 文本。");
            return new(source, text);
        }
        if (ext is ".docx" or ".xlsx")
        {
            using var stream = upload.OpenReadStream();
            CheckOfficeSize(stream);
            if (ext == ".xlsx") return new(source, ReadTable(stream));
        }
        // Existing parser needs a path. The client file name is never used for disk access.
        var path = Path.GetTempFileName();
        try
        {
            await using (var output = File.OpenWrite(path)) await upload.CopyToAsync(output, ct);
            var result = await ProjectDocumentIndexService.ReadContentAsync(path, name, ct);
            if (!result.CanUseForAI || result.IsTruncated) throw new IntakeValidationException(result.Notice);
            return new(source, result.Content);
        }
        finally { File.Delete(path); }
    }

    private static void CheckOfficeSize(Stream stream)
    {
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
            if (archive.Entries.Count > 1000 || archive.Entries.Sum(e => e.Length) > 20 * 1024 * 1024)
                throw new IntakeValidationException("Office 文件解压后过大，请拆分后再试。");
        stream.Position = 0;
    }

    // A spreadsheet may omit empty cells. Respect cell references rather than shifting dates into the owner column.
    private static string ReadTable(Stream stream)
    {
        using var book = SpreadsheetDocument.Open(stream, false);
        var part = book.WorkbookPart ?? throw new InvalidDataException();
        var shared = part.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>()
            .Select(s => s.InnerText).ToArray() ?? [];
        var workbook = part.Workbook ?? throw new InvalidDataException();
        var offset = workbook.WorkbookProperties?.Date1904?.Value == true ? 1462 : 0;
        var result = new StringBuilder();
        foreach (var sheet in workbook.Sheets?.Elements<S.Sheet>() ?? [])
        {
            if (sheet.State != null && sheet.State.Value != S.SheetStateValues.Visible) continue;
            if (sheet.Id?.Value == null || part.GetPartById(sheet.Id.Value) is not WorksheetPart page) continue;
            foreach (var row in (page.Worksheet ?? throw new InvalidDataException()).Descendants<S.Row>().Where(r => r.Hidden?.Value != true))
            {
                var fields = new string[6];
                var column = 0;
                foreach (var cell in row.Elements<S.Cell>())
                {
                    var address = cell.CellReference?.Value;
                    if (!string.IsNullOrEmpty(address))
                        column = address.Length > 1 && char.IsDigit(address[1]) ? address[0] - 'A' : -1;
                    var value = cell.CellValue?.InnerText ?? cell.InlineString?.InnerText ?? "";
                    if (cell.DataType?.Value == S.CellValues.SharedString)
                        value = shared[int.Parse(value, CultureInfo.InvariantCulture)];
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        if (column is < 0 or > 5) throw new IntakeValidationException("请保留任务表的 A–F 列后再导入。");
                        if (column == 2 && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
                            && serial is > 0 and < 100000)
                            value = DateTime.FromOADate(serial + offset).ToString("yyyy-MM-dd");
                        fields[column] = value.ReplaceLineEndings(" ").Replace('\t', ' ');
                    }
                    column++;
                }
                if (fields.All(string.IsNullOrEmpty)) continue;
                result.AppendLine(string.Join('\t', fields));
                if (result.Length > 30000) throw new IntakeValidationException("表格内容超过 3 万字，请分批导入。");
            }
        }
        return result.ToString();
    }
}

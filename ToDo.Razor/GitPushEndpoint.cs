using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor;

/// <summary>Push only. No credentials in URLs, no outbound Git access or automatic task transitions.</summary>
public static class GitPushEndpoint
{
    private const int MaxBytes = 2 * 1024 * 1024;

    public static async Task<IResult> ReceiveAsync(int projectId, HttpRequest request, IConfiguration configuration,
        ApplicationDbContext db, CancellationToken ct)
    {
        var section = configuration.GetSection($"GitIntake:Projects:{projectId}");
        var secret = section["Secret"];
        var repository = section["Repository"];
        var branch = section["Branch"];
        if (projectId < 1 || secret is not { Length: >= 32 } || string.IsNullOrWhiteSpace(repository)
            || repository.Length > 200 || string.IsNullOrWhiteSpace(branch) || branch.Length > 200)
            return Results.NotFound();

        var gitea = request.Headers.ContainsKey("X-Gitea-Signature");
        var signature = request.Headers[gitea ? "X-Gitea-Signature" : "X-Hub-Signature-256"].ToString();
        if (!gitea && !signature.StartsWith("sha256=", StringComparison.Ordinal)) return Results.Unauthorized();
        if (!gitea) signature = signature[7..];
        if (signature.Length != 64 || !signature.All(char.IsAsciiHexDigit)) return Results.Unauthorized();
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        if (request.ContentLength > MaxBytes) return Results.StatusCode(413);
        using var body = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > MaxBytes) return Results.StatusCode(413);
            body.Write(buffer, 0, read);
        }
        var bytes = body.ToArray();
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes);
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature)))
            return Results.Unauthorized();
        var kind = request.Headers[gitea ? "X-Gitea-Event" : "X-GitHub-Event"].ToString();
        if (kind != "push") return Results.NoContent();

        try
        {
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("repository", out var repo)
                || !repository.Equals(Field(repo, "full_name"), StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest();
            if (Field(root, "ref") != $"refs/heads/{branch}") return Results.NoContent();
            if (!root.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array)
                return Results.BadRequest();
            if (commits.GetArrayLength() > 500) return Results.StatusCode(413);
            foreach (var name in new[] { "total_commits", "size" })
                if (root.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var total)
                    && total > commits.GetArrayLength())
                    return Results.BadRequest("推送列表不完整，请用完整开发记录补录。");
            var leader = await db.Project.Where(p => p.Id == projectId && !p.IsDeleted && p.Status == ProjectStatus.Active)
                .Select(p => (int?)p.LeaderUserId).SingleOrDefaultAsync(ct);
            if (leader == null) return Results.NotFound();
            var members = await db.Users.AsNoTracking().Where(u => u.Status == UserStatus.Active && !u.IsDeleted &&
                (u.Id == leader || db.ProjectUsers.Any(m => m.ProjectId == projectId && m.UserId == u.Id)))
                .Select(u => new { u.Id, u.UserName }).ToListAsync(ct);
            var mappings = section.GetSection("Authors").GetChildren().ToArray();
            var incoming = new Dictionary<string, ProjectGitCommit>();
            foreach (var item in commits.EnumerateArray())
            {
                var sha = Field(item, "id").ToLowerInvariant();
                if (sha.Length is not (40 or 64) || !sha.All(char.IsAsciiHexDigit)
                    || !DateTimeOffset.TryParse(Field(item, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var stamp)
                    || stamp.Year is < 1970 or > 9998)
                    return Results.BadRequest();
                int? userId = null;
                if (item.TryGetProperty("author", out var author))
                {
                    var login = Field(author, "username");
                    if (!string.IsNullOrWhiteSpace(login))
                    {
                        var matched = mappings.Where(a => string.Equals(a["Login"], login, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matched.Length == 1 && !string.IsNullOrWhiteSpace(matched[0]["User"]))
                            userId = members.Find(u => u.UserName == matched[0]["User"])?.Id;
                    }
                }
                incoming.TryAdd(sha, new ProjectGitCommit
                {
                    ProjectId = projectId, Sha = sha, Repository = repository, Branch = branch,
                    Subject = Summary(Field(item, "message")), MappedUserId = userId,
                    CommittedAt = AppTime.ToBeijingTime(stamp.UtcDateTime)
                });
            }

            // Concurrent deliveries may overlap; re-read after a unique-key collision and retain the missing suffix.
            var ids = incoming.Keys.ToList();
            if (ids.Count == 0) return Results.Ok(new { imported = 0 });
            for (var attempt = 0; ; attempt++)
            {
                var existing = await db.ProjectGitCommits.AsNoTracking().Where(c => c.ProjectId == projectId && ids.Contains(c.Sha))
                    .Select(c => c.Sha).ToListAsync(ct);
                var pending = ids.Except(existing).Select(id => incoming[id]).ToList();
                if (pending.Count == 0) return Results.Ok(new { imported = 0 });
                db.ProjectGitCommits.AddRange(pending);
                try
                {
                    await db.SaveChangesAsync(ct);
                    return Results.Ok(new { imported = pending.Count });
                }
                catch (DbUpdateException) when (attempt == 0)
                {
                    foreach (var row in pending) db.Entry(row).State = EntityState.Detached;
                }
            }
        }
        catch (JsonException) { return Results.BadRequest(); }
    }

    private static string Field(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Summary(string message)
    {
        var line = new StringReader(message).ReadLine()?.Trim() ?? "";
        if (line.Length == 0) return "未填写提交标题";
        if (line.Length > 255 || Regex.IsMatch(line, @"(?i)://|@|password|secret|token\s*[:=]|api[_-]?key\s*[:=]|bearer\s|[a-z0-9_-]{36,}"))
            return "提交标题已隐藏，请在原仓库核对";
        return line;
    }
}

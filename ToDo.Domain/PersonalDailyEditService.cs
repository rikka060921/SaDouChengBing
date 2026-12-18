using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;
using ToDo.Entities.DailySummary;

namespace ToDo.Domain;

public sealed class PersonalDailyEditService(ApplicationDbContext context)
{
    private IQueryable<DailyWorkSummary> Editable(int actorId, int summaryId) =>
        context.DailyWorkSummaries.Where(s => s.Id == summaryId && s.UserId == actorId
            && !s.IsDeleted && s.SummaryStatus == 1 && s.TotalSummary != ""
            && context.Users.Any(u => u.Id == actorId && !u.IsDeleted && u.Status == UserStatus.Active));

    public async Task<DailyWorkSummary?> FindAsync(int actorId, int summaryId, CancellationToken ct = default)
    {
        var summary = await Editable(actorId, summaryId).AsNoTracking().SingleOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(summary?.TotalSummary) ? null : summary;
    }

    public static string VersionOf(DailyWorkSummary summary)
    {
        if (summary.HumanRevision > 0) return $"human-{summary.Id}-{summary.HumanRevision}";
        // 导入或同一时间戳的重新生成也可能变更正文，首次修订必须绑定用户打开的原稿。
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(summary.TotalSummary));
        return $"ai-{summary.Id}-{summary.CreateTime.Ticks}-{Convert.ToHexString(digest)}";
    }

    public async Task SaveAsync(int actorId, int summaryId, string content,
        string expectedVersion, CancellationToken ct = default)
    {
        var current = await FindAsync(actorId, summaryId, ct) ?? throw new UnauthorizedAccessException();
        if (string.IsNullOrWhiteSpace(content) || content.Length > DailyWorkSummary.MaximumEditableLength)
            throw new InvalidOperationException("请填写有效的日报正文，且不要超过长度限制。");
        var conflict = "这份日报已被重新生成或编辑。请先复制未保存的内容，再重新打开编辑页核对最新版本。";
        if (VersionOf(current) != expectedVersion)
            throw new InvalidOperationException(conflict);

        var source = current.EditSourceSummary ?? current.TotalSummary;
        var query = Editable(actorId, summaryId).Where(s => s.HumanRevision == current.HumanRevision);
        if (current.HumanRevision == 0)
            query = query.Where(s => s.CreateTime == current.CreateTime && s.TotalSummary == current.TotalSummary);
        var now = AppTime.Now;
        var changed = await query.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.EditedSummary, content)
            .SetProperty(s => s.EditSourceSummary, source)
            .SetProperty(s => s.LastHumanEditedAt, now)
            .SetProperty(s => s.HumanRevision, s => s.HumanRevision + 1), ct);
        if (changed != 1)
            throw new InvalidOperationException(conflict);
    }
}

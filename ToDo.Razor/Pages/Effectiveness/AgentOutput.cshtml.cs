using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public class AgentOutputModel : AgentEffectivenessPageModel
{
    public AgentOutputModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
        : base(context, userManager) { }

    public int TotalFiles { get; private set; }
    public long Characters { get; private set; }
    public double? AverageAcceptanceRate { get; private set; }
    public int PendingReviewCount { get; private set; }
    public int OverdueCount { get; private set; }
    public List<object> ScatterData { get; } = [];
    public List<string> TrendWeeks { get; } = [];
    public List<double?> TrendAcceptanceRates { get; } = [];
    public List<int> TrendReviewCounts { get; } = [];
    public List<OutputRow> OutputRows { get; } = [];

    public record OutputRow(string AgentName, int Files, long Characters, double? AcceptanceRate, int Pending, int Overdue);
    private record Delivery(int AgentId, string Name, DateTime Created, AgentDeliveryAcceptanceStatus Status, int Characters)
    {
        public bool Accepted => Status is AgentDeliveryAcceptanceStatus.Accepted or AgentDeliveryAcceptanceStatus.AutomaticallyAccepted;
        public bool Reviewed => Accepted || Status == AgentDeliveryAcceptanceStatus.Rejected;
        public bool Pending => Status == AgentDeliveryAcceptanceStatus.PendingReview;
    }

    private static double? Rate(List<Delivery> items)
    {
        var reviewed = items.Count(r => r.Reviewed);
        return reviewed == 0 ? null : Math.Round(100d * items.Count(r => r.Accepted) / reviewed, 1);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAgentScopeAsync()) return Challenge();
        var ids = ProjectIds;
        var query = Context.AgentDeliveryReceipts.AsNoTracking().Where(r => ids.Contains(r.ProjectId));
        if (MemberId.HasValue) query = query.Where(r => r.AgentWorkItem!.RequestedByUserId == MemberId);
        if (!IsAllHistory) query = query.Where(r => r.CreatedAt >= RangeStart && r.CreatedAt < RangeEndExclusive);
        var receipts = await query.Select(r => new Delivery(r.AgentDefinitionId, r.AgentDefinition!.Name, r.CreatedAt,
            r.AcceptanceStatus, r.OutcomeSummary.Length)).ToListAsync(HttpContext.RequestAborted);
        bool Overdue(Delivery r) => r.Pending && r.Created < Now.AddHours(-48);
        TotalFiles = receipts.Count;
        Characters = receipts.Sum(r => (long)r.Characters);
        PendingReviewCount = receipts.Count(r => r.Pending);
        OverdueCount = receipts.Count(Overdue);
        AverageAcceptanceRate = Rate(receipts);
        foreach (var group in receipts.GroupBy(r => r.AgentId))
        {
            var rate = Rate(group.ToList());
            var chars = group.Sum(r => (long)r.Characters);
            OutputRows.Add(new(group.First().Name, group.Count(), chars, rate, group.Count(r => r.Pending), group.Count(Overdue)));
            if (rate.HasValue) ScatterData.Add(new { name = group.First().Name, value = new object[] { group.Count(), rate.Value, chars } });
        }
        OutputRows.Sort((a,b) => (a.AcceptanceRate ?? 101).CompareTo(b.AcceptanceRate ?? 101));
        foreach (var bucket in Buckets(receipts.Select(r => r.Created), 7))
        {
            var part = receipts.Where(r => r.Created >= bucket.Start && r.Created < bucket.End).ToList();
            TrendWeeks.Add(bucket.Label);
            TrendAcceptanceRates.Add(Rate(part));
            TrendReviewCounts.Add(part.Count(r => r.Reviewed));
        }
        return Page();
    }
}

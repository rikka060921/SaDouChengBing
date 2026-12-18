using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Domain.Dto;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Razor.Pages.Effectiveness;

public class MembersModel : EffectivenessPageModel
{
    private readonly ITencentMeetingLocalCliService _tencentCliService;
    private static readonly Regex SpeakerMarkerRegex = new(
        @"(?<pre>^|[\r\n。！？；，,.!?;：:\s])(?<speaker>[\p{IsCJKUnifiedIdeographs}A-Za-z·]{2,12})[ \t]*[：:]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex SentenceSplitRegex = new(@"[。！？；!?;]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] RosterKeywords =
    {
        "参会人", "参会人员", "与会人员", "与会人", "出席人员", "出席人", "参加人员", "参加人"
    };

    public MembersModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager, ITencentMeetingLocalCliService tencentCliService) : base(context, userManager)
    {
        _tencentCliService = tencentCliService;
    }

    protected override bool ApplySelectedMemberToTasks => false;

    [BindProperty(SupportsGet = true)] public int WCompletion { get; set; } = 30;
    [BindProperty(SupportsGet = true)] public int WOnTime { get; set; } = 20;
    [BindProperty(SupportsGet = true)] public int WQuality { get; set; } = 20;
    [BindProperty(SupportsGet = true)] public int WCollaboration { get; set; } = 15;
    [BindProperty(SupportsGet = true)] public int WResponse { get; set; } = 15;
    /// <summary>响应维度内：参会率权重。</summary>
    [BindProperty(SupportsGet = true)] public int WAttend { get; set; } = 50;
    /// <summary>响应维度内：发言活跃度权重。</summary>
    [BindProperty(SupportsGet = true)] public int WSpeech { get; set; } = 50;
    /// <summary>每次参会平均多少次发言算发言活跃度满分。</summary>
    [BindProperty(SupportsGet = true)] public int SpeechTarget { get; set; } = 10;

    public static string[] DimensionNames { get; } = { "完成量", "按时率", "质量", "协作", "响应" };
    public bool CanEditWeights { get; private set; }
    public List<MemberScoreRow> AllRows { get; private set; } = new();
    public List<MemberScoreRow> DisplayRows { get; private set; } = new();
    public List<MemberScoreRow> RankingRows { get; private set; } = new();
    public List<string> RankingNames { get; private set; } = new();
    public List<double> RankingScores { get; private set; } = new();
    public List<string> HeatNames { get; private set; } = new();
    public List<object?[]> HeatData { get; private set; } = new();
    public double? TeamScore { get; private set; }
    public double AverageClosed { get; private set; }
    public double TeamReworkRate { get; private set; }
    public int CoveredMembers { get; private set; }
    public int MeetingCount { get; private set; }
    public int CacheOnlyMeetingCount { get; private set; }
    public string WeightSummary => $"完成量 {WCompletion}、按时 {WOnTime}、质量 {WQuality}、协作 {WCollaboration}、响应 {WResponse}（参会 {WAttend} / 发言 {WSpeech}，{SpeechTarget} 次发言满分）";

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync()) return Challenge();
        CanEditWeights = CurrentUserIsSystemAdmin;
        if (CanEditWeights) NormalizeWeights();
        else ResetWeights();

        var memberIds = MemberOptions.Select(item => int.TryParse(item.Value, out var id) ? id : 0).Where(id => id > 0).ToList();
        var users = await Context.Users.AsNoTracking()
            .Where(user => memberIds.Contains(user.Id))
            .Select(user => new { user.Id, user.RealName, user.UserName })
            .ToListAsync();
        var aliases = users.ToDictionary(
            user => user.Id,
            user => new[] { user.RealName, user.UserName }
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!.Trim())
                .Where(name => name.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());

        var projectIds = ProjectId.HasValue ? new List<int> { ProjectId.Value } : AccessibleProjectIds;
        var commentQuery = Context.TaskComments.AsNoTracking()
            .Where(comment => memberIds.Contains(comment.AuthorId)
                && !comment.IsAiGenerated
                && comment.Task != null
                && !comment.Task.IsDeleted
                && projectIds.Contains(comment.Task.ProjectId));
        if (!IsAllHistory) commentQuery = commentQuery.Where(comment => comment.CreatedAt >= RangeStart && comment.CreatedAt < RangeEndExclusive);
        var commentCounts = await commentQuery.GroupBy(comment => comment.AuthorId)
            .Select(group => new { MemberId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.MemberId, item => item.Count);

        // 会议口径：有转写、清洗正文、手工录入内容或会议内容任一非空即可（草稿也可以计入），不再要求纪要已确认
        var meetingQuery = Context.MeetingMinutes.AsNoTracking()
            .Where(meeting => !meeting.IsDeleted
                && (projectIds.Contains(meeting.ProjectId)
                    || meeting.MeetingProjects.Any(link => projectIds.Contains(link.ProjectId)))
                && ((meeting.TranscriptText != null && meeting.TranscriptText != string.Empty)
                    || (meeting.CleanContent != null && meeting.CleanContent != string.Empty)
                    || (meeting.ManualInputContent != null && meeting.ManualInputContent != string.Empty)
                    || (meeting.MeetingContent != null && meeting.MeetingContent != string.Empty)));
        if (!IsAllHistory) meetingQuery = meetingQuery.Where(meeting => meeting.MeetingDate >= RangeStart && meeting.MeetingDate < RangeEndExclusive);
        var meetings = await meetingQuery
            .OrderBy(meeting => meeting.MeetingDate)
            .Select(meeting => new MeetingActivitySource
            {
                Id = meeting.Id,
                MeetingTitle = meeting.MeetingTitle,
                MeetingDate = meeting.MeetingDate,
                TencentRecordFileIds = meeting.TencentRecordFileIds,
                CleanContent = meeting.CleanContent,
                TranscriptText = meeting.TranscriptText,
                MeetingContent = meeting.MeetingContent,
                ManualInputContent = meeting.ManualInputContent,
                AiSummary = meeting.AiSummary
            }).ToListAsync();

        // 会议场次以腾讯录制文件编号为唯一计数单位：纪要 ∪ 本地缓存，按单个编号去重。
        // 缓存里的会议没有项目归属，仅在“全部项目”视图下补充，避免按项目筛选时被错误归属。
        var cachedMeetings = ProjectId.HasValue
            ? new List<TencentMeetDailyItem>()
            : await _tencentCliService.ReadCachedDailyMeetListsAsync(
                IsAllHistory ? null : RangeStart,
                IsAllHistory ? null : RangeEnd);
        var meetingUnits = await BuildMeetingUnits(meetings, cachedMeetings);
        MeetingCount = meetingUnits.Count;
        CacheOnlyMeetingCount = meetingUnits.Count(unit => unit.FromCache);
        // 只有来自纪要的会议才能判断参会，缓存补充的会议不计入参会率分母，避免把“未知”当成“未参会”
        var attendanceTotal = meetingUnits.Count(unit => unit.AttendanceEligible);

        foreach (var user in users.OrderBy(user => aliases[user.Id].FirstOrDefault() ?? user.Id.ToString()))
        {
            var assigned = Tasks.Where(task => task.AssigneeType == TaskAssigneeType.Human && task.AssigneeId == user.Id).ToList();
            var completed = assigned.Where(task => task.Status == TaskStatus.Completed && InSelectedRange(CompletionAt(task))).ToList();
            var completedWithDeadline = completed.Where(task => task.EndTime.HasValue).ToList();
            var onTimeCount = completedWithDeadline.Count(task => CompletionAt(task) <= task.EndTime);
            var taskIds = assigned.Select(task => task.Id).ToHashSet();
            var rework = Logs.Count(log => taskIds.Contains(log.TaskId)
                && InSelectedRange(AppTime.ToBeijingTime(log.OperatedAt))
                && ParseStatus(log.BeforeContent) is TaskStatus.PendingConfirmation or TaskStatus.Completed
                && ParseStatus(log.AfterContent) == TaskStatus.InProgress);
            var comments = commentCounts.GetValueOrDefault(user.Id);
            var meetingActivity = MeasureMeetingActivity(meetingUnits, aliases[user.Id]);

            double? completionScore = assigned.Count == 0 ? null : Math.Min(100, completed.Count * 10);
            double? onTimeScore = completedWithDeadline.Count == 0 ? null : Math.Round(onTimeCount * 100.0 / completedWithDeadline.Count, 1);
            double? qualityScore = completed.Count == 0 ? null : Math.Round(Math.Max(0, 100 - rework * 100.0 / completed.Count), 1);
            double? collaborationScore = assigned.Count == 0 && comments == 0 ? null : Math.Min(100, comments * 10);
            var attendWeight = Math.Max(0, WAttend);
            var speechWeight = Math.Max(0, WSpeech);
            var responseWeightTotal = attendWeight + speechWeight;
            var speechTarget = Math.Max(1, SpeechTarget);
            double? responseScore = attendanceTotal == 0 || responseWeightTotal == 0 ? null : Math.Round(
                meetingActivity.Attendance * 100.0 / attendanceTotal * attendWeight / responseWeightTotal
                + (meetingActivity.Attendance == 0
                    ? 0
                    : Math.Min(1.0, meetingActivity.Speeches / (double)(meetingActivity.Attendance * speechTarget)) * 100 * speechWeight / responseWeightTotal), 1);

            var dimensions = new[] { completionScore, onTimeScore, qualityScore, collaborationScore, responseScore };
            var weights = new[] { WCompletion, WOnTime, WQuality, WCollaboration, WResponse };
            var availableWeight = dimensions.Zip(weights).Where(pair => pair.First.HasValue).Sum(pair => pair.Second);
            var score = availableWeight == 0 ? (double?)null : Math.Round(dimensions.Zip(weights)
                .Where(pair => pair.First.HasValue)
                .Sum(pair => pair.First!.Value * pair.Second) / availableWeight, 1);

            AllRows.Add(new MemberScoreRow
            {
                MemberId = user.Id,
                MemberName = aliases[user.Id].FirstOrDefault() ?? user.Id.ToString(),
                ClosedTasks = completed.Count,
                OnTimeRate = onTimeScore,
                ReworkCount = rework,
                ReworkRate = completed.Count == 0 ? 0 : Math.Round(rework * 100.0 / completed.Count, 1),
                Comments = comments,
                MeetingsAttended = meetingActivity.Attendance,
                MeetingsTotal = attendanceTotal,
                Speeches = meetingActivity.Speeches,
                CompletionScore = completionScore,
                OnTimeScore = onTimeScore,
                QualityScore = qualityScore,
                CollaborationScore = collaborationScore,
                ResponseScore = responseScore,
                Score = score,
                Coverage = dimensions.Count(value => value.HasValue)
            });
        }

        DisplayRows = MemberId.HasValue ? AllRows.Where(row => row.MemberId == MemberId.Value).ToList() : AllRows;
        RankingRows = AllRows.Where(row => row.Score.HasValue).OrderByDescending(row => row.Score).ThenBy(row => row.MemberName).ToList();
        RankingNames = RankingRows.Select(row => row.MemberName).ToList();
        RankingScores = RankingRows.Select(row => row.Score!.Value).ToList();
        HeatNames = DisplayRows.Select(row => row.MemberName).ToList();
        for (var rowIndex = 0; rowIndex < DisplayRows.Count; rowIndex++)
        {
            var dimensions = DisplayRows[rowIndex].Dimensions;
            for (var dimensionIndex = 0; dimensionIndex < dimensions.Length; dimensionIndex++)
                HeatData.Add(new object?[] { dimensionIndex, rowIndex, dimensions[dimensionIndex] });
        }

        var scored = DisplayRows.Where(row => row.Score.HasValue).ToList();
        TeamScore = scored.Count == 0 ? null : Math.Round(scored.Average(row => row.Score!.Value), 1);
        AverageClosed = DisplayRows.Count == 0 ? 0 : Math.Round(DisplayRows.Average(row => row.ClosedTasks), 1);
        var closedTotal = DisplayRows.Sum(row => row.ClosedTasks);
        TeamReworkRate = closedTotal == 0 ? 0 : Math.Round(DisplayRows.Sum(row => row.ReworkCount) * 100.0 / closedTotal, 1);
        CoveredMembers = scored.Count;
        return Page();
    }

    private void NormalizeWeights()
    {
        var weights = new[] { WCompletion, WOnTime, WQuality, WCollaboration, WResponse };
        if (weights.All(weight => weight == 0) || weights.Any(weight => weight < 0)) ResetWeights();
        if (WAttend < 0 || WSpeech < 0 || WAttend + WSpeech == 0) { WAttend = 50; WSpeech = 50; }
        SpeechTarget = Math.Clamp(SpeechTarget, 1, 50);
    }

    private void ResetWeights()
    {
        WCompletion = 30;
        WOnTime = 20;
        WQuality = 20;
        WCollaboration = 15;
        WResponse = 15;
        WAttend = 50;
        WSpeech = 50;
        SpeechTarget = 10;
    }

    private static MeetingActivity MeasureMeetingActivity(IReadOnlyCollection<MeetingUnit> units, IReadOnlyCollection<string> aliases)
    {
        var result = new MeetingActivity();
        // 同一批录制文件可能被多条纪要引用，参会与发言按纪要本身计算一次，再按它覆盖的场次数累加
        foreach (var group in units.Where(unit => unit.AttendanceEligible).GroupBy(unit => unit.Source))
        {
            var speeches = CountSpeeches(group.Key.SpeechContent, aliases);
            var roster = group.Key.RosterLines.ToList();
            var listed = roster.Any(line => aliases.Any(alias => line.Contains(alias, StringComparison.OrdinalIgnoreCase)));
            if (speeches > 0 || listed) result.Attendance += group.Count();
            result.Speeches += speeches;
        }
        return result;
    }

    /// <summary>按“姓名：内容”标记切分发言，同一行可包含多位发言人；一句话算一次发言。</summary>
    private static int CountSpeeches(string? text, IReadOnlyCollection<string> aliases)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var matches = SpeakerMarkerRegex.Matches(text);
        var total = 0;
        for (var index = 0; index < matches.Count; index++)
        {
            var speaker = matches[index].Groups["speaker"].Value.Trim();
            if (!aliases.Any(alias => NamesEqual(speaker, alias))) continue;
            var start = matches[index].Index + matches[index].Length;
            var end = index + 1 < matches.Count ? matches[index + 1].Index : text.Length;
            if (end <= start) continue;
            var segment = text[start..end];
            total += SentenceSplitRegex.Split(segment).Count(part => part.Trim().Length > 0);
        }
        return total;
    }

    /// <summary>以单个录制文件编号为计数单位，合并会议纪要与本地缓存。</summary>
    private async Task<List<MeetingUnit>> BuildMeetingUnits(
        List<MeetingActivitySource> minutes,
        List<TencentMeetDailyItem> cachedMeetings)
    {
        var units = new Dictionary<string, MeetingUnit>(StringComparer.OrdinalIgnoreCase);

        foreach (var minute in minutes)
        {
            var recordIds = minute.RecordIds;
            if (recordIds.Count == 0)
            {
                units[$"minute:{minute.Id}"] = new MeetingUnit { Source = minute, AttendanceEligible = true };
                continue;
            }

            foreach (var recordId in recordIds)
            {
                var key = "record:" + recordId;
                // 同一录制编号被多条纪要引用时保留内容最完整的一条，避免“1 个编号 + 3 个编号”被重复计场
                if (!units.TryGetValue(key, out var existing) || minute.ContentLength > existing.Source.ContentLength)
                    units[key] = new MeetingUnit { Source = minute, AttendanceEligible = true };
            }
        }

        foreach (var cached in cachedMeetings)
        {
            if (string.IsNullOrWhiteSpace(cached.RecordFileId)) continue;
            var key = "record:" + cached.RecordFileId.Trim();
            if (units.ContainsKey(key)) continue;

            // 没有纪要时，用腾讯会议缓存里的原始转写补参会与发言依据；没有转写就只能计场
            var transcript = await _tencentCliService.ReadCachedTranscriptAsync(cached.RecordFileId.Trim());
            var hasTranscript = !string.IsNullOrWhiteSpace(transcript?.CleanText);
            units[key] = new MeetingUnit
            {
                Source = MeetingActivitySource.FromCache(cached, hasTranscript ? transcript!.CleanText : null),
                AttendanceEligible = hasTranscript,
                FromCache = true
            };
        }

        return units.Values.ToList();
    }

    private static bool NamesEqual(string left, string right) =>
        string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeName(string value) =>
        new(value.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private sealed class MeetingActivitySource
    {
        public int Id { get; set; }
        public string MeetingTitle { get; set; } = string.Empty;
        public DateTime MeetingDate { get; set; }
        public string? TencentRecordFileIds { get; set; }
        public string? CleanContent { get; set; }
        public string? TranscriptText { get; set; }
        public string MeetingContent { get; set; } = string.Empty;
        public string ManualInputContent { get; set; } = string.Empty;
        public string? AiSummary { get; set; }
        public string SpeechContent => new[] { CleanContent, TranscriptText, MeetingContent, ManualInputContent }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

        /// <summary>腾讯录制文件编号：合并导入时一条纪要可能包含多场会议。</summary>
        public IReadOnlyList<string> RecordIds => (TencentRecordFileIds ?? string.Empty)
            .Split(new[] { ',', ';', '|', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        /// <summary>尚不存在会议纪要、仅从腾讯会议缓存补充的会议；有缓存转写时同样可判断参会与发言。</summary>
        public static MeetingActivitySource FromCache(TencentMeetDailyItem item, string? transcriptText) => new()
        {
            MeetingTitle = item.Subject,
            MeetingDate = item.StartTime,
            TencentRecordFileIds = item.RecordFileId,
            MeetingContent = transcriptText ?? string.Empty
        };

        public int ContentLength => new[] { CleanContent, TranscriptText, MeetingContent, ManualInputContent, AiSummary }
            .Sum(value => value?.Length ?? 0);

        /// <summary>会议室里能承载参会名单的全部文本字段，包含会议正文和原始转写。</summary>
        public IEnumerable<string> TextSources => new[] { CleanContent, TranscriptText, MeetingContent, ManualInputContent, AiSummary }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!);

        public IEnumerable<string> RosterLines
        {
            get
            {
                foreach (var text in TextSources)
                {
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (var index = 0; index < lines.Length; index++)
                    {
                        if (!RosterKeywords.Any(keyword => lines[index].Contains(keyword))) continue;
                        yield return lines[index];
                        // 名单可能写在“参会人：”的下一行
                        if (index + 1 < lines.Length) yield return lines[index + 1];
                    }
                }
            }
        }
    }

    /// <summary>一个录制文件编号对应一场会议；缓存补充的会议只有存在转写时才能判断参会。</summary>
    private sealed class MeetingUnit
    {
        public MeetingActivitySource Source { get; init; } = null!;
        public bool AttendanceEligible { get; init; }
        public bool FromCache { get; init; }
    }

    private sealed class MeetingActivity
    {
        public int Attendance { get; set; }
        public int Speeches { get; set; }
    }

    public class MemberScoreRow
    {
        public int MemberId { get; set; }
        public string MemberName { get; set; } = string.Empty;
        public int ClosedTasks { get; set; }
        public double? OnTimeRate { get; set; }
        public int ReworkCount { get; set; }
        public double ReworkRate { get; set; }
        public int Comments { get; set; }
        public int MeetingsAttended { get; set; }
        public int MeetingsTotal { get; set; }
        public int Speeches { get; set; }
        public double? CompletionScore { get; set; }
        public double? OnTimeScore { get; set; }
        public double? QualityScore { get; set; }
        public double? CollaborationScore { get; set; }
        public double? ResponseScore { get; set; }
        public double? Score { get; set; }
        public int Coverage { get; set; }
        public double?[] Dimensions => new[] { CompletionScore, OnTimeScore, QualityScore, CollaborationScore, ResponseScore };
    }
}

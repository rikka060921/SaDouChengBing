using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ToDo.Entities;

/// <summary>Author-only draft. Never included in project activity, AI context or reports before explicit sharing.</summary>
[Table("personal_work_notes")]
public sealed class PersonalWorkNote
{
    [Key, MaxLength(64)] public string Id { get; set; } = "";
    public int ProjectId { get; set; }
    public int UserId { get; set; }
    [MaxLength(1000)] public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; } = AppTime.Now;
}

/// <summary>Minimal push metadata, never repository contents or author contact details.</summary>
[Table("project_git_commits")]
public sealed class ProjectGitCommit
{
    public int ProjectId { get; set; }
    [MaxLength(64)] public string Sha { get; set; } = "";
    [MaxLength(200)] public string Repository { get; set; } = "";
    [MaxLength(200)] public string Branch { get; set; } = "";
    [MaxLength(255)] public string Subject { get; set; } = "";
    public int? MappedUserId { get; set; }
    public DateTime CommittedAt { get; set; }
    public DateTime ReceivedAt { get; set; } = AppTime.Now;
}

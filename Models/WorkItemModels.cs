namespace GleasonsAdoMcp.Models;

public sealed record WorkItemSummary(
    int Id,
    string Type,
    string Title,
    string State,
    int? ParentId,
    string? Tags,
    string? AreaPath,
    string? IterationPath,
    string Url);

public sealed record WorkItemComment(
    int Id,
    string Author,
    DateTimeOffset CreatedDate,
    string Text);

public sealed record WorkItemDetail(
    int Id,
    string Type,
    string Title,
    string State,
    string? Description,
    int? ParentId,
    IReadOnlyList<int> ChildIds,
    string? Tags,
    string? AreaPath,
    string? IterationPath,
    string Url,
    IReadOnlyList<WorkItemComment> Comments);

public sealed record SprintSummary(
    string Id,
    string Name,
    string Path,
    DateTimeOffset? StartDate,
    DateTimeOffset? FinishDate,
    string? TimeFrame,
    string Url);

public sealed record WorkItemFilter(
    string? State = null,
    string? Type = null,
    string? Tag = null,
    string? SearchText = null,
    int? ParentId = null,
    string? AreaPath = null,
    string? IterationPath = null,
    bool IncludeDone = false,
    int MaxResults = 25);

public sealed record CreateWorkItemRequest(
    string Title,
    string Type = "Task",
    int? ParentId = null,
    string? Description = null,
    string? Tags = null,
    string? AreaPath = null,
    string? IterationPath = null);

public sealed record UpdateWorkItemRequest(
    int Id,
    string? Title = null,
    string? State = null,
    string? Description = null,
    string? Tags = null,
    string? AreaPath = null,
    string? IterationPath = null,
    int? AddParentId = null,
    int? RemoveParentId = null);

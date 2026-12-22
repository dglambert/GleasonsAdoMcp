using System.Text.Json;
using GleasonsAdoMcp.Models;
using GleasonsAdoMcp.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Extensions.Mcp;

namespace GleasonsAdoMcp.Tools;

public sealed class WriteTools(AdoClient ado)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    [Function("CreateWorkItem")]
    public async Task<string> CreateWorkItem(
        [McpToolTrigger("create_work_item", "Creates a new Task, Product Backlog Item, Issue, Feature, or Epic in the Gleasons Azure DevOps project, optionally linked under a parent item.")]
        ToolInvocationContext context,
        [McpToolProperty("title", "Title of the work item", isRequired: true)]
        string title,
        [McpToolProperty("type", "Work item type (e.g., 'Task', 'Product Backlog Item', 'Issue', 'Feature', 'Epic'). Defaults to 'Task'.", isRequired: false)]
        string type = "Task",
        [McpToolProperty("parentId", "Optional numeric ID of a parent work item (e.g., an Epic or Feature) to link this item under", isRequired: false)]
        int? parentId = null,
        [McpToolProperty("description", "Optional description or details", isRequired: false)]
        string? description = null,
        [McpToolProperty("tags", "Optional semicolon-separated tags (e.g., 'Rockport;Electrical')", isRequired: false)]
        string? tags = null,
        [McpToolProperty("areaPath", "Optional Area Path (defaults to project root)", isRequired: false)]
        string? areaPath = null,
        CancellationToken ct = default)
    {
        try
        {
            var request = new CreateWorkItemRequest(
                Title: title,
                Type: type,
                ParentId: parentId,
                Description: description,
                Tags: tags,
                AreaPath: areaPath);

            var created = await ado.CreateWorkItemAsync(request, ct);
            return JsonSerializer.Serialize(created, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return $"Error creating work item: {ex.Message}";
        }
    }

    [Function("UpdateWorkItem")]
    public async Task<string> UpdateWorkItem(
        [McpToolTrigger("update_work_item", "Updates fields (title, state, description, tags, area path) or changes the parent link on an existing Gleasons Azure DevOps work item by ID.")]
        ToolInvocationContext context,
        [McpToolProperty("id", "Numeric ID of the work item to update", isRequired: true)]
        int id,
        [McpToolProperty("title", "New title", isRequired: false)]
        string? title = null,
        [McpToolProperty("state", "New state (e.g., 'New', 'Active', 'Approved', 'Committed', 'Done', 'To Do', 'Doing')", isRequired: false)]
        string? state = null,
        [McpToolProperty("description", "New description (replaces existing description; use add_comment for quick notes)", isRequired: false)]
        string? description = null,
        [McpToolProperty("tags", "Semicolon-separated tags (replaces existing tags)", isRequired: false)]
        string? tags = null,
        [McpToolProperty("areaPath", "New Area Path", isRequired: false)]
        string? areaPath = null,
        [McpToolProperty("addParentId", "Optional parent work item ID to link", isRequired: false)]
        int? addParentId = null,
        [McpToolProperty("removeParentId", "Optional existing parent work item ID to unlink (use with addParentId to reparent)", isRequired: false)]
        int? removeParentId = null,
        CancellationToken ct = default)
    {
        try
        {
            var request = new UpdateWorkItemRequest(
                Id: id,
                Title: title,
                State: state,
                Description: description,
                Tags: tags,
                AreaPath: areaPath,
                AddParentId: addParentId,
                RemoveParentId: removeParentId);

            var updated = await ado.UpdateWorkItemAsync(request, ct);
            return JsonSerializer.Serialize(updated, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return $"Error updating work item {id}: {ex.Message}";
        }
    }

    [Function("AddComment")]
    public async Task<string> AddComment(
        [McpToolTrigger("add_comment", "Appends a comment/progress note to an existing Gleasons Azure DevOps work item without overwriting its description.")]
        ToolInvocationContext context,
        [McpToolProperty("id", "Numeric ID of the work item", isRequired: true)]
        int id,
        [McpToolProperty("text", "Comment text to append", isRequired: true)]
        string text,
        CancellationToken ct = default)
    {
        try
        {
            var comment = await ado.AddCommentAsync(id, text, ct);
            return JsonSerializer.Serialize(comment, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return $"Error adding comment to work item {id}: {ex.Message}";
        }
    }
}

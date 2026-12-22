using System.Text.Json;
using GleasonsAdoMcp.Models;
using GleasonsAdoMcp.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Extensions.Mcp;

namespace GleasonsAdoMcp.Tools;

public sealed class ReadTools(AdoClient ado)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    [Function("ListWorkItems")]
    public async Task<string> ListWorkItems(
        [McpToolTrigger("list_work_items", "Queries work items from the Gleasons Azure DevOps backlog with optional filters for state, type, tag, search text, parent ID, or area path.")]
        ToolInvocationContext context,
        [McpToolProperty("state", "Optional exact state filter (e.g., 'New', 'Active', 'Approved', 'Committed', 'Done', 'To Do', 'Doing')", isRequired: false)]
        string? state = null,
        [McpToolProperty("type", "Optional work item type filter (e.g., 'Epic', 'Feature', 'Product Backlog Item', 'Issue', 'Task')", isRequired: false)]
        string? type = null,
        [McpToolProperty("tag", "Optional tag to match (uses CONTAINS)", isRequired: false)]
        string? tag = null,
        [McpToolProperty("searchText", "Optional keyword to search inside Title or Description", isRequired: false)]
        string? searchText = null,
        [McpToolProperty("parentId", "Optional parent work item ID to list direct children under an Epic or Feature", isRequired: false)]
        int? parentId = null,
        [McpToolProperty("areaPath", "Optional Area Path prefix filter (uses UNDER)", isRequired: false)]
        string? areaPath = null,
        [McpToolProperty("includeDone", "Set true to include Done and Removed items when no specific state is given (defaults to false)", isRequired: false)]
        bool includeDone = false,
        [McpToolProperty("maxResults", "Maximum number of items to return (1-50, defaults to 25)", isRequired: false)]
        int maxResults = 25,
        CancellationToken ct = default)
    {
        try
        {
            var filter = new WorkItemFilter(
                State: state,
                Type: type,
                Tag: tag,
                SearchText: searchText,
                ParentId: parentId,
                AreaPath: areaPath,
                IncludeDone: includeDone,
                MaxResults: maxResults);

            var items = await ado.ListWorkItemsAsync(filter, ct);
            if (items.Count == 0)
                return "No matching work items found.";

            return JsonSerializer.Serialize(new { count = items.Count, items }, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return $"Error listing work items: {ex.Message}";
        }
    }

    [Function("GetWorkItem")]
    public async Task<string> GetWorkItem(
        [McpToolTrigger("get_work_item", "Gets full details for a single Gleasons Azure DevOps work item by ID, including description, parent/child IDs, tags, and comments.")]
        ToolInvocationContext context,
        [McpToolProperty("id", "Numeric ID of the work item", isRequired: true)]
        int id,
        CancellationToken ct = default)
    {
        try
        {
            var item = await ado.GetWorkItemAsync(id, ct);
            return JsonSerializer.Serialize(item, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return $"Error getting work item {id}: {ex.Message}";
        }
    }
}

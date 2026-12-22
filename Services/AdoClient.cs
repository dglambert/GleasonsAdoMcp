using System.Text;
using System.Text.Json;
using GleasonsAdoMcp.Models;

namespace GleasonsAdoMcp.Services;

public sealed class AdoClient
{
    private const string ApiVersion = "api-version=7.1";
    private const string CommentsApiVersion = "api-version=7.1-preview.4";
    private const string ParentRelationType = "System.LinkTypes.Hierarchy-Reverse";
    private const string ChildRelationType = "System.LinkTypes.Hierarchy-Forward";

    private readonly HttpClient _http;
    private readonly string _project;

    public AdoClient(HttpClient http)
    {
        _http = http;
        _project = Environment.GetEnvironmentVariable("ADO_PROJECT")
            ?? throw new InvalidOperationException("ADO_PROJECT is required.");
    }

    public async Task<IReadOnlyList<WorkItemSummary>> ListWorkItemsAsync(
        WorkItemFilter filter,
        CancellationToken ct = default)
    {
        var clauses = new List<string>
        {
            $"[System.TeamProject] = '{EscapeWiql(_project)}'"
        };

        if (!string.IsNullOrWhiteSpace(filter.State))
        {
            clauses.Add($"[System.State] = '{EscapeWiql(filter.State)}'");
        }
        else if (!filter.IncludeDone)
        {
            clauses.Add("[System.State] <> 'Done' AND [System.State] <> 'Removed'");
        }

        if (!string.IsNullOrWhiteSpace(filter.Type))
            clauses.Add($"[System.WorkItemType] = '{EscapeWiql(filter.Type)}'");

        if (!string.IsNullOrWhiteSpace(filter.Tag))
            clauses.Add($"[System.Tags] CONTAINS '{EscapeWiql(filter.Tag)}'");

        if (!string.IsNullOrWhiteSpace(filter.SearchText))
        {
            var term = EscapeWiql(filter.SearchText);
            clauses.Add($"([System.Title] CONTAINS '{term}' OR [System.Description] CONTAINS '{term}')");
        }

        if (filter.ParentId.HasValue)
            clauses.Add($"[System.Parent] = {filter.ParentId.Value}");

        if (!string.IsNullOrWhiteSpace(filter.AreaPath))
            clauses.Add($"[System.AreaPath] UNDER '{EscapeWiql(filter.AreaPath)}'");

        var wiql = new
        {
            query = $"SELECT [System.Id] FROM WorkItems WHERE {string.Join(" AND ", clauses)} ORDER BY [System.ChangedDate] DESC"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"_apis/wit/wiql?{ApiVersion}")
        {
            Content = JsonContent(wiql)
        };

        var wiqlJson = await SendAndReadAsync(req, ct);
        using var wiqlDoc = JsonDocument.Parse(wiqlJson);

        var take = Math.Clamp(filter.MaxResults, 1, 50);
        var ids = wiqlDoc.RootElement.GetProperty("workItems")
            .EnumerateArray()
            .Take(take)
            .Select(x => x.GetProperty("id").GetInt32())
            .ToArray();

        if (ids.Length == 0)
            return [];

        var fields = "System.Id,System.WorkItemType,System.Title,System.State,System.Parent,System.Tags,System.AreaPath";
        using var batchReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"_apis/wit/workitems?ids={string.Join(",", ids)}&fields={fields}&{ApiVersion}");

        var batchJson = await SendAndReadAsync(batchReq, ct);
        using var batchDoc = JsonDocument.Parse(batchJson);

        return batchDoc.RootElement.GetProperty("value")
            .EnumerateArray()
            .Select(MapSummary)
            .ToList();
    }

    public async Task<WorkItemDetail> GetWorkItemAsync(int id, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"_apis/wit/workitems/{id}?$expand=relations&{ApiVersion}");

        var itemJson = await SendAndReadAsync(req, ct);
        using var itemDoc = JsonDocument.Parse(itemJson);
        var root = itemDoc.RootElement;
        var fields = root.GetProperty("fields");

        int? parentId = null;
        var childIds = new List<int>();

        if (root.TryGetProperty("relations", out var relations))
        {
            foreach (var rel in relations.EnumerateArray())
            {
                var relType = rel.GetProperty("rel").GetString();
                var relUrl = rel.GetProperty("url").GetString();
                var linkedId = TryParseTrailingId(relUrl);

                if (linkedId is null) continue;

                if (relType == ParentRelationType)
                    parentId = linkedId;
                else if (relType == ChildRelationType)
                    childIds.Add(linkedId.Value);
            }
        }

        var comments = await GetCommentsAsync(id, ct);

        return new WorkItemDetail(
            Id: root.GetProperty("id").GetInt32(),
            Type: GetString(fields, "System.WorkItemType") ?? string.Empty,
            Title: GetString(fields, "System.Title") ?? string.Empty,
            State: GetString(fields, "System.State") ?? string.Empty,
            Description: GetString(fields, "System.Description"),
            ParentId: parentId,
            ChildIds: childIds,
            Tags: GetString(fields, "System.Tags"),
            AreaPath: GetString(fields, "System.AreaPath"),
            Url: GetHtmlUrl(root),
            Comments: comments);
    }

    public async Task<WorkItemSummary> CreateWorkItemAsync(
        CreateWorkItemRequest request,
        CancellationToken ct = default)
    {
        var ops = new List<object>
        {
            new { op = "add", path = "/fields/System.Title", value = request.Title }
        };

        if (!string.IsNullOrWhiteSpace(request.Description))
            ops.Add(new { op = "add", path = "/fields/System.Description", value = request.Description });

        if (!string.IsNullOrWhiteSpace(request.Tags))
            ops.Add(new { op = "add", path = "/fields/System.Tags", value = request.Tags });

        if (!string.IsNullOrWhiteSpace(request.AreaPath))
            ops.Add(new { op = "add", path = "/fields/System.AreaPath", value = request.AreaPath });

        if (request.ParentId.HasValue)
        {
            ops.Add(new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = ParentRelationType,
                    url = $"{_http.BaseAddress}_apis/wit/workItems/{request.ParentId.Value}"
                }
            });
        }

        var encodedType = Uri.EscapeDataString(request.Type);
        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            $"_apis/wit/workitems/${encodedType}?{ApiVersion}")
        {
            Content = JsonPatchContent(ops)
        };

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);
        return MapSummary(doc.RootElement);
    }

    public async Task<WorkItemSummary> UpdateWorkItemAsync(
        UpdateWorkItemRequest request,
        CancellationToken ct = default)
    {
        var ops = new List<object>();

        if (!string.IsNullOrWhiteSpace(request.Title))
            ops.Add(new { op = "add", path = "/fields/System.Title", value = request.Title });

        if (!string.IsNullOrWhiteSpace(request.State))
            ops.Add(new { op = "add", path = "/fields/System.State", value = request.State });

        if (!string.IsNullOrWhiteSpace(request.Description))
            ops.Add(new { op = "add", path = "/fields/System.Description", value = request.Description });

        if (request.Tags is not null)
            ops.Add(new { op = "add", path = "/fields/System.Tags", value = request.Tags });

        if (!string.IsNullOrWhiteSpace(request.AreaPath))
            ops.Add(new { op = "add", path = "/fields/System.AreaPath", value = request.AreaPath });

        if (request.RemoveParentId.HasValue)
        {
            var relIndex = await FindRelationIndexAsync(
                request.Id, ParentRelationType, request.RemoveParentId.Value, ct);

            if (relIndex.HasValue)
                ops.Add(new { op = "remove", path = $"/relations/{relIndex.Value}" });
        }

        if (request.AddParentId.HasValue)
        {
            ops.Add(new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = ParentRelationType,
                    url = $"{_http.BaseAddress}_apis/wit/workItems/{request.AddParentId.Value}"
                }
            });
        }

        if (ops.Count == 0)
            throw new InvalidOperationException("No fields or relation changes were provided.");

        using var req = new HttpRequestMessage(
            HttpMethod.Patch,
            $"_apis/wit/workitems/{request.Id}?{ApiVersion}")
        {
            Content = JsonPatchContent(ops)
        };

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);
        return MapSummary(doc.RootElement);
    }

    public async Task<WorkItemComment> AddCommentAsync(
        int workItemId,
        string text,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            $"_apis/wit/workItems/{workItemId}/comments?{CommentsApiVersion}")
        {
            Content = JsonContent(new { text })
        };

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var author = root.TryGetProperty("createdBy", out var cb)
            ? GetString(cb, "displayName") ?? "Unknown"
            : "Unknown";

        return new WorkItemComment(
            Id: root.GetProperty("id").GetInt32(),
            Author: author,
            CreatedDate: root.GetProperty("createdDate").GetDateTimeOffset(),
            Text: root.GetProperty("text").GetString() ?? string.Empty);
    }

    private async Task<IReadOnlyList<WorkItemComment>> GetCommentsAsync(int workItemId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"_apis/wit/workItems/{workItemId}/comments?{CommentsApiVersion}");

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return [];

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("comments", out var comments))
            return [];

        return comments.EnumerateArray()
            .Select(c => new WorkItemComment(
                Id: c.GetProperty("id").GetInt32(),
                Author: c.TryGetProperty("createdBy", out var cb)
                    ? GetString(cb, "displayName") ?? "Unknown"
                    : "Unknown",
                CreatedDate: c.GetProperty("createdDate").GetDateTimeOffset(),
                Text: c.GetProperty("text").GetString() ?? string.Empty))
            .ToList();
    }

    private async Task<int?> FindRelationIndexAsync(
        int workItemId,
        string relType,
        int targetId,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"_apis/wit/workitems/{workItemId}?$expand=relations&{ApiVersion}");

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("relations", out var relations))
            return null;

        var index = 0;
        foreach (var rel in relations.EnumerateArray())
        {
            var type = rel.GetProperty("rel").GetString();
            var url = rel.GetProperty("url").GetString();
            if (type == relType && TryParseTrailingId(url) == targetId)
                return index;

            index++;
        }

        return null;
    }

    private async Task<string> SendAndReadAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"ADO API {(int)resp.StatusCode} ({resp.ReasonPhrase}): {body}");

        return body;
    }

    private static WorkItemSummary MapSummary(JsonElement item)
    {
        var fields = item.GetProperty("fields");
        int? parentId = fields.TryGetProperty("System.Parent", out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetInt32()
            : null;

        return new WorkItemSummary(
            Id: item.GetProperty("id").GetInt32(),
            Type: GetString(fields, "System.WorkItemType") ?? string.Empty,
            Title: GetString(fields, "System.Title") ?? string.Empty,
            State: GetString(fields, "System.State") ?? string.Empty,
            ParentId: parentId,
            Tags: GetString(fields, "System.Tags"),
            AreaPath: GetString(fields, "System.AreaPath"),
            Url: GetHtmlUrl(item));
    }

    private static string GetHtmlUrl(JsonElement item)
    {
        if (item.TryGetProperty("_links", out var links) &&
            links.TryGetProperty("html", out var html) &&
            html.TryGetProperty("href", out var href))
        {
            return href.GetString() ?? string.Empty;
        }

        return item.TryGetProperty("url", out var url) ? url.GetString() ?? string.Empty : string.Empty;
    }

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    private static int? TryParseTrailingId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var lastSegment = url.Split('/').LastOrDefault();
        return int.TryParse(lastSegment, out var id) ? id : null;
    }

    private static string EscapeWiql(string value) => value.Replace("'", "''");

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static StringContent JsonPatchContent(object ops) =>
        new(JsonSerializer.Serialize(ops), Encoding.UTF8, "application/json-patch+json");
}

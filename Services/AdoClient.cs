using System.Text;
using System.Text.Json;
using System.Globalization;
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
    private readonly string _team;

    public AdoClient(HttpClient http)
    {
        _http = http;
        _project = Environment.GetEnvironmentVariable("ADO_PROJECT")
            ?? throw new InvalidOperationException("ADO_PROJECT is required.");
        _team = Environment.GetEnvironmentVariable("ADO_TEAM") ?? $"{_project} Team";
    }

    public async Task<IReadOnlyList<SprintSummary>> ListSprintsAsync(
        string? timeFrame = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(timeFrame) &&
            !new[] { "past", "current", "future" }.Contains(timeFrame, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("timeFrame must be 'past', 'current', or 'future'.");
        }

        var timeframe = string.IsNullOrWhiteSpace(timeFrame)
            ? string.Empty
            : $"&$timeframe={Uri.EscapeDataString(timeFrame)}";
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"{TeamSettingsPath}/iterations?{ApiVersion}{timeframe}");

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("values", out var values) &&
            !doc.RootElement.TryGetProperty("value", out values))
        {
            return [];
        }

        return values.EnumerateArray()
            .Select(MapSprint)
            .ToList();
    }

    public async Task<SprintSummary> CreateSprintAsync(
        string name,
        string? parentPath = null,
        DateTimeOffset? startDate = null,
        DateTimeOffset? finishDate = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("name is required.");

        if (startDate.HasValue && finishDate.HasValue && finishDate < startDate)
            throw new InvalidOperationException("finishDate must be on or after startDate.");

        var attributes = new Dictionary<string, string>();
        if (startDate.HasValue)
            attributes["startDate"] = startDate.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        if (finishDate.HasValue)
            attributes["finishDate"] = finishDate.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        var payload = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["attributes"] = attributes
        };

        var nodePath = string.IsNullOrWhiteSpace(parentPath)
            ? "_apis/wit/classificationnodes/Iterations"
            : $"_apis/wit/classificationnodes/Iterations/{EncodeClassificationPath(CombinePath(parentPath, name))}";

        using var nodeReq = new HttpRequestMessage(HttpMethod.Post, $"{nodePath}?{ApiVersion}")
        {
            Content = JsonContent(payload)
        };

        var nodeJson = await SendAndReadAsync(nodeReq, ct);
        using var nodeDoc = JsonDocument.Parse(nodeJson);
        var identifier = GetString(nodeDoc.RootElement, "identifier")
            ?? throw new InvalidOperationException("Iteration identifier missing from ADO response.");

        using var teamReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"{TeamSettingsPath}/iterations?{ApiVersion}")
        {
            Content = JsonContent(new { id = identifier })
        };

        var teamJson = await SendAndReadAsync(teamReq, ct);
        using var teamDoc = JsonDocument.Parse(teamJson);
        return MapSprint(teamDoc.RootElement);
    }

    public async Task DeleteSprintAsync(
        string iterationPath,
        int? reclassifyId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(iterationPath))
            throw new InvalidOperationException("iterationPath is required.");

        var reclassify = reclassifyId.HasValue
            ? $"$reclassifyId={reclassifyId.Value}&"
            : string.Empty;
        using var req = new HttpRequestMessage(
            HttpMethod.Delete,
            $"_apis/wit/classificationnodes/Iterations/{EncodeClassificationPath(iterationPath)}?{reclassify}{ApiVersion}");

        await SendAndReadAsync(req, ct);
    }

    public async Task<IReadOnlyList<WorkItemSummary>> ListSprintWorkItemsAsync(
        string sprintId,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(sprintId, out _))
            throw new InvalidOperationException("sprintId must be a valid sprint ID.");

        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"{TeamSettingsPath}/iterations/{Uri.EscapeDataString(sprintId)}/workitems?{ApiVersion}");

        var json = await SendAndReadAsync(req, ct);
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("workItemRelations", out var relations))
            return [];

        var ids = relations.EnumerateArray()
            .SelectMany(relation => new[] { "source", "target" }
                .Where(property => relation.TryGetProperty(property, out var reference) &&
                    reference.ValueKind == JsonValueKind.Object &&
                    reference.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.Number)
                .Select(reference => relation.GetProperty(reference).GetProperty("id").GetInt32()))
            .Distinct()
            .ToArray();

        return await GetWorkItemSummariesAsync(ids, ct);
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

        if (!string.IsNullOrWhiteSpace(filter.IterationPath))
            clauses.Add($"[System.IterationPath] UNDER '{EscapeWiql(filter.IterationPath)}'");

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

        return await GetWorkItemSummariesAsync(ids, ct);
    }

    private async Task<IReadOnlyList<WorkItemSummary>> GetWorkItemSummariesAsync(
        IEnumerable<int> ids,
        CancellationToken ct)
    {
        var itemIds = ids.Distinct().ToArray();
        if (itemIds.Length == 0)
            return [];

        var fields = "System.Id,System.WorkItemType,System.Title,System.State,System.Parent,System.Tags,System.AreaPath,System.IterationPath";
        using var batchReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"_apis/wit/workitems?ids={string.Join(",", itemIds)}&fields={fields}&{ApiVersion}");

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
            IterationPath: GetString(fields, "System.IterationPath"),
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

        if (!string.IsNullOrWhiteSpace(request.IterationPath))
            ops.Add(new { op = "add", path = "/fields/System.IterationPath", value = request.IterationPath });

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

        if (!string.IsNullOrWhiteSpace(request.IterationPath))
            ops.Add(new { op = "add", path = "/fields/System.IterationPath", value = request.IterationPath });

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
            IterationPath: GetString(fields, "System.IterationPath"),
            Url: GetHtmlUrl(item));
    }

    private static SprintSummary MapSprint(JsonElement sprint)
    {
        var attributes = sprint.TryGetProperty("attributes", out var value)
            ? value
            : default;

        return new SprintSummary(
            Id: GetString(sprint, "identifier") ?? GetValueAsString(sprint, "id") ?? string.Empty,
            Name: GetString(sprint, "name") ?? string.Empty,
            Path: GetString(sprint, "path") ?? string.Empty,
            StartDate: GetDateTimeOffset(attributes, "startDate"),
            FinishDate: GetDateTimeOffset(attributes, "finishDate"),
            TimeFrame: GetString(attributes, "timeFrame"),
            Url: GetString(sprint, "url") ?? string.Empty);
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

    private static string? GetValueAsString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) switch
        {
            true when val.ValueKind == JsonValueKind.String => val.GetString(),
            true when val.ValueKind == JsonValueKind.Number => val.ToString(),
            _ => null
        };

    private static string CombinePath(string? parentPath, string name) =>
        string.IsNullOrWhiteSpace(parentPath) ? name : $"{parentPath.TrimEnd('\\', '/') }\\{name}";

    private static string EncodeClassificationPath(string path)
    {
        var segments = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new InvalidOperationException("A valid iteration path is required.");

        return string.Join("/", segments.Select(Uri.EscapeDataString));
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) &&
        val.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(val.GetString(), out var result)
            ? result
            : null;

    private string TeamSettingsPath => $"{Uri.EscapeDataString(_team)}/_apis/work/teamsettings";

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

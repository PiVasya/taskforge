using TaskForge.Database;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskForge.Tasks.Api.Contracts;
using TaskForge.Tasks.Api.Data;
using TaskForge.Tasks.Api.Domain.Sql;
using static TaskForge.Tasks.Api.Services.Access.AssignmentApiAccessService;
using static TaskForge.Tasks.Api.Services.Common.AssignmentApiCommonService;
using static TaskForge.Tasks.Api.Services.Mapping.AssignmentApiMappingService;
using static TaskForge.Tasks.Api.Services.Results.AssignmentApiResultsService;

namespace TaskForge.Tasks.Api.Services.Access;

internal static class CourseMapProgressionService
{
    internal const string AccessModeAfterPrerequisites = "after-prerequisites";
    internal const string AccessModeSequential = "sequential";

    private enum EffectTransition
    {
        Inherit,
        Start,
        Stop
    }

    internal sealed record Evaluation(
        Guid RootCourseId,
        Guid RequestedCourseId,
        int Version,
        HashSet<Guid> RequestedSubtreeCourseIds,
        HashSet<Guid> VisibleCourseIds,
        HashSet<Guid> VisibleAssignmentIds,
        HashSet<Guid> SolvedAssignmentIds,
        JsonElement? LearningDocument,
        DateTimeOffset? UpdatedAt,
        Guid? UpdatedBy);

    private sealed record MapNode(string Id, string Type, Guid? EntityId, double X, double Y, JsonElement? Settings);
    private sealed record MapEdge(string Id, string Source, string Target, EffectTransition HiddenEffect, EffectTransition SequentialEffect, JsonElement? Settings);
    private sealed record TraversalState(string NodeId, bool Hidden, bool Sequential);
    private sealed record BlockedSequentialEdge(MapEdge Edge, string SourceNodeId, string TargetNodeId);
    internal sealed record AssignmentProgressionRow(
        Guid Id,
        Guid CourseId,
        string Title,
        string Type,
        string Language,
        string? Tags,
        string? Description,
        bool IsVisible,
        int Sort);

    internal static async Task<Evaluation?> LoadEvaluationAsync(
        Guid requestedCourseId,
        Guid userId,
        TasksDbContext db,
        IHttpClientFactory clients,
        IConfiguration cfg,
        CancellationToken ct,
        bool bypassStudentVisibility = false, bool displayOnly = false)
    {
        if (requestedCourseId == Guid.Empty || userId == Guid.Empty) return null;

        TaskForgeDebugTrace.Map("LOAD_BEGIN",
            ("service", "tasks-api"),
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("bypassStudentVisibility", bypassStudentVisibility));

        // Always resolve the map first. User access is evaluated in one batch for the
        // complete root tree below, so a separate access request for the requested
        // course here would only duplicate an internal HTTP + DB round trip.
        // The map endpoint returns the real root even when
        // no map has been saved yet. Starting progression from requestedCourseId would
        // allow a direct URL to bypass a gate that lives higher in the course graph.
        var map = await GetInternalAsync<CourseMapInternalResponse>(
            clients,
            cfg,
            ServiceUrl(cfg, "EducationApi", "http://education-api:8080"),
            $"/api/internal/courses/{requestedCourseId:D}/map{(displayOnly ? "?displayOnly=true" : "")}",
            ct);
        if (map == null || map.RootCourseId == Guid.Empty)
        {
            TaskForgeDebugTrace.Map("LOAD_MAP_MISS", ("user", userId), ("requestedCourse", requestedCourseId));
            return null;
        }
        TaskForgeDebugTrace.Map("LOAD_MAP",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("rootCourse", map.RootCourseId),
            ("version", map.Version),
            ("hasDocument", map.Document.HasValue),
            ("documentHash", map.Document.HasValue ? TaskForgeDebugTrace.Fingerprint(map.Document.Value.GetRawText()) : "none"),
            ("updatedAt", map.UpdatedAt),
            ("updatedBy", map.UpdatedBy));

        var tree = await GetInternalAsync<CourseTreeResponse>(
            clients,
            cfg,
            ServiceUrl(cfg, "EducationApi", "http://education-api:8080"),
            $"/api/internal/courses/{map.RootCourseId:D}/tree{(displayOnly ? "?displayOnly=true" : "")}",
            ct);
        if (tree == null || tree.CourseIds.Length == 0 || tree.Courses.All(x => x.Id != requestedCourseId))
        {
            TaskForgeDebugTrace.Map("LOAD_TREE_MISS",
                ("user", userId),
                ("requestedCourse", requestedCourseId),
                ("rootCourse", map.RootCourseId),
                ("treeCourses", tree?.CourseIds.Length ?? 0));
            return null;
        }
        TaskForgeDebugTrace.Map("LOAD_TREE",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("rootCourse", map.RootCourseId),
            ("courseCount", tree.CourseIds.Length),
            ("courseIds", TaskForgeDebugTrace.MapList(tree.CourseIds)));

        var allTreeCourseIds = tree.CourseIds.Where(x => x != Guid.Empty).Distinct().Take(5000).ToArray();
        var accessibleCourseIds = bypassStudentVisibility
            ? allTreeCourseIds.ToHashSet()
            : await LoadAccessibleCourseIdsAsync(allTreeCourseIds, userId, clients, cfg, ct, displayOnly: displayOnly);
        TaskForgeDebugTrace.Map("LOAD_ACCESS",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("bypassStudentVisibility", bypassStudentVisibility),
            ("accessibleCount", accessibleCourseIds.Count),
            ("accessibleCourseIds", TaskForgeDebugTrace.MapList(accessibleCourseIds)));
        if (!accessibleCourseIds.Contains(requestedCourseId))
        {
            TaskForgeDebugTrace.Map("LOAD_DENY_COURSE", ("user", userId), ("requestedCourse", requestedCourseId));
            return null;
        }

        var requestedSubtreeCourseIds = BuildSubtreeCourseIds(requestedCourseId, tree.Courses);
        requestedSubtreeCourseIds.IntersectWith(accessibleCourseIds);

        var assignmentRows = await LocalDatabaseRead.ReadAsync(db, cfg, token => db.Assignments.AsNoTracking()
            .Where(x => accessibleCourseIds.Contains(x.CourseId)
                && (bypassStudentVisibility || (x.IsVisible
                    && (x.Type != SqlTaskTypes.SqlTest
                        || db.SqlAssignmentSpecs.Any(spec => spec.AssignmentId == x.Id && spec.PublishedVersionId != null)))))
            .Select(x => new AssignmentProgressionRow(
                x.Id,
                x.CourseId,
                x.Title,
                x.Type,
                x.Language,
                x.Tags,
                x.Description,
                x.IsVisible,
                x.Sort))
            .ToListAsync(token), ct, displayOnly);

        TaskForgeDebugTrace.Map("LOAD_ASSIGNMENTS",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("assignmentCount", assignmentRows.Count),
            ("assignmentIds", TaskForgeDebugTrace.MapList(assignmentRows.Select(x => x.Id))));

        var solvedIds = await LoadSolvedAssignmentIdsAsync(userId, assignmentRows.Select(x => x.Id), db, clients, cfg, ct, displayOnly);
        TaskForgeDebugTrace.Map("LOAD_SOLVED",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("solvedCount", solvedIds.Count),
            ("solvedAssignmentIds", TaskForgeDebugTrace.MapList(solvedIds)));

        if (map.Document is null || map.Document.Value.ValueKind != JsonValueKind.Object)
        {
            TaskForgeDebugTrace.Map("LOAD_NO_DOCUMENT",
                ("user", userId),
                ("requestedCourse", requestedCourseId),
                ("rootCourse", map.RootCourseId),
                ("version", map.Version));
            return new Evaluation(
                map.RootCourseId,
                requestedCourseId,
                map.Version,
                requestedSubtreeCourseIds,
                accessibleCourseIds,
                assignmentRows.Select(x => x.Id).ToHashSet(),
                solvedIds,
                null,
                map.UpdatedAt,
                map.UpdatedBy);
        }

        var evaluation = EvaluateDocument(
            map.RootCourseId,
            requestedCourseId,
            map.Version,
            map.Document.Value,
            tree,
            requestedSubtreeCourseIds,
            accessibleCourseIds,
            assignmentRows,
            solvedIds,
            map.UpdatedAt,
            map.UpdatedBy,
            userId);

        // A course that sits behind an unopened graph branch should behave exactly as
        // absent for a learner. This also prevents direct child-course URLs from being
        // used to jump over an upstream after-prerequisites gate.
        var requestedVisible = evaluation.VisibleCourseIds.Contains(requestedCourseId);
        TaskForgeDebugTrace.Map("LOAD_END",
            ("user", userId),
            ("requestedCourse", requestedCourseId),
            ("rootCourse", evaluation.RootCourseId),
            ("version", evaluation.Version),
            ("requestedVisible", requestedVisible),
            ("visibleCourses", evaluation.VisibleCourseIds.Count),
            ("visibleAssignments", evaluation.VisibleAssignmentIds.Count),
            ("solved", evaluation.SolvedAssignmentIds.Count));
        return requestedVisible ? evaluation : null;
    }

    internal static Evaluation EvaluatePrepared(
        Guid rootCourseId,
        Guid requestedCourseId,
        int version,
        JsonElement document,
        CourseTreeResponse tree,
        HashSet<Guid> accessibleCourseIds,
        List<AssignmentProgressionRow> assignmentRows,
        HashSet<Guid> solvedIds,
        DateTimeOffset? updatedAt,
        Guid? updatedBy,
        Guid? diagnosticUserId = null,
        bool includeLearningDocument = true)
    {
        var requestedSubtreeCourseIds = BuildSubtreeCourseIds(requestedCourseId, tree.Courses);
        requestedSubtreeCourseIds.IntersectWith(accessibleCourseIds);
        return EvaluateDocument(
            rootCourseId,
            requestedCourseId,
            version,
            document,
            tree,
            requestedSubtreeCourseIds,
            accessibleCourseIds,
            assignmentRows,
            solvedIds,
            updatedAt,
            updatedBy,
            diagnosticUserId,
            includeLearningDocument);
    }

    private static Evaluation EvaluateDocument(
        Guid rootCourseId,
        Guid requestedCourseId,
        int version,
        JsonElement document,
        CourseTreeResponse tree,
        HashSet<Guid> requestedSubtreeCourseIds,
        HashSet<Guid> accessibleCourseIds,
        List<AssignmentProgressionRow> assignmentRows,
        HashSet<Guid> solvedIds,
        DateTimeOffset? updatedAt,
        Guid? updatedBy,
        Guid? diagnosticUserId,
        bool includeLearningDocument = true)
    {
        var assignmentById = assignmentRows.ToDictionary(x => x.Id);
        var courseById = tree.Courses.ToDictionary(x => x.Id);
        var nodes = ParseNodes(document);
        var nodeById = nodes.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var edges = ParseEdges(document, nodeById.Keys.ToHashSet(StringComparer.Ordinal));
        var edgeById = edges.ToDictionary(x => x.Id, StringComparer.Ordinal);
        TaskForgeDebugTrace.Map("EVAL_DOCUMENT_BEGIN",
            ("user", diagnosticUserId),
            ("rootCourse", rootCourseId),
            ("requestedCourse", requestedCourseId),
            ("version", version),
            ("documentHash", TaskForgeDebugTrace.Fingerprint(document.GetRawText())),
            ("parsedNodes", nodes.Count),
            ("parsedEdges", edges.Count),
            ("assignmentRows", assignmentRows.Count),
            ("accessibleCourses", accessibleCourseIds.Count),
            ("solvedCount", solvedIds.Count),
            ("solvedIds", TaskForgeDebugTrace.MapList(solvedIds)));

        bool IsNodeAllowed(MapNode node)
        {
            if (!node.EntityId.HasValue) return false;
            if (string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase))
                return accessibleCourseIds.Contains(node.EntityId.Value) && courseById.ContainsKey(node.EntityId.Value);
            return assignmentById.ContainsKey(node.EntityId.Value);
        }

        var validNodeIds = nodes.Where(IsNodeAllowed).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        edges = edges.Where(x => validNodeIds.Contains(x.Source) && validNodeIds.Contains(x.Target)).ToList();
        edgeById = edges.ToDictionary(x => x.Id, StringComparer.Ordinal);
        TaskForgeDebugTrace.Map("EVAL_FILTER",
            ("user", diagnosticUserId),
            ("rootCourse", rootCourseId),
            ("requestedCourse", requestedCourseId),
            ("validNodes", validNodeIds.Count),
            ("validNodeIds", TaskForgeDebugTrace.MapList(validNodeIds)),
            ("validEdges", edges.Count),
            ("validEdgeIds", TaskForgeDebugTrace.MapList(edges.Select(x => x.Id))));

        var incoming = validNodeIds.ToDictionary(x => x, _ => new List<string>(), StringComparer.Ordinal);
        var outgoing = validNodeIds.ToDictionary(x => x, _ => new List<MapEdge>(), StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            incoming[edge.Target].Add(edge.Source);
            outgoing[edge.Source].Add(edge);
        }

        bool SelfComplete(string nodeId)
        {
            if (!nodeById.TryGetValue(nodeId, out var node)) return false;
            if (string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase)) return true;
            return node.EntityId.HasValue && solvedIds.Contains(node.EntityId.Value);
        }

        var throughComplete = ComputeThroughCompletion(validNodeIds, incoming, SelfComplete);
        var start = nodes.FirstOrDefault(x =>
            string.Equals(x.Type, "course", StringComparison.OrdinalIgnoreCase)
            && x.EntityId == rootCourseId
            && validNodeIds.Contains(x.Id));

        if (start is null)
        {
            TaskForgeDebugTrace.Map("EVAL_NO_START",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version));
            return new Evaluation(
                rootCourseId,
                requestedCourseId,
                version,
                requestedSubtreeCourseIds,
                new HashSet<Guid>(),
                new HashSet<Guid>(),
                solvedIds,
                null,
                updatedAt,
                updatedBy);
        }

        var reachableNodeIds = new HashSet<string>(StringComparer.Ordinal);
        var reachable = new Stack<string>();
        reachable.Push(start.Id);
        while (reachable.Count > 0)
        {
            var nodeId = reachable.Pop();
            if (!reachableNodeIds.Add(nodeId)) continue;
            if (!outgoing.TryGetValue(nodeId, out var reachableEdges)) continue;
            foreach (var edge in reachableEdges)
                reachable.Push(edge.Target);
        }

        TaskForgeDebugTrace.Map("EVAL_REACHABLE",
            ("user", diagnosticUserId),
            ("rootCourse", rootCourseId),
            ("requestedCourse", requestedCourseId),
            ("startNode", start.Id),
            ("reachableCount", reachableNodeIds.Count),
            ("reachableNodeIds", TaskForgeDebugTrace.MapList(reachableNodeIds)));

        foreach (var node in nodes)
        {
            var valid = validNodeIds.Contains(node.Id);
            var incomingRows = valid && incoming.TryGetValue(node.Id, out var incomingSources)
                ? string.Join("|", incomingSources.Select(source => $"{source}:{(throughComplete.GetValueOrDefault(source) ? 1 : 0)}"))
                : "-";
            TaskForgeDebugTrace.Map("NODE_STATE",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version),
                ("node", node.Id),
                ("type", node.Type),
                ("entity", node.EntityId),
                ("title", ResolveNodeTitle(node, assignmentById, courseById)),
                ("valid", valid),
                ("reachable", reachableNodeIds.Contains(node.Id)),
                ("selfComplete", valid && SelfComplete(node.Id)),
                ("throughComplete", valid && throughComplete.GetValueOrDefault(node.Id)),
                ("incoming", incomingRows),
                ("x", node.X),
                ("y", node.Y));
        }

        foreach (var edge in edges)
        {
            var source = nodeById[edge.Source];
            var target = nodeById[edge.Target];
            TaskForgeDebugTrace.Map("EDGE_STATE",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version),
                ("edge", edge.Id),
                ("sourceNode", edge.Source),
                ("sourceEntity", source.EntityId),
                ("sourceTitle", ResolveNodeTitle(source, assignmentById, courseById)),
                ("targetNode", edge.Target),
                ("targetEntity", target.EntityId),
                ("targetTitle", ResolveNodeTitle(target, assignmentById, courseById)),
                ("hiddenEffect", edge.HiddenEffect),
                ("sequentialEffect", edge.SequentialEffect),
                ("sourceThroughComplete", throughComplete.GetValueOrDefault(edge.Source)),
                ("targetThroughComplete", throughComplete.GetValueOrDefault(edge.Target)));
        }

        var visibleNodeIds = new HashSet<string>(StringComparer.Ordinal);
        var visibleEdgeIds = new HashSet<string>(StringComparer.Ordinal);
        var blockedSequentialEdges = new List<BlockedSequentialEdge>();
        var states = new Queue<TraversalState>();
        var seenStates = new HashSet<string>(StringComparer.Ordinal);
        states.Enqueue(new TraversalState(start.Id, false, false));

        while (states.Count > 0)
        {
            var state = states.Dequeue();
            if (!validNodeIds.Contains(state.NodeId)) continue;

            // Only four logical states can reach one node: normal, hidden, sequential,
            // or both. This keeps traversal linear in the graph size with a small
            // constant even when many branches merge.
            var stateKey = $"{state.NodeId}\u001f{(state.Hidden ? 1 : 0)}\u001f{(state.Sequential ? 1 : 0)}";
            if (!seenStates.Add(stateKey))
            {
                TaskForgeDebugTrace.Map("TRAVERSE_SKIP_SEEN",
                    ("user", diagnosticUserId),
                    ("node", state.NodeId),
                    ("hidden", state.Hidden),
                    ("sequential", state.Sequential));
                continue;
            }

            // Full hiding has two distinct phases and they must not be collapsed into one
            // generic "locked" state:
            //   1. prerequisites before the current hidden node are not complete -> leak
            //      absolutely nothing about the continuation, including the node itself;
            //   2. the current hidden node is already legitimately visible, but is not
            //      solved yet -> keep the real target hidden, while an active sequential
            //      mode may safely expose an opaque LOCK placeholder.
            //
            // This gate must run before visibleNodeIds.Add and before the leaf fast-path.
            // Otherwise a hidden merge target (especially a leaf) leaks into the learner
            // graph before all of its incoming prerequisites are complete.
            var hiddenPrerequisitesComplete = !state.Hidden
                || incoming[state.NodeId].All(source => throughComplete.GetValueOrDefault(source));
            if (state.Hidden && !hiddenPrerequisitesComplete)
            {
                TaskForgeDebugTrace.Map("TRAVERSE_BLOCK_HIDDEN_PREREQUISITES",
                    ("user", diagnosticUserId),
                    ("node", state.NodeId),
                    ("entity", nodeById[state.NodeId].EntityId),
                    ("title", ResolveNodeTitle(nodeById[state.NodeId], assignmentById, courseById)),
                    ("incoming", string.Join("|", incoming[state.NodeId].Select(source => $"{source}:{(throughComplete.GetValueOrDefault(source) ? 1 : 0)}"))));
                continue;
            }

            visibleNodeIds.Add(state.NodeId);
            TaskForgeDebugTrace.Map("TRAVERSE_NODE",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("node", state.NodeId),
                ("entity", nodeById[state.NodeId].EntityId),
                ("title", ResolveNodeTitle(nodeById[state.NodeId], assignmentById, courseById)),
                ("hidden", state.Hidden),
                ("sequential", state.Sequential),
                ("visibleNow", true));

            if (!outgoing.TryGetValue(state.NodeId, out var nextEdges))
            {
                TaskForgeDebugTrace.Map("TRAVERSE_LEAF",
                    ("user", diagnosticUserId),
                    ("node", state.NodeId),
                    ("entity", nodeById[state.NodeId].EntityId));
                continue;
            }

            var selfComplete = SelfComplete(state.NodeId);
            var sequentialSourceLocked = state.Sequential && !selfComplete;
            var hiddenCurrentNodeLocked = state.Hidden && !selfComplete;
            if (hiddenCurrentNodeLocked)
            {
                TaskForgeDebugTrace.Map("TRAVERSE_BLOCK_HIDDEN_CURRENT",
                    ("user", diagnosticUserId),
                    ("node", state.NodeId),
                    ("entity", nodeById[state.NodeId].EntityId),
                    ("title", ResolveNodeTitle(nodeById[state.NodeId], assignmentById, courseById)),
                    ("selfComplete", selfComplete),
                    ("sequentialSourceLocked", sequentialSourceLocked));
                if (sequentialSourceLocked)
                {
                    foreach (var edge in nextEdges)
                    {
                        blockedSequentialEdges.Add(new BlockedSequentialEdge(edge, state.NodeId, edge.Target));
                        TaskForgeDebugTrace.Map("EDGE_TO_LOCK",
                            ("user", diagnosticUserId),
                            ("edge", edge.Id),
                            ("sourceNode", state.NodeId),
                            ("targetNode", edge.Target),
                            ("reason", "hidden-current+sequential"));
                    }
                }
                continue;
            }

            foreach (var edge in nextEdges)
            {
                // A hidden section that starts on a merge edge belongs to the merge
                // point, not to one source branch in isolation. Do not reveal any of the
                // incoming START edges until every prerequisite feeding the target is
                // complete. Otherwise a three-way AND merge degrades into an accidental
                // OR: the first solved branch can expose the target while sibling edges
                // remain missing from the learner projection.
                if (edge.HiddenEffect == EffectTransition.Start
                    && !incoming[edge.Target].All(source => throughComplete.GetValueOrDefault(source)))
                {
                    TaskForgeDebugTrace.Map("EDGE_BLOCK_HIDDEN_START",
                        ("user", diagnosticUserId),
                        ("edge", edge.Id),
                        ("sourceNode", state.NodeId),
                        ("sourceEntity", nodeById[state.NodeId].EntityId),
                        ("sourceTitle", ResolveNodeTitle(nodeById[state.NodeId], assignmentById, courseById)),
                        ("targetNode", edge.Target),
                        ("targetEntity", nodeById[edge.Target].EntityId),
                        ("targetTitle", ResolveNodeTitle(nodeById[edge.Target], assignmentById, courseById)),
                        ("sourceThroughComplete", throughComplete.GetValueOrDefault(state.NodeId)),
                        ("targetIncoming", string.Join("|", incoming[edge.Target].Select(source => $"{source}:{(throughComplete.GetValueOrDefault(source) ? 1 : 0)}"))));
                    continue;
                }

                if (sequentialSourceLocked)
                {
                    // Starting a brand-new hidden section still reveals nothing before its
                    // gate opens. When hiding is already active, the branch itself is no
                    // longer secret; the opaque sequential placeholder is emitted above.
                    if (edge.HiddenEffect != EffectTransition.Start)
                    {
                        blockedSequentialEdges.Add(new BlockedSequentialEdge(edge, state.NodeId, edge.Target));
                        TaskForgeDebugTrace.Map("EDGE_TO_LOCK", ("user", diagnosticUserId), ("edge", edge.Id), ("sourceNode", state.NodeId), ("targetNode", edge.Target), ("reason", "sequential-source-unsolved"));
                    }
                    else
                    {
                        TaskForgeDebugTrace.Map("EDGE_BLOCK_SEQUENTIAL_HIDDEN_START", ("user", diagnosticUserId), ("edge", edge.Id), ("sourceNode", state.NodeId), ("targetNode", edge.Target));
                    }
                    continue;
                }

                visibleEdgeIds.Add(edge.Id);
                var nextHidden = ApplyEffect(state.Hidden, edge.HiddenEffect);
                var nextSequential = ApplyEffect(state.Sequential, edge.SequentialEffect);
                TaskForgeDebugTrace.Map("EDGE_VISIBLE_ENQUEUE",
                    ("user", diagnosticUserId),
                    ("edge", edge.Id),
                    ("sourceNode", state.NodeId),
                    ("targetNode", edge.Target),
                    ("hiddenEffect", edge.HiddenEffect),
                    ("sequentialEffect", edge.SequentialEffect),
                    ("nextHidden", nextHidden),
                    ("nextSequential", nextSequential));
                states.Enqueue(new TraversalState(edge.Target, nextHidden, nextSequential));
            }
        }

        var visibleAssignments = visibleNodeIds
            .Select(id => nodeById[id])
            .Where(node => !string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase) && node.EntityId.HasValue)
            .Select(node => node.EntityId!.Value)
            .Where(assignmentById.ContainsKey)
            .ToHashSet();

        var visibleCourses = visibleNodeIds
            .Select(id => nodeById[id])
            .Where(node => string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase) && node.EntityId.HasValue)
            .Select(node => node.EntityId!.Value)
            .Where(accessibleCourseIds.Contains)
            .ToHashSet();

        if (!includeLearningDocument)
        {
            TaskForgeDebugTrace.Map("EVAL_ACCESS_END",
                ("user", diagnosticUserId), ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId), ("version", version),
                ("visibleAssignmentCount", visibleAssignments.Count), ("visibleCourseCount", visibleCourses.Count));
            return new Evaluation(rootCourseId, requestedCourseId, version, requestedSubtreeCourseIds,
                visibleCourses, visibleAssignments, solvedIds, null, updatedAt, updatedBy);
        }

        var outputNodes = new List<object>();
        if (document.TryGetProperty("nodes", out var sourceNodes) && sourceNodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var nodeElement in sourceNodes.EnumerateArray())
            {
                var id = nodeElement.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || !visibleNodeIds.Contains(id)) continue;
                var parsed = nodeById[id];
                outputNodes.Add(new
                {
                    id = parsed.Id,
                    type = parsed.Type,
                    entityId = parsed.EntityId?.ToString("D"),
                    position = new { x = parsed.X, y = parsed.Y },
                    settings = parsed.Settings
                });
            }
        }

        var outputEdges = new List<object>();
        if (document.TryGetProperty("edges", out var sourceEdges) && sourceEdges.ValueKind == JsonValueKind.Array)
        {
            foreach (var edgeElement in sourceEdges.EnumerateArray())
            {
                var id = edgeElement.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || !visibleEdgeIds.Contains(id) || !edgeById.TryGetValue(id, out var edge)) continue;
                if (!visibleNodeIds.Contains(edge.Source) || !visibleNodeIds.Contains(edge.Target)) continue;
                outputEdges.Add(new
                {
                    id = edge.Id,
                    source = edge.Source,
                    sourceHandle = "out",
                    target = edge.Target,
                    targetHandle = "in",
                    settings = edge.Settings
                });
            }
        }

        AppendSequentialLocks(
            blockedSequentialEdges,
            visibleNodeIds,
            nodeById,
            assignmentById,
            courseById,
            outputNodes,
            outputEdges,
            diagnosticUserId,
            rootCourseId,
            requestedCourseId,
            version);

        var courseProgress = BuildCourseProgress(
            nodes,
            reachableNodeIds,
            visibleNodeIds,
            assignmentById,
            courseById,
            accessibleCourseIds,
            solvedIds);
        var viewport = document.TryGetProperty("viewport", out var viewportElement) && viewportElement.ValueKind == JsonValueKind.Object
            ? viewportElement.Clone()
            : JsonSerializer.SerializeToElement(new { x = 0, y = 0, zoom = 1 });
        var learningDocument = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1,
            courseProgressVersion = 1,
            courseProgress,
            viewport,
            nodes = outputNodes,
            edges = outputEdges
        });

        foreach (var node in nodes)
        {
            TaskForgeDebugTrace.Map("NODE_FINAL",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version),
                ("node", node.Id),
                ("entity", node.EntityId),
                ("title", ResolveNodeTitle(node, assignmentById, courseById)),
                ("visible", visibleNodeIds.Contains(node.Id)));
        }
        foreach (var edge in edges)
        {
            var included = visibleEdgeIds.Contains(edge.Id)
                && visibleNodeIds.Contains(edge.Source)
                && visibleNodeIds.Contains(edge.Target);
            TaskForgeDebugTrace.Map("EDGE_FINAL",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version),
                ("edge", edge.Id),
                ("sourceNode", edge.Source),
                ("sourceEntity", nodeById[edge.Source].EntityId),
                ("targetNode", edge.Target),
                ("targetEntity", nodeById[edge.Target].EntityId),
                ("hiddenEffect", edge.HiddenEffect),
                ("sequentialEffect", edge.SequentialEffect),
                ("visibleEdgeSet", visibleEdgeIds.Contains(edge.Id)),
                ("sourceVisible", visibleNodeIds.Contains(edge.Source)),
                ("targetVisible", visibleNodeIds.Contains(edge.Target)),
                ("included", included));
        }
        TaskForgeDebugTrace.Map("EVAL_DOCUMENT_END",
            ("user", diagnosticUserId),
            ("rootCourse", rootCourseId),
            ("requestedCourse", requestedCourseId),
            ("version", version),
            ("visibleNodeCount", visibleNodeIds.Count),
            ("visibleNodeIds", TaskForgeDebugTrace.MapList(visibleNodeIds)),
            ("visibleEdgeCount", outputEdges.Count),
            ("visibleAssignmentCount", visibleAssignments.Count),
            ("visibleAssignmentIds", TaskForgeDebugTrace.MapList(visibleAssignments)),
            ("visibleCourseCount", visibleCourses.Count),
            ("learningDocumentHash", TaskForgeDebugTrace.Fingerprint(learningDocument.GetRawText())));

        return new Evaluation(
            rootCourseId,
            requestedCourseId,
            version,
            requestedSubtreeCourseIds,
            visibleCourses,
            visibleAssignments,
            solvedIds,
            learningDocument,
            updatedAt,
            updatedBy);
    }

    private static Dictionary<string, object> BuildCourseProgress(
        IReadOnlyCollection<MapNode> nodes,
        HashSet<string> reachableNodeIds,
        HashSet<string> visibleNodeIds,
        Dictionary<Guid, AssignmentProgressionRow> assignments,
        Dictionary<Guid, CourseTreeCourseDto> courses,
        HashSet<Guid> accessibleCourseIds,
        HashSet<Guid> solvedIds)
    {
        var directTotals = accessibleCourseIds.ToDictionary(id => id, _ => 0);
        var directSolved = accessibleCourseIds.ToDictionary(id => id, _ => 0);
        var placedAssignmentIds = nodes
            .Where(node => reachableNodeIds.Contains(node.Id))
            .Where(node => !string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase))
            .Where(node => node.EntityId.HasValue && assignments.ContainsKey(node.EntityId.Value))
            .Select(node => node.EntityId!.Value)
            .Distinct()
            .ToArray();

        foreach (var assignmentId in placedAssignmentIds)
        {
            var assignment = assignments[assignmentId];
            if (!accessibleCourseIds.Contains(assignment.CourseId)) continue;
            directTotals[assignment.CourseId] = directTotals.GetValueOrDefault(assignment.CourseId) + 1;
            if (solvedIds.Contains(assignmentId))
                directSolved[assignment.CourseId] = directSolved.GetValueOrDefault(assignment.CourseId) + 1;
        }

        var remainingChildren = accessibleCourseIds.ToDictionary(id => id, _ => 0);
        foreach (var courseId in accessibleCourseIds)
        {
            if (!courses.TryGetValue(courseId, out var course)
                || !course.ParentCourseId.HasValue
                || !accessibleCourseIds.Contains(course.ParentCourseId.Value))
            {
                continue;
            }

            remainingChildren[course.ParentCourseId.Value]++;
        }

        var totals = directTotals.ToDictionary(x => x.Key, x => x.Value);
        var solved = directSolved.ToDictionary(x => x.Key, x => x.Value);
        var leaves = new Queue<Guid>(remainingChildren.Where(x => x.Value == 0).Select(x => x.Key));
        var processed = new HashSet<Guid>();
        while (leaves.Count > 0)
        {
            var courseId = leaves.Dequeue();
            if (!processed.Add(courseId)) continue;
            if (!courses.TryGetValue(courseId, out var course)
                || !course.ParentCourseId.HasValue
                || !accessibleCourseIds.Contains(course.ParentCourseId.Value))
            {
                continue;
            }

            var parentId = course.ParentCourseId.Value;
            totals[parentId] = totals.GetValueOrDefault(parentId) + totals.GetValueOrDefault(courseId);
            solved[parentId] = solved.GetValueOrDefault(parentId) + solved.GetValueOrDefault(courseId);
            remainingChildren[parentId]--;
            if (remainingChildren[parentId] == 0) leaves.Enqueue(parentId);
        }

        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!visibleNodeIds.Contains(node.Id)
                || !string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase)
                || !node.EntityId.HasValue
                || !accessibleCourseIds.Contains(node.EntityId.Value))
            {
                continue;
            }

            var total = System.Math.Max(0, totals.GetValueOrDefault(node.EntityId.Value));
            var completed = System.Math.Clamp(solved.GetValueOrDefault(node.EntityId.Value), 0, total);
            result[node.Id] = new
            {
                total,
                solved = completed,
                percent = total > 0 ? (int)System.Math.Round(completed * 100d / total) : 0
            };
        }

        return result;
    }

    private static void AppendSequentialLocks(
        List<BlockedSequentialEdge> blockedEdges,
        HashSet<string> visibleNodeIds,
        Dictionary<string, MapNode> nodeById,
        Dictionary<Guid, AssignmentProgressionRow> assignments,
        Dictionary<Guid, CourseTreeCourseDto> courses,
        List<object> outputNodes,
        List<object> outputEdges,
        Guid? diagnosticUserId,
        Guid rootCourseId,
        Guid requestedCourseId,
        int version)
    {
        // If another route already exposed the target, a lock would be misleading.
        var trulyBlocked = blockedEdges
            .Where(x => !visibleNodeIds.Contains(x.TargetNodeId))
            .Where(x => visibleNodeIds.Contains(x.SourceNodeId))
            .Where(x => nodeById.ContainsKey(x.TargetNodeId))
            .GroupBy(x => x.TargetNodeId, StringComparer.Ordinal)
            .ToList();

        foreach (var group in trulyBlocked)
        {
            var target = nodeById[group.Key];
            var rows = group.ToList();
            var sourceTitles = rows
                .Select(x => nodeById.TryGetValue(x.SourceNodeId, out var source) ? ResolveNodeTitle(source, assignments, courses) : string.Empty)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();

            string requirement;
            if (rows.Count == 1)
            {
                requirement = sourceTitles.Length == 1
                    ? $"Решите «{sourceTitles[0]}», чтобы открыть следующее задание."
                    : "Решите текущее задание, чтобы открыть продолжение.";
            }
            else if (sourceTitles.Length > 0)
            {
                requirement = $"Решите одно из предыдущих заданий ({string.Join(", ", sourceTitles.Select(x => $"«{x}»"))}), чтобы открыть продолжение.";
            }
            else
            {
                requirement = "Решите одно из предыдущих заданий, чтобы открыть продолжение.";
            }

            var lockId = CreateOpaqueId("locked", group.Key);
            TaskForgeDebugTrace.Map("LOCK_CREATE",
                ("user", diagnosticUserId),
                ("rootCourse", rootCourseId),
                ("requestedCourse", requestedCourseId),
                ("version", version),
                ("lockNode", lockId),
                ("hiddenTargetNode", group.Key),
                ("hiddenTargetEntity", target.EntityId),
                ("hiddenTargetTitle", ResolveNodeTitle(target, assignments, courses)),
                ("blockedSourceNodes", TaskForgeDebugTrace.MapList(rows.Select(x => x.SourceNodeId))),
                ("blockedEdgeIds", TaskForgeDebugTrace.MapList(rows.Select(x => x.Edge.Id))),
                ("requirement", requirement));
            outputNodes.Add(new
            {
                id = lockId,
                type = "locked",
                position = new { x = target.X, y = target.Y },
                settings = new
                {
                    title = "Продолжение закрыто",
                    requirement
                }
            });

            foreach (var row in rows)
            {
                var lockEdgeId = CreateOpaqueId("locked-edge", $"{row.Edge.Id}\u001f{row.SourceNodeId}\u001f{row.TargetNodeId}");
                TaskForgeDebugTrace.Map("LOCK_EDGE_CREATE",
                    ("user", diagnosticUserId),
                    ("lockEdge", lockEdgeId),
                    ("originalEdge", row.Edge.Id),
                    ("sourceNode", row.SourceNodeId),
                    ("hiddenTargetNode", row.TargetNodeId),
                    ("lockNode", lockId));
                outputEdges.Add(new
                {
                    id = lockEdgeId,
                    source = row.SourceNodeId,
                    sourceHandle = "out",
                    target = lockId,
                    targetHandle = "in",
                    settings = new { synthetic = true }
                });
            }
        }
    }

    private static string CreateOpaqueId(string prefix, string value)
    {
        // Stored node and edge ids often contain assignment GUIDs. Never expose
        // those identifiers through synthetic learner placeholders. A stable hash
        // keeps ReactFlow ids deterministic without leaking the hidden entity.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"{prefix}:{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}";
    }

    private static HashSet<Guid> BuildSubtreeCourseIds(Guid rootCourseId, IReadOnlyCollection<CourseTreeCourseDto> courses)
    {
        var children = courses
            .Where(x => x.ParentCourseId.HasValue)
            .GroupBy(x => x.ParentCourseId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToArray());
        var result = new HashSet<Guid>();
        var pending = new Stack<Guid>();
        pending.Push(rootCourseId);
        while (pending.Count > 0)
        {
            var id = pending.Pop();
            if (!result.Add(id)) continue;
            if (!children.TryGetValue(id, out var childIds)) continue;
            foreach (var childId in childIds) pending.Push(childId);
        }
        return result;
    }

    private static Dictionary<string, bool> ComputeThroughCompletion(
        HashSet<string> nodeIds,
        Dictionary<string, List<string>> incoming,
        Func<string, bool> selfComplete)
    {
        var indegree = nodeIds.ToDictionary(id => id, id => incoming.GetValueOrDefault(id)?.Count ?? 0, StringComparer.Ordinal);
        var queue = new Queue<string>(indegree.Where(x => x.Value == 0).Select(x => x.Key));
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        var outgoingIds = nodeIds.ToDictionary(x => x, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (target, sources) in incoming)
        {
            foreach (var source in sources)
            {
                if (outgoingIds.TryGetValue(source, out var list)) list.Add(target);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var prerequisitesComplete = incoming[current].All(source => result.GetValueOrDefault(source));
            result[current] = prerequisitesComplete && selfComplete(current);
            foreach (var target in outgoingIds[current])
            {
                indegree[target]--;
                if (indegree[target] == 0) queue.Enqueue(target);
            }
        }

        foreach (var id in nodeIds)
        {
            if (!result.ContainsKey(id)) result[id] = false;
        }
        return result;
    }

    private static List<MapNode> ParseNodes(JsonElement document)
    {
        var result = new List<MapNode>();
        if (!document.TryGetProperty("nodes", out var nodesElement) || nodesElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var node in nodesElement.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            var id = node.TryGetProperty("id", out var idElement) ? idElement.GetString()?.Trim() : null;
            var type = node.TryGetProperty("type", out var typeElement) ? typeElement.GetString()?.Trim() : null;
            Guid? entityId = null;
            if (node.TryGetProperty("entityId", out var entityElement) && entityElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(entityElement.GetString(), out var parsedEntity))
            {
                entityId = parsedEntity;
            }

            var x = 0d;
            var y = 0d;
            if (node.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.Object)
            {
                if (position.TryGetProperty("x", out var xElement) && xElement.TryGetDouble(out var px)) x = px;
                if (position.TryGetProperty("y", out var yElement) && yElement.TryGetDouble(out var py)) y = py;
            }

            JsonElement? settings = null;
            if (node.TryGetProperty("settings", out var settingsElement) && settingsElement.ValueKind == JsonValueKind.Object)
                settings = settingsElement.Clone();

            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(type))
                result.Add(new MapNode(id, type, entityId, x, y, settings));
        }
        return result;
    }

    private static List<MapEdge> ParseEdges(JsonElement document, HashSet<string> knownNodeIds)
    {
        var result = new List<MapEdge>();
        if (!document.TryGetProperty("edges", out var edgesElement) || edgesElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var edge in edgesElement.EnumerateArray())
        {
            if (edge.ValueKind != JsonValueKind.Object) continue;
            var id = edge.TryGetProperty("id", out var idElement) ? idElement.GetString()?.Trim() : null;
            var source = edge.TryGetProperty("source", out var sourceElement) ? sourceElement.GetString()?.Trim() : null;
            var target = edge.TryGetProperty("target", out var targetElement) ? targetElement.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) continue;
            if (!knownNodeIds.Contains(source) || !knownNodeIds.Contains(target)) continue;

            var legacyHiddenStart = false;
            var legacySequentialStart = false;
            var hiddenEffect = EffectTransition.Inherit;
            var sequentialEffect = EffectTransition.Inherit;
            JsonElement? settings = null;
            if (edge.TryGetProperty("settings", out var settingsElement) && settingsElement.ValueKind == JsonValueKind.Object)
            {
                settings = settingsElement.Clone();

                // Backward compatibility with maps saved by the first two progression
                // implementations. Legacy booleans become a START transition. As soon as
                // an editor touches the edge, the frontend rewrites it to the explicit
                // start/stop/inherit model.
                if (settingsElement.TryGetProperty("accessMode", out var modeElement) && modeElement.ValueKind == JsonValueKind.String)
                {
                    var candidate = modeElement.GetString()?.Trim().ToLowerInvariant();
                    legacyHiddenStart = string.Equals(candidate, AccessModeAfterPrerequisites, StringComparison.Ordinal);
                    legacySequentialStart = string.Equals(candidate, AccessModeSequential, StringComparison.Ordinal);
                }

                if (settingsElement.TryGetProperty("gateUntilPrerequisites", out var gateElement)
                    && (gateElement.ValueKind == JsonValueKind.True || gateElement.ValueKind == JsonValueKind.False))
                {
                    legacyHiddenStart = gateElement.GetBoolean();
                }
                if (settingsElement.TryGetProperty("sequentialReveal", out var sequentialElement)
                    && (sequentialElement.ValueKind == JsonValueKind.True || sequentialElement.ValueKind == JsonValueKind.False))
                {
                    legacySequentialStart = sequentialElement.GetBoolean();
                }

                hiddenEffect = ParseEffectTransition(settingsElement, "hiddenEffect", legacyHiddenStart);
                sequentialEffect = ParseEffectTransition(settingsElement, "sequentialEffect", legacySequentialStart);
            }
            else
            {
                hiddenEffect = legacyHiddenStart ? EffectTransition.Start : EffectTransition.Inherit;
                sequentialEffect = legacySequentialStart ? EffectTransition.Start : EffectTransition.Inherit;
            }
            result.Add(new MapEdge(id, source, target, hiddenEffect, sequentialEffect, settings));
        }
        return result;
    }

    private static EffectTransition ParseEffectTransition(JsonElement settings, string propertyName, bool legacyStart)
    {
        if (settings.TryGetProperty(propertyName, out var element) && element.ValueKind == JsonValueKind.String)
        {
            return element.GetString()?.Trim().ToLowerInvariant() switch
            {
                "start" => EffectTransition.Start,
                "stop" => EffectTransition.Stop,
                _ => EffectTransition.Inherit
            };
        }
        return legacyStart ? EffectTransition.Start : EffectTransition.Inherit;
    }

    private static bool ApplyEffect(bool current, EffectTransition transition)
        => transition switch
        {
            EffectTransition.Start => true,
            EffectTransition.Stop => false,
            _ => current
        };

    private static string ResolveNodeTitle(
        MapNode node,
        Dictionary<Guid, AssignmentProgressionRow> assignments,
        Dictionary<Guid, CourseTreeCourseDto> courses)
    {
        if (!node.EntityId.HasValue) return string.Empty;
        if (string.Equals(node.Type, "course", StringComparison.OrdinalIgnoreCase))
            return courses.TryGetValue(node.EntityId.Value, out var course) ? course.Title : string.Empty;
        return assignments.TryGetValue(node.EntityId.Value, out var assignment) ? assignment.Title : string.Empty;
    }
}

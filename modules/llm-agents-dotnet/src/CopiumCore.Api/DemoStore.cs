using System.Diagnostics;
using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

namespace CopiumCore.Api;

public sealed record DemoSession(string SessionId, string AgentId);
public sealed record RunView(string RunId, string Status, RunResult? Result, string? ErrorCode);

public sealed class RunEntry(string id, RunCreate request, AgentDefinition agent)
{
    public string Id { get; } = id;
    public RunCreate Request { get; } = request;
    public AgentDefinition Agent { get; } = agent;
    public string Status { get; set; } = "queued";
    public RunResult? Result { get; set; }
    public string? ErrorCode { get; set; }
    public DateTimeOffset? Deadline { get; } = request.TimeoutMs is > 0
        ? DateTimeOffset.UtcNow.AddMilliseconds(request.TimeoutMs.Value)
        : null;
}

public sealed class DemoStore
{
    private readonly ILogger<DemoStore> logger;
    private readonly object gate = new();
    private readonly Dictionary<string, AgentDefinition> agents = [];
    private readonly HashSet<string> archivedAgents = [];
    private readonly Dictionary<string, DemoSession> sessions = [];
    private readonly Dictionary<string, RunEntry> runs = [];
    private readonly Dictionary<string, RunEntry> keys = [];
    private readonly Dictionary<string, CancellationTokenSource> cancellations = [];
    private readonly Dictionary<string, ProposalView> proposals = [];
    private readonly IAgentRepository? agentRepository;

    public DemoStore(ILogger<DemoStore> logger, IAgentRepository? agentRepository = null)
    {
        this.logger = logger;
        this.agentRepository = agentRepository;
        if (agentRepository is not null)
            foreach (var stored in agentRepository.Load())
            {
                agents[stored.Definition.Id] = stored.Definition;
                if (stored.Archived) archivedAgents.Add(stored.Definition.Id);
            }
    }

    public AgentDefinition AddAgent(AgentCreate request)
    {
        var agent = new AgentDefinition(Guid.NewGuid().ToString("N"), "1", request.Name, request.Purpose,
            request.ModelProfile, request.SystemInstruction, request.ToolAllowlist, request.MemoryPolicy.Clone(), request.AccessPolicy.Clone(), request.Enabled);
        lock (gate) agents.Add(agent.Id, agent);
        agentRepository?.Save(agent, false);
        return agent;
    }

    public AgentDefinition[] GetAgents() { lock (gate) return agents.Values.Where(agent => !archivedAgents.Contains(agent.Id)).ToArray(); }
    public AgentDefinition? GetAgent(string id) { lock (gate) return archivedAgents.Contains(id) ? null : agents.GetValueOrDefault(id); }

    public (AgentDefinition? Agent, string? Error) UpdateAgent(string id, string version, AgentUpdate request)
    {
        lock (gate)
        {
            if (!agents.TryGetValue(id, out var current) || archivedAgents.Contains(id)) return (null, "NOT_FOUND");
            if (!string.Equals(current.Version, version, StringComparison.Ordinal)) return (null, "VERSION_CONFLICT");
            var updated = new AgentDefinition(current.Id, (int.Parse(current.Version) + 1).ToString(), request.Name,
                request.Purpose, request.ModelProfile, request.SystemInstruction, request.ToolAllowlist,
                request.MemoryPolicy.Clone(), request.AccessPolicy.Clone(), request.Enabled);
            agents[id] = updated;
            agentRepository?.Save(updated, false);
            return (updated, null);
        }
    }

    public bool ArchiveAgent(string id, string version, out string error)
    {
        lock (gate)
        {
            error = "";
            if (!agents.TryGetValue(id, out var current) || archivedAgents.Contains(id)) { error = "NOT_FOUND"; return false; }
            if (!string.Equals(current.Version, version, StringComparison.Ordinal)) { error = "VERSION_CONFLICT"; return false; }
            agents[id] = current with { Version = (int.Parse(current.Version) + 1).ToString(), Enabled = false };
            archivedAgents.Add(id);
            agentRepository?.Save(agents[id], true);
            return true;
        }
    }

    public DemoSession? AddSession(string agentId)
    {
        lock (gate)
        {
            if (!agents.TryGetValue(agentId, out var agent) || !agent.Enabled) return null;
            var session = new DemoSession(Guid.NewGuid().ToString("N"), agentId);
            sessions.Add(session.SessionId, session);
            return session;
        }
    }

    public (RunEntry? Entry, string? Error, bool Created) Accept(string key, RunCreate request)
    {
        lock (gate)
        {
            if (!sessions.TryGetValue(request.SessionId, out var session) || session.AgentId != request.AgentId ||
                !agents.TryGetValue(request.AgentId, out var agent) || !agent.Enabled) return (null, "NOT_FOUND", false);
            if (keys.TryGetValue(key, out var existing))
                return existing.Request == request ? (existing, null, false) : (null, "IDEMPOTENCY_CONFLICT", false);
            if (runs.Values.Any(r => r.Request.SessionId == request.SessionId && r.Status is "queued" or "running"))
                return (null, "SESSION_BUSY", false);
            var entry = new RunEntry(Guid.NewGuid().ToString("N"), request, agent);
            runs.Add(entry.Id, entry);
            keys.Add(key, entry);
            return (entry, null, true);
        }
    }

    public RunView? GetRun(string id)
    {
        lock (gate) return runs.TryGetValue(id, out var run) ? new(run.Id, run.Status, run.Result, run.ErrorCode) : null;
    }

    public ProposalView? GetProposal(string id)
    {
        lock (gate) return proposals.GetValueOrDefault(id);
    }

    public bool Cancel(string id)
    {
        lock (gate)
        {
            if (!runs.TryGetValue(id, out var run) || run.Status is not ("queued" or "running")) return false;
            if (!cancellations.TryGetValue(id, out var cancellation)) return false;
            cancellation.Cancel();
            return true;
        }
    }

    public CancellationToken RegisterCancellation(string id, CancellationToken lifetime)
    {
        lock (gate)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            if (runs.TryGetValue(id, out var run) && run.Deadline is { } deadline)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                cancellation.CancelAfter(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining);
            }
            cancellations[id] = cancellation;
            return cancellation.Token;
        }
    }

    private static bool ValidSource(SourceRef? source) => source is not null &&
        !string.IsNullOrWhiteSpace(source.ObjectId) && !string.IsNullOrWhiteSpace(source.Version);

    public async Task ExecuteAsync(RunEntry run, IAgentExecutor executor, CancellationToken cancellationToken, IReviewStore? reviewStore = null, IRunStore? runStore = null, MetagraphStorageClient? storage = null)
    {
        using var activity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.run", ActivityKind.Internal);
        activity?.SetTag("run.id", run.Id);
        activity?.SetTag("agent.id", run.Request.AgentId);
        activity?.SetTag("session.id", run.Request.SessionId);
        activity?.SetTag("task.id", run.Request.TaskId);
        try
        {
            lock (gate) run.Status = "running";
            if (runStore is not null) await runStore.SaveRunAsync(run, CancellationToken.None);
            using var executionActivity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.agent.execute", ActivityKind.Internal);
            executionActivity?.SetTag("run.id", run.Id);
            var result = await executor.ExecuteAsync(new(run.Id, "demo-user", run.Request.SessionId, run.Request.TaskId, run.Request.Input, run.Agent), cancellationToken);
            if (result is null || result.Evidence is null || result.Proposals is null || result.Summary is null ||
                result.Outcome is not ("answered" or "insufficientEvidence" or "proposalCreated") ||
                (result.Outcome == "proposalCreated") != (result.Proposals.Length > 0) ||
                result.Evidence.Any(e => !ValidSource(e)) ||
                result.Proposals.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.TargetObjectId) ||
                    string.IsNullOrWhiteSpace(p.Field) || string.IsNullOrWhiteSpace(p.Reason) ||
                    p.Before.ValueKind == System.Text.Json.JsonValueKind.Undefined || p.After.ValueKind == System.Text.Json.JsonValueKind.Undefined ||
                    p.Evidence is null || p.Evidence.Length == 0 || p.Evidence.Any(e => !ValidSource(e) || !result.Evidence.Contains(e))) ||
                result.Proposals.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != result.Proposals.Length)
                throw new InvalidOperationException("Invalid result");
            ProposalView[] prepared;
            lock (gate)
            {
                if (result.Proposals.Any(p => proposals.ContainsKey(p.Id))) throw new InvalidOperationException("Duplicate proposal");
                prepared = result.Proposals.Select(p => new ProposalView(p.Id, run.Id, "pendingReview", p.TargetObjectId,
                    p.Field, p.Before.Clone(), p.After.Clone(), p.Reason, p.Evidence.ToArray())).ToArray();
                foreach (var proposal in prepared) proposals.Add(proposal.Id, proposal);
                run.Result = new RunResult(result.Outcome, result.Summary, result.Evidence.ToArray(), prepared.Select(p => p.Id).ToArray());
            }
            if (reviewStore is not null)
            {
                foreach (var proposal in prepared)
                {
                    await reviewStore.SaveAsync(proposal, cancellationToken);
                    if (storage is not null)
                    {
                        var head = await storage.GetHeadRevisionAsync(cancellationToken);
                        using var payload = JsonDocument.Parse($"{{\"setAttributes\":{{\"{proposal.Field}\":{{\"dataType\":\"string\",\"value\":{JsonSerializer.Serialize(proposal.After.GetString())}}}}}}}");
                        try
                        {
                            var remote = await storage.CreateProposalAsync(new("copiumcore", head.Revision, proposal.Reason, [new("UpdateElement", proposal.TargetObjectId, payload.RootElement)], run.Request.SessionId), cancellationToken);
                            if (!await reviewStore.AttachRemoteAsync(proposal.Id, remote.ProposalId, head.Revision, remote.Status, cancellationToken))
                                throw new InvalidOperationException("Unable to attach remote proposal.");
                        }
                        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
                        {
                            await reviewStore.MarkReconcilingAsync(proposal.Id, $"create-{proposal.Id}", exception.GetType().Name, CancellationToken.None);
                            throw;
                        }
                    }
                }
            }
            lock (gate) run.Status = "succeeded";
            if (runStore is not null) await runStore.SaveRunAsync(run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate)
            {
                if (run.Deadline is { } deadline && deadline <= DateTimeOffset.UtcNow)
                {
                    run.Status = "timedOut";
                    run.ErrorCode = "RUN_TIMEOUT";
                }
                else
                {
                    run.Status = "cancelled";
                }
            }
            if (runStore is not null) await runStore.SaveRunAsync(run, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run {RunId} failed: {ErrorType}: {Message}", run.Id, ex.GetType().Name, ex.Message);
            lock (gate) { run.Status = "failed"; run.ErrorCode = ex is InvalidDataException ? "INVALID_MODEL_OUTPUT" : "EXECUTION_FAILED"; }
            if (runStore is not null) await runStore.SaveRunAsync(run, CancellationToken.None);
        }
    }
}

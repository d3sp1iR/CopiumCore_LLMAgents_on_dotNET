using CopiumCore.Api;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Graph;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CopiumCore.Infrastructure.GigaChat;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var app = ApiApp.Build(args);
app.Run();

public static class ApiApp
{
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var demo = builder.Configuration.GetValue<bool>("CopiumCore:Demo");
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("CopiumCore.Api"))
            .WithTracing(tracing =>
            {
                tracing.AddSource("CopiumCore", "CopiumCore.MetagraphStorage");
                tracing.AddAspNetCoreInstrumentation();
                tracing.AddHttpClientInstrumentation();
                if (builder.Configuration["OpenTelemetry:OtlpEndpoint"] is { Length: > 0 } endpoint)
                    tracing.AddOtlpExporter(options => options.Endpoint = new Uri(endpoint));
            });
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
            builder.Services.AddSingleton<IAgentRepository, SqliteAgentRepository>();
        if (demo)
            builder.Services.TryAddSingleton<IIdentityContext, HeaderIdentityContext>();
        builder.Services.AddSingleton<DemoStore>();
        if (builder.Configuration["Metagraph:BaseUrl"] is { Length: > 0 } storageUrl)
        {
            builder.Services.AddMetagraphStorage(new Uri(storageUrl, UriKind.Absolute));
            builder.Services.AddSingleton<ISnapshotGraphReader, MetagraphSnapshotGraphReader>();
        }
        if (builder.Configuration["Graph:Url"] is { Length: > 0 } configuredGraphUrl)
        {
            var graphBase = new Uri(configuredGraphUrl.TrimEnd('/') + "/");
            builder.Services.AddSingleton<CopiumCore.Application.Graph.IGraphReader>(_ =>
                new DemoGraphReader(new HttpClient { BaseAddress = graphBase }));
            builder.Services.AddSingleton<IChangeWriter>(_ =>
                new HttpChangeWriter(new HttpClient { BaseAddress = graphBase }));
        }
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
        {
            builder.Services.AddSingleton<SqliteReviewStore>();
            builder.Services.AddSingleton<IReviewStore>(services => services.GetRequiredService<SqliteReviewStore>());
            builder.Services.AddSingleton<SqliteRunStore>();
            builder.Services.AddSingleton<IRunStore>(services => services.GetRequiredService<SqliteRunStore>());
            if (builder.Configuration["EventBus:Url"] is { Length: > 0 } eventBusUrl)
                builder.Services.AddSingleton<IEventSink>(_ => new HttpEventSink(new HttpClient(), new Uri(eventBusUrl, UriKind.Absolute)));
            else
                builder.Services.AddSingleton<IEventSink, LoggingEventSink>();
            builder.Services.AddHostedService<OutboxDispatcher>();
            if (builder.Configuration["Metagraph:BaseUrl"] is { Length: > 0 })
            {
                builder.Services.AddSingleton<StorageEventCursorStore>();
                builder.Services.AddHostedService<StorageEventPoller>();
            }
        }
        if (demo && builder.Configuration.GetValue<bool>("CopiumCore:UseLocalModel"))
        {
            var graphUrl = builder.Configuration["Graph:Url"] ?? "http://localhost:5001/";
            var provider = builder.Configuration["CopiumCore:ModelProvider"] ?? "Ollama";
            if (string.Equals(provider, "GigaChat", StringComparison.OrdinalIgnoreCase))
            {
                var credentials = builder.Configuration["GigaChat:Credentials"] ?? Environment.GetEnvironmentVariable("GIGACHAT_CREDENTIALS");
                if (string.IsNullOrWhiteSpace(credentials)) throw new InvalidOperationException("GigaChat provider requires GigaChat:Credentials or GIGACHAT_CREDENTIALS.");
                builder.Services.AddSingleton<Microsoft.Extensions.AI.IChatClient>(_ => new GigaChatClient(
                    new HttpClient(), credentials, builder.Configuration["GigaChat:Model"] ?? "GigaChat",
                    builder.Configuration["GigaChat:ApiBase"] ?? "https://gigachat.devices.sberbank.ru/api/v1",
                    builder.Configuration["GigaChat:OauthEndpoint"] ?? "https://ngw.devices.sberbank.ru:9443/api/v2/oauth"));
            }
            else
            {
                var model = builder.Configuration["Ollama:Model"] ?? "qwen3:4b-instruct";
                var ollamaUrl = builder.Configuration["Ollama:Url"] ?? "http://localhost:11434";
                builder.Services.AddSingleton<Microsoft.Extensions.AI.IChatClient>(_ => new OllamaSharp.OllamaApiClient(new Uri(ollamaUrl), model));
            }
            builder.Services.AddSingleton<CopiumCore.Application.Graph.IGraphReader>(_ => new CopiumCore.Infrastructure.Graph.DemoGraphReader(new HttpClient { BaseAddress = new Uri(graphUrl.TrimEnd('/') + "/") }));
            builder.Services.AddSingleton<CopiumCore.AgentRuntime.AgentExecutor>(services =>
            {
                var chatClient = services.GetRequiredService<Microsoft.Extensions.AI.IChatClient>();
                var graphReader = services.GetRequiredService<CopiumCore.Application.Graph.IGraphReader>();
                return new CopiumCore.AgentRuntime.AgentExecutor(chatClient, graphReader,
                    services.GetService<MetagraphStorageClient>(), services.GetService<ISnapshotGraphReader>());
            });
            builder.Services.TryAddSingleton<IAgentExecutor, LocalAgentExecutor>();
        }
        else if (demo && builder.Configuration.GetValue<bool>("CopiumCore:UseLocalFixtureAgent"))
            builder.Services.TryAddSingleton<IAgentExecutor, LocalFixtureAgentExecutor>();
        else if (demo) builder.Services.TryAddSingleton<IAgentExecutor, DemoAgentExecutor>();
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
        {
            app.Services.GetRequiredService<IReviewStore>().InitializeAsync().GetAwaiter().GetResult();
            var runStore = app.Services.GetRequiredService<IRunStore>();
            runStore.InitializeAsync().GetAwaiter().GetResult();
            runStore.RecoverInterruptedAsync().GetAwaiter().GetResult();
        }

        app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
        app.MapGet("/ready", () => Results.Json(new { status = "notReady", reason = "Production runtime and dependencies are not implemented" }, statusCode: 503));
        var api = app.MapGroup("/api/llm/v1");
        api.AddEndpointFilter(async (context, next) => demo
            ? await next(context)
            : Problem(context.HttpContext, 503, "DEPENDENCY_UNAVAILABLE"));

        api.MapPost("/agents", (AgentCreate request, DemoStore store, HttpContext context) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Purpose) ||
                string.IsNullOrWhiteSpace(request.ModelProfile) || string.IsNullOrWhiteSpace(request.SystemInstruction) ||
                request.ToolAllowlist is null || request.ToolAllowlist.Any(string.IsNullOrWhiteSpace) ||
                request.MemoryPolicy.ValueKind != System.Text.Json.JsonValueKind.Object || request.AccessPolicy.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Problem(context, 422, "VALIDATION_ERROR");
            var agent = store.AddAgent(request);
            return Results.Created($"/api/llm/v1/agents/{agent.Id}", agent);
        });
        api.MapGet("/agents", (DemoStore store) => Results.Ok(new { items = store.GetAgents(), nextCursor = (string?)null }));
        api.MapGet("/agents/{id}", (string id, DemoStore store, HttpContext context) =>
        {
            var agent = store.GetAgent(id);
            return agent is null ? Problem(context, 404, "NOT_FOUND") : Results.Ok(agent);
        });
        api.MapPut("/agents/{id}", (string id, AgentUpdate request, HttpRequest httpRequest, DemoStore store, HttpContext context) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Purpose) ||
                string.IsNullOrWhiteSpace(request.ModelProfile) || string.IsNullOrWhiteSpace(request.SystemInstruction) ||
                request.ToolAllowlist is null || request.ToolAllowlist.Any(string.IsNullOrWhiteSpace) ||
                request.MemoryPolicy.ValueKind != System.Text.Json.JsonValueKind.Object || request.AccessPolicy.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Problem(context, 422, "VALIDATION_ERROR");
            if (!int.TryParse(httpRequest.Headers.IfMatch.ToString().Trim().Trim('"', 'W', '/'), out var version))
                return Problem(context, 428, "PRECONDITION_REQUIRED");
            var (agent, error) = store.UpdateAgent(id, version.ToString(), request);
            if (error == "NOT_FOUND") return Problem(context, 404, error);
            if (error == "VERSION_CONFLICT") return Problem(context, 409, error);
            return Results.Ok(agent);
        });
        api.MapDelete("/agents/{id}", (string id, HttpRequest httpRequest, DemoStore store, HttpContext context) =>
        {
            if (!int.TryParse(httpRequest.Headers.IfMatch.ToString().Trim().Trim('"', 'W', '/'), out var version))
                return Problem(context, 428, "PRECONDITION_REQUIRED");
            if (!store.ArchiveAgent(id, version.ToString(), out var error))
                return Problem(context, error == "NOT_FOUND" ? 404 : 409, error);
            return Results.NoContent();
        });
        api.MapPost("/sessions", async (SessionCreate request, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            if (string.IsNullOrWhiteSpace(request.AgentId)) return Problem(context, 422, "VALIDATION_ERROR");
            var session = store.AddSession(request.AgentId);
            if (session is null) return Problem(context, 404, "NOT_FOUND");
            var runStore = services.GetService<IRunStore>();
            if (runStore is not null) await runStore.SaveSessionAsync(session, context.RequestAborted);
            return Results.Created($"/api/llm/v1/sessions/{session.SessionId}", session);
        });
        api.MapPost("/runs", async (RunCreate request, DemoStore store, HttpContext context, IServiceProvider services, IHostApplicationLifetime lifetime) =>
        {
            var key = context.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.SessionId) ||
                string.IsNullOrWhiteSpace(request.TaskId) || string.IsNullOrWhiteSpace(request.Input)) return Problem(context, 400, "VALIDATION_ERROR");
            var executor = services.GetService<IAgentExecutor>();
            if (executor is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var (entry, error, created) = store.Accept(key, request);
            if (error is not null) return Problem(context, error == "NOT_FOUND" ? 404 : 409, error);
            var reviewStore = services.GetService<IReviewStore>();
            var runStore = services.GetService<IRunStore>();
            if (created)
            {
                if (runStore is not null) await runStore.SaveRunAsync(entry!, context.RequestAborted);
                var runCancellation = store.RegisterCancellation(entry!.Id, lifetime.ApplicationStopping);
                _ = Task.Run(() => store.ExecuteAsync(entry!, executor, runCancellation, reviewStore, runStore, services.GetService<MetagraphStorageClient>()));
            }
            return Results.Accepted($"/api/llm/v1/runs/{entry!.Id}", new { runId = entry.Id, status = "queued", sessionId = request.SessionId, taskId = request.TaskId });
        });
        api.MapGet("/runs/{id}", async (string id, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            var run = store.GetRun(id);
            if (run is not null) return Results.Ok(run);
            var persisted = services.GetService<IRunStore>();
            var stored = persisted is null ? null : await persisted.GetRunAsync(id, context.RequestAborted);
            return stored is null ? Problem(context, 404, "NOT_FOUND") : Results.Ok(stored);
        });
        api.MapPost("/runs/{id}/cancel", (string id, DemoStore store, HttpContext context) =>
        {
            if (!store.Cancel(id)) return Problem(context, 409, "RUN_NOT_CANCELLABLE");
            return Results.Accepted($"/api/llm/v1/runs/{id}", new { runId = id, status = "cancellationRequested" });
        });
        api.MapPost("/storage/query", async (StructuredQueryRequest? request, HttpContext context, IServiceProvider services) =>
        {
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (request is null) return Problem(context, 422, "VALIDATION_ERROR");
            try
            {
                return Results.Ok(await storage.ExecuteStructuredQueryAsync(request, context.RequestAborted));
            }
            catch (ArgumentException) { return Problem(context, 422, "VALIDATION_ERROR"); }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });
        api.MapPost("/storage/memory", async (MemoryPutRequest? request, HttpContext context, IServiceProvider services) =>
        {
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (request is null) return Problem(context, 422, "VALIDATION_ERROR");
            try
            {
                return Results.Ok(await storage.PutMemoryItemAsync(request, context.RequestAborted));
            }
            catch (ArgumentException) { return Problem(context, 422, "VALIDATION_ERROR"); }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });
        api.MapPost("/storage/memory/search", async (MemorySearchRequest? request, HttpContext context, IServiceProvider services) =>
        {
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (request is null) return Problem(context, 422, "VALIDATION_ERROR");
            try
            {
                return Results.Ok(await storage.SearchMemoryAsync(request, context.RequestAborted));
            }
            catch (ArgumentException) { return Problem(context, 422, "VALIDATION_ERROR"); }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });
        api.MapGet("/proposals/by-source/{sourceId}", async (string sourceId, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            return Results.Ok(new { items = await reviewStore.ProposalsBySourceAsync(sourceId, context.RequestAborted) });
        });
        api.MapGet("/proposals/{id}", async (string id, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            var proposal = reviewStore is null ? store.GetProposal(id) : await reviewStore.GetAsync(id, context.RequestAborted);
            return proposal is null ? Problem(context, 404, "NOT_FOUND") : Results.Ok(proposal);
        });
        api.MapGet("/proposals/{id}/audit", async (string id, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            return Results.Ok(new { items = await reviewStore.AuditAsync(id, context.RequestAborted) });
        });
        api.MapPost("/proposals/{id}/reconcile", async (string id, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            var storage = services.GetService<MetagraphStorageClient>();
            if (reviewStore is null || storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            if (proposal is null) return Problem(context, 404, "NOT_FOUND");
            if (string.IsNullOrWhiteSpace(proposal.RemoteProposalId)) return Problem(context, 409, "REMOTE_ID_UNAVAILABLE");
            var events = await storage.GetEventsAsync(0, context.RequestAborted);
            var result = StorageReconciliation.FromEvents(proposal.RemoteProposalId, events);
            if (!result.Confirmed) return Results.Accepted(value: new { status = "reconciling", remoteProposalId = result.RemoteProposalId });
            await reviewStore.ReconcileRemoteAsync(result.RemoteProposalId, result.Status, result.CommittedRevision, context.RequestAborted);
            return Results.Ok(result);
        });
        api.MapGet("/proposals/{id}/staleness", async (string id, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            if (proposal is null) return Problem(context, 404, "NOT_FOUND");
            var graphReader = services.GetService<IGraphReader>();
            if (graphReader is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var reasons = await StalenessReasonsAsync(proposal, graphReader, context.RequestAborted);
            return Results.Ok(new { stale = reasons.Count != 0, reasons });
        });
        api.MapPost("/proposals/{id}/approve", async (string id, HttpRequest request, HttpContext context, IServiceProvider services) =>
        {
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (identity is null || !identity.Roles.Contains("reviewer")) return Problem(context, 403, "REVIEWER_REQUIRED");
            var reviewer = identity.UserId;
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (!int.TryParse(request.Headers.IfMatch.ToString().Trim('"', 'W', '/'), out var version)) return Problem(context, 428, "PRECONDITION_REQUIRED");
            var key = request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key)) return Problem(context, 400, "VALIDATION_ERROR");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            if (proposal is null) return Problem(context, 404, "NOT_FOUND");
            var graphReader = services.GetService<IGraphReader>();
            if (graphReader is not null)
            {
                var reasons = await StalenessReasonsAsync(proposal, graphReader, context.RequestAborted);
                if (reasons.Count != 0) return Problem(context, 409, "PROVENANCE_CONFLICT");
            }
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is not null && !string.IsNullOrWhiteSpace(proposal.RemoteProposalId))
            {
                try
                {
                    var remote = await storage.DecideProposalAsync(proposal.RemoteProposalId, new(true, reviewer), context.RequestAborted);
                    if (!await reviewStore.SaveRemoteDecisionAsync(id, version, remote.Status, remote.CommittedRevision, context.RequestAborted))
                        return Problem(context, 409, "PROPOSAL_CONFLICT");
                    return Results.Ok(remote);
                }
                catch (HttpRequestException exception)
                {
                    await reviewStore.MarkReconcilingAsync(id, $"decision-{id}", exception.Message, CancellationToken.None);
                    return Problem(context, 409, "RECONCILING_REQUIRED");
                }
            }
            var writer = services.GetService<IChangeWriter>();
            if (writer is null)
            {
                var resultWithoutGraph = await reviewStore.DecideAsync(id, "approve", null, version, key, cancellationToken: context.RequestAborted);
                return resultWithoutGraph is null ? Problem(context, 409, "PROPOSAL_CONFLICT") : Results.Accepted($"/api/llm/v1/proposals/{id}", new { decision = resultWithoutGraph, change = (ChangeReceipt?)null });
            }
            var expectedTargetVersion = proposal.Evidence.FirstOrDefault(e => e.ObjectId == proposal.TargetObjectId)?.Version;
            if (expectedTargetVersion is null) return Problem(context, 409, "PROVENANCE_CONFLICT");
            var operationId = $"op-{id}-{version}";
            var applying = await reviewStore.BeginApplyAsync(id, version, key, operationId, context.RequestAborted);
            if (applying is null) return Problem(context, 409, "PROPOSAL_CONFLICT");
            if (applying.Status == "approved")
                return Results.Accepted($"/api/llm/v1/proposals/{id}", new { decision = applying, change = (ChangeReceipt?)null });
            ChangeReceipt? receipt;
            try
            {
                receipt = await writer.SetAttributeAsync(new ChangeRequest(proposal.TargetObjectId, proposal.Field, proposal.After, expectedTargetVersion, operationId), context.RequestAborted);
                if (receipt is null)
                {
                    await reviewStore.ReleaseApplyAsync(id, applying.Version, CancellationToken.None);
                    return Problem(context, 409, "GRAPH_CONFLICT");
                }
            }
            catch
            {
                await reviewStore.ReleaseApplyAsync(id, applying.Version, CancellationToken.None);
                throw;
            }
            var result = await reviewStore.CompleteApplyAsync(id, applying.Version, key, receipt.OperationId, context.RequestAborted);
            return result is null ? Problem(context, 409, "PROPOSAL_CONFLICT") : Results.Accepted($"/api/llm/v1/proposals/{id}", new { decision = result, change = receipt });
        });
        api.MapPost("/proposals/{id}/reject", async (string id, HttpRequest request, HttpContext context, IServiceProvider services) =>
        {
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (identity is null || !identity.Roles.Contains("reviewer")) return Problem(context, 403, "REVIEWER_REQUIRED");
            var reviewer = identity.UserId;
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (!int.TryParse(request.Headers.IfMatch.ToString().Trim('"', 'W', '/'), out var version)) return Problem(context, 428, "PRECONDITION_REQUIRED");
            var key = request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key)) return Problem(context, 400, "VALIDATION_ERROR");
            var result = await reviewStore.DecideAsync(id, "reject", $"Rejected by reviewer {reviewer}", version, key, cancellationToken: context.RequestAborted);
            return result is null ? Problem(context, 409, "PROPOSAL_CONFLICT") : Results.Ok(result);
        });
        return app;
    }

    private static async Task<IReadOnlyList<StalenessReason>> StalenessReasonsAsync(ProposalView proposal, IGraphReader graphReader, CancellationToken cancellationToken)
    {
        var reasons = new List<StalenessReason>();
        foreach (var source in proposal.Evidence.DistinctBy(x => new { x.ObjectId, x.Version }))
        {
            try
            {
                var current = await graphReader.GetObjectAsync(source.ObjectId, new GraphReadContext("reviewer", $"staleness-{proposal.Id}"), cancellationToken);
                if (current is null)
                    reasons.Add(new(source.ObjectId, source.Version, null, "SOURCE_NOT_FOUND"));
                else if (!string.Equals(current.Version, source.Version, StringComparison.Ordinal))
                {
                    var isTargetField = source.ObjectId == proposal.TargetObjectId && source.Field == proposal.Field &&
                        current.Attributes.TryGetProperty(proposal.Field, out var currentValue) && currentValue.ValueKind == proposal.Before.ValueKind &&
                        currentValue.GetRawText() == proposal.Before.GetRawText();
                    if (!isTargetField)
                        reasons.Add(new(source.ObjectId, source.Version, current.Version, "SOURCE_VERSION_CHANGED"));
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                reasons.Add(new(source.ObjectId, source.Version, null, "SOURCE_UNAVAILABLE"));
            }
        }
        return reasons;
    }

    private static IResult Problem(HttpContext context, int status, string code) => Results.Problem(
        statusCode: status, title: code, extensions: new Dictionary<string, object?> { ["code"] = code, ["traceId"] = context.TraceIdentifier });
}

public sealed record StalenessReason(string ObjectId, string ExpectedVersion, string? ActualVersion, string Code);

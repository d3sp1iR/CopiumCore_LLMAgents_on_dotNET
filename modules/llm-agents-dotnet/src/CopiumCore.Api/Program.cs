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
                tracing.AddSource("CopiumCore", "CopiumCore.MetagraphStorage", "CopiumCore.AgentTools", CopiumCoreTelemetry.ModelSource);
                tracing.AddAspNetCoreInstrumentation();
                tracing.AddHttpClientInstrumentation();
                if (builder.Configuration["OpenTelemetry:OtlpEndpoint"] is { Length: > 0 } endpoint)
                    tracing.AddOtlpExporter(options => options.Endpoint = new Uri(endpoint));
            });
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
        if (builder.Configuration.GetValue<bool>("CopiumCore:UseSqlite"))
            builder.Services.AddSingleton<IAgentRepository, SqliteAgentRepository>();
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
                builder.Services.AddSingleton<Microsoft.Extensions.AI.IChatClient>(_ => CopiumCoreTelemetry.ObserveModel(new GigaChatClient(
                    new HttpClient(), credentials, builder.Configuration["GigaChat:Model"] ?? "GigaChat",
                    builder.Configuration["GigaChat:ApiBase"] ?? "https://gigachat.devices.sberbank.ru/api/v1",
                    builder.Configuration["GigaChat:OauthEndpoint"] ?? "https://ngw.devices.sberbank.ru:9443/api/v2/oauth")));
            }
            else
            {
                var model = builder.Configuration["Ollama:Model"] ?? "qwen3:4b-instruct";
                var ollamaUrl = builder.Configuration["Ollama:Url"] ?? "http://localhost:11434";
                builder.Services.AddSingleton<Microsoft.Extensions.AI.IChatClient>(_ => CopiumCoreTelemetry.ObserveModel(new OllamaSharp.OllamaApiClient(new Uri(ollamaUrl), model)));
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
            if (runStore is SqliteRunStore)
                SqliteRunOutbox.InitializeAsync(builder.Configuration).GetAwaiter().GetResult();
            runStore.RecoverInterruptedAsync().GetAwaiter().GetResult();
        }

        app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
        app.MapGet("/ready", LocalReadiness.CheckAsync);
        var api = app.MapGroup("/api/llm/v1");
        api.AddEndpointFilter(async (context, next) => demo
            ? await next(context)
            : Problem(context.HttpContext, 503, "DEPENDENCY_UNAVAILABLE"));

        api.MapPost("/agents", (AgentCreate request, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Purpose) ||
                string.IsNullOrWhiteSpace(request.ModelProfile) || string.IsNullOrWhiteSpace(request.SystemInstruction) ||
                request.ToolAllowlist is null || request.ToolAllowlist.Any(string.IsNullOrWhiteSpace) ||
                request.MemoryPolicy.ValueKind != System.Text.Json.JsonValueKind.Object || request.AccessPolicy.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Problem(context, 422, "VALIDATION_ERROR");
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
             if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
             var agent = store.AddAgent(request, identity.UserId);
            return Results.Created($"/api/llm/v1/agents/{agent.Id}", agent);
        });
        api.MapGet("/agents", (DemoStore store, HttpContext context, IIdentityContext identity) => Results.Ok(new { items = store.GetAgents(identity.Get(context)?.UserId ?? ""), nextCursor = (string?)null }));
        api.MapGet("/agents/{id}", (string id, DemoStore store, HttpContext context) =>
        {
            var agent = store.GetAgent(id, context.RequestServices.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "");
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
            var (agent, error) = store.UpdateAgent(id, version.ToString(), request, context.RequestServices.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "");
            if (error == "NOT_FOUND") return Problem(context, 404, error);
            if (error == "VERSION_CONFLICT") return Problem(context, 409, error);
            return Results.Ok(agent);
        });
        api.MapDelete("/agents/{id}", (string id, HttpRequest httpRequest, DemoStore store, HttpContext context) =>
        {
            if (!int.TryParse(httpRequest.Headers.IfMatch.ToString().Trim().Trim('"', 'W', '/'), out var version))
                return Problem(context, 428, "PRECONDITION_REQUIRED");
            if (!store.ArchiveAgent(id, version.ToString(), out var error, context.RequestServices.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? ""))
                return Problem(context, error == "NOT_FOUND" ? 404 : 409, error);
            return Results.NoContent();
        });
        api.MapPost("/sessions", async (SessionCreate request, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            if (string.IsNullOrWhiteSpace(request.AgentId)) return Problem(context, 422, "VALIDATION_ERROR");
            var ownerId = services.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "";
            var session = store.AddSession(request.AgentId, ownerId);
            if (session is null) return Problem(context, 404, "NOT_FOUND");
            var runStore = services.GetService<IRunStore>();
            if (runStore is not null) await runStore.SaveSessionAsync(session, context.RequestAborted);
            return Results.Created($"/api/llm/v1/sessions/{session.SessionId}", session);
        });
        api.MapPost("/runs", async (RunCreate request, DemoStore store, HttpContext context, IServiceProvider services, IServiceScopeFactory scopeFactory, IHostApplicationLifetime lifetime) =>
        {
            var key = context.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.SessionId) ||
                string.IsNullOrWhiteSpace(request.TaskId) || string.IsNullOrWhiteSpace(request.Input)) return Problem(context, 400, "VALIDATION_ERROR");
            var executor = services.GetService<IAgentExecutor>();
            if (executor is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var (entry, error, created) = store.Accept(key, request, services.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "");
            if (error == "QUEUE_FULL")
            {
                context.Response.Headers.RetryAfter = "1";
                return Problem(context, 429, error);
            }
            if (error is not null) return Problem(context, error == "NOT_FOUND" ? 404 : 409, error);
            var reviewStore = services.GetService<IReviewStore>();
            var runStore = services.GetService<IRunStore>();
            if (created)
            {
                try
                {
                    if (runStore is not null) await runStore.SaveRunAsync(entry!, context.RequestAborted);
                }
                catch
                {
                    store.ReleaseAdmission(entry!);
                    throw;
                }
                var runCancellation = store.RegisterCancellation(entry!.Id, lifetime.ApplicationStopping);
                _ = Task.Run(async () =>
                {
                    await using var runScope = scopeFactory.CreateAsyncScope();
                    var scopedExecutor = runScope.ServiceProvider.GetService<IAgentExecutor>() ?? executor;
                    var scopedReviewStore = runScope.ServiceProvider.GetService<IReviewStore>() ?? reviewStore;
                    var scopedRunStore = runScope.ServiceProvider.GetService<IRunStore>() ?? runStore;
                    var storage = runScope.ServiceProvider.GetService<MetagraphStorageClient>();
                    await store.ExecuteAsync(entry!, scopedExecutor, runCancellation, scopedReviewStore, scopedRunStore, storage);
                }, CancellationToken.None);
            }
            return Results.Accepted($"/api/llm/v1/runs/{entry!.Id}", new { runId = entry.Id, status = "queued", sessionId = request.SessionId, taskId = request.TaskId });
        });
        api.MapGet("/runs/{id}", async (string id, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            var run = store.GetRun(id, services.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "");
            if (run is not null) return Results.Ok(run);
            var persisted = services.GetService<IRunStore>();
            var stored = persisted is null ? null : await persisted.GetRunAsync(id, services.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "", context.RequestAborted);
            return stored is null ? Problem(context, 404, "NOT_FOUND") : Results.Ok(stored);
        });
        api.MapPost("/runs/{id}/cancel", (string id, DemoStore store, HttpContext context) =>
        {
            var ownerId = context.RequestServices.GetRequiredService<IIdentityContext>().Get(context)?.UserId ?? "";
            if (store.GetRun(id, ownerId) is null) return Problem(context, 404, "NOT_FOUND");
            if (!store.Cancel(id, ownerId)) return Problem(context, 409, "RUN_NOT_CANCELLABLE");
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
            catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                return Problem(context, 422, "QUERY_INVALID");
            }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });
        api.MapPost("/storage/memory", async (MemoryPutRequest? request, HttpContext context, IServiceProvider services) =>
        {
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (request?.Scope is null || request.MemoryKind is not ("Working" or "Episodic" or "Semantic"))
                return Problem(context, 422, "VALIDATION_ERROR");
            var identity = services.GetService<IIdentityContext>()?.Get(context);
            if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
            if (request.Scope.UserId is not null && request.Scope.UserId != identity.UserId)
                return Problem(context, 404, "NOT_FOUND");
            if (request.MemoryKind == "Semantic")
            {
                if (!identity.Roles.Contains("reviewer")) return Problem(context, 403, "REVIEWER_REQUIRED");
                if (string.IsNullOrWhiteSpace(request.Source)) return Problem(context, 422, "SOURCE_REQUIRED");
            }

            using var activity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.memory.put");
            activity?.SetTag("copiumcore.memory.kind", request.MemoryKind);
            try
            {
                var scoped = request with { Scope = request.Scope with { UserId = identity.UserId }, Author = identity.UserId };
                return Results.Ok(await storage.PutMemoryItemAsync(scoped, context.RequestAborted));
            }
            catch (ArgumentException) { return Problem(context, 422, "VALIDATION_ERROR"); }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });
        api.MapPost("/storage/memory/search", async (MemorySearchRequest? request, HttpContext context, IServiceProvider services) =>
        {
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (request?.Scope is null) return Problem(context, 422, "VALIDATION_ERROR");
            var identity = services.GetService<IIdentityContext>()?.Get(context);
            if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
            if (request.Scope.UserId is not null && request.Scope.UserId != identity.UserId)
                return Problem(context, 404, "NOT_FOUND");

            using var activity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.memory.search");
            activity?.SetTag("copiumcore.memory.kind", request.MemoryKind);
            try
            {
                var scoped = request with { Scope = request.Scope with { UserId = identity.UserId } };
                return Results.Ok(await storage.SearchMemoryAsync(scoped, context.RequestAborted));
            }
            catch (ArgumentException) { return Problem(context, 422, "VALIDATION_ERROR"); }
            catch (HttpRequestException) { return Problem(context, 503, "DEPENDENCY_UNAVAILABLE"); }
        });

        api.MapGet("/proposals/by-source/{sourceId}", async (string sourceId, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
            var ids = await reviewStore.ProposalsBySourceAsync(sourceId, context.RequestAborted);
            var visible = new List<string>();
            foreach (var proposalId in ids)
            {
                var proposal = await reviewStore.GetAsync(proposalId, context.RequestAborted);
                if (proposal is not null && identity.CanRead(proposal)) visible.Add(proposalId);
            }
            return Results.Ok(new { items = visible });
        });
        api.MapGet("/proposals/{id}", async (string id, DemoStore store, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            var proposal = reviewStore is null ? store.GetProposal(id) : await reviewStore.GetAsync(id, context.RequestAborted);
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            return proposal is null || identity is null || !identity.CanRead(proposal) ? Problem(context, 404, "NOT_FOUND") : Results.Ok(proposal);
        });
        api.MapGet("/proposals/{id}/audit", async (string id, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (proposal is null || identity is null || !identity.CanRead(proposal)) return Problem(context, 404, "NOT_FOUND");
            return Results.Ok(new { items = await reviewStore.AuditAsync(id, context.RequestAborted) });
        });
        api.MapPost("/proposals/{id}/reconcile", async (string id, HttpContext context, IServiceProvider services) =>
        {
            var reviewStore = services.GetService<IReviewStore>();
            var storage = services.GetService<MetagraphStorageClient>();
            if (reviewStore is null || storage is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (proposal is null || identity is null || !identity.CanRead(proposal)) return Problem(context, 404, "NOT_FOUND");
            if (!identity.CanReview(proposal)) return Problem(context, 403, "REVIEWER_REQUIRED");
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
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (proposal is null || identity is null || !identity.CanRead(proposal)) return Problem(context, 404, "NOT_FOUND");
            var subject = identity.UserId;
            var freshness = await CheckFreshnessAsync(proposal, services, subject, context.RequestAborted);
            return freshness is null ? Problem(context, 503, "DEPENDENCY_UNAVAILABLE") : Results.Ok(new
            {
                stale = freshness.Reasons.Count != 0,
                state = freshness.State,
                checkedAt = DateTimeOffset.UtcNow,
                reasons = freshness.Reasons
            });
        });
        api.MapPost("/proposals/{id}/approve", async (string id, HttpRequest request, HttpContext context, IServiceProvider services) =>
        {
            using var activity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.proposal.approve");
            activity?.SetTag("copiumcore.proposal.id", id);
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
            var reviewer = identity.UserId;
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (!int.TryParse(request.Headers.IfMatch.ToString().Trim('"', 'W', '/'), out var version)) return Problem(context, 428, "PRECONDITION_REQUIRED");
            var key = request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key)) return Problem(context, 400, "VALIDATION_ERROR");
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            if (proposal is null || !identity.CanRead(proposal)) return Problem(context, 404, "NOT_FOUND");
            if (!identity.CanReview(proposal)) return Problem(context, 403, "REVIEWER_REQUIRED");
            var replay = await reviewStore.GetReplayAsync(id, "approve", key, version, context.RequestAborted);
            if (replay is not null)
                return Results.Accepted($"/api/llm/v1/proposals/{id}", new { decision = replay, change = (ChangeReceipt?)null });
            var freshness = await CheckFreshnessAsync(proposal, services, reviewer, context.RequestAborted);
            if (freshness?.Reasons.Count > 0)
                return Problem(context, 409, "PROVENANCE_CONFLICT");
            var storage = services.GetService<MetagraphStorageClient>();
            if (storage is not null && !string.IsNullOrWhiteSpace(proposal.RemoteProposalId))
            {
                var remoteApplying = await reviewStore.BeginApplyAsync(id, version, key,
                    $"remote-decision-{proposal.RemoteProposalId}", context.RequestAborted);
                if (remoteApplying?.Status != "applying")
                    return Problem(context, 409, "PROPOSAL_CONFLICT");
                try
                {
                    var remote = await storage.DecideProposalAsync(proposal.RemoteProposalId, new(true, reviewer), context.RequestAborted);
                    if (!await reviewStore.SaveRemoteDecisionAsync(id, remoteApplying.Version, remote.Status, remote.CommittedRevision, CancellationToken.None, reviewer))
                        return Problem(context, 409, "PROPOSAL_CONFLICT");
                    return remote.Status == "Conflicted" ? Problem(context, 409, "GRAPH_CONFLICT") : Results.Ok(remote);
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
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
            var expectedTargetVersion = freshness?.Versions.FirstOrDefault(source => source.ObjectId == proposal.TargetObjectId)?.Version ??
                proposal.Evidence.FirstOrDefault(source => source.ObjectId == proposal.TargetObjectId)?.Version;
            if (expectedTargetVersion is null) return Problem(context, 409, "PROVENANCE_CONFLICT");
            var operationId = $"op-{id}-{version}";
            var applying = await reviewStore.BeginApplyAsync(id, version, key, operationId, context.RequestAborted);
            if (applying is null) return Problem(context, 409, "PROPOSAL_CONFLICT");
            if (applying.Status == "approved")
                return Results.Accepted($"/api/llm/v1/proposals/{id}", new { decision = applying, change = (ChangeReceipt?)null });
            ChangeReceipt? receipt;
            try
            {
                receipt = await writer.SetAttributeAsync(new ChangeRequest(proposal.TargetObjectId, proposal.Field, proposal.After, expectedTargetVersion, operationId, freshness?.Versions), context.RequestAborted);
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
            using var activity = CopiumCoreTelemetry.Source.StartActivity("CopiumCore.proposal.reject");
            activity?.SetTag("copiumcore.proposal.id", id);
            var identity = services.GetRequiredService<IIdentityContext>().Get(context);
            if (identity is null) return Problem(context, 401, "IDENTITY_REQUIRED");
            var reviewer = identity.UserId;
            var reviewStore = services.GetService<IReviewStore>();
            if (reviewStore is null) return Problem(context, 503, "DEPENDENCY_UNAVAILABLE");
            if (!int.TryParse(request.Headers.IfMatch.ToString().Trim('"', 'W', '/'), out var version)) return Problem(context, 428, "PRECONDITION_REQUIRED");
            var key = request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(key)) return Problem(context, 400, "VALIDATION_ERROR");
            var storage = services.GetService<MetagraphStorageClient>();
            var proposal = await reviewStore.GetAsync(id, context.RequestAborted);
            if (proposal is null || !identity.CanRead(proposal)) return Problem(context, 404, "NOT_FOUND");
            if (!identity.CanReview(proposal)) return Problem(context, 403, "REVIEWER_REQUIRED");
            var replay = await reviewStore.GetReplayAsync(id, "reject", key, version, context.RequestAborted);
            if (replay is not null) return Results.Ok(replay);
            if (storage is not null && !string.IsNullOrWhiteSpace(proposal.RemoteProposalId))
            {
                var remoteApplying = await reviewStore.BeginApplyAsync(id, version, key,
                    $"remote-decision-{proposal.RemoteProposalId}", context.RequestAborted);
                if (remoteApplying?.Status != "applying")
                    return Problem(context, 409, "PROPOSAL_CONFLICT");
                try
                {
                    var remote = await storage.DecideProposalAsync(proposal.RemoteProposalId, new(false, reviewer), context.RequestAborted);
                    if (!await reviewStore.SaveRemoteDecisionAsync(id, remoteApplying.Version, remote.Status, remote.CommittedRevision, CancellationToken.None, reviewer))
                        return Problem(context, 409, "PROPOSAL_CONFLICT");
                    return Results.Ok(new ReviewDecision(id, remote.Status.ToLowerInvariant(),
                        $"remote-decision-{remote.ProposalId}", null, remoteApplying.Version));
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
                {
                    await reviewStore.MarkReconcilingAsync(id, $"decision-{id}", exception.Message, CancellationToken.None);
                    return Problem(context, 409, "RECONCILING_REQUIRED");
                }
            }
            var result = await reviewStore.DecideAsync(id, "reject", $"Rejected by reviewer {reviewer}", version, key, cancellationToken: context.RequestAborted);
            return result is null ? Problem(context, 409, "PROPOSAL_CONFLICT") : Results.Ok(result);
        });
        return app;
    }

    private static async Task<FreshnessCheck?> CheckFreshnessAsync(ProposalView proposal, IServiceProvider services,
        string userId, CancellationToken cancellationToken)
    {
        var context = new GraphReadContext(userId, $"staleness-{proposal.Id}");
        if (!string.IsNullOrWhiteSpace(proposal.RemoteProposalId) &&
            services.GetService<ISnapshotGraphReader>() is { } snapshots)
        {
            try
            {
                var snapshot = await snapshots.BeginSnapshotAsync(cancellationToken);
                return await ProposalFreshness.CheckAsync(proposal, context,
                    (objectId, readContext, token) => snapshots.GetObjectAsync(objectId, snapshot, readContext, token),
                    cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return new FreshnessCheck([new(proposal.TargetObjectId, "", null, "SOURCE_UNAVAILABLE")], []);
            }
        }

        return services.GetService<IGraphReader>() is { } reader
            ? await ProposalFreshness.CheckAsync(proposal, context, reader.GetObjectAsync, cancellationToken)
            : null;
    }

    private static IResult Problem(HttpContext context, int status, string code) => Results.Problem(
        statusCode: status, title: code, extensions: new Dictionary<string, object?> { ["code"] = code, ["traceId"] = context.TraceIdentifier });
}

public sealed record StalenessReason(string ObjectId, string ExpectedVersion, string? ActualVersion, string Code, string? Field = null);

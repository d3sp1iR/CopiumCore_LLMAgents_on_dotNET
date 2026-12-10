using System.Net;
using System.Text.Json;
using CopiumCore.AgentRuntime;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.Extensions.AI;
using Xunit;

namespace CopiumCore.AgentRuntime.Tests;

public sealed class RuntimeStorageEndToEndTests
{
    [Fact]
    public async Task RuntimeUsesOneSnapshotAndPersistsSearchableScopedMemory()
    {
        var storageHandler = new StorageHandler();
        using var http = new HttpClient(storageHandler) { BaseAddress = new Uri("http://storage-fixture/") };
        var storage = new MetagraphStorageClient(http);
        var reader = new MetagraphSnapshotGraphReader(storage);
        var chat = new ToolCallingClient();
        var executor = new AgentExecutor(chat, new LatestReader(storage), storage, reader);

        var result = await executor.ExecuteAsync(new ExecutionRequest(
            "Read application app-1", "user-1", "corr-1", "agent-1", "session-1", "task-1",
            ToolAllowlist: ["getObject"], SystemInstruction: "Only read approved sources."), default);
        var memory = await storage.SearchMemoryAsync(new(
            new MemoryScopeDto("agent-1", "user-1", "session-1", "task-1"), "Episodic", "answer", Limit: 5));

        Assert.Equal("answered", result.Outcome);
        Assert.Equal(42UL, result.SnapshotRevision);
        Assert.Equal(["getObject"], chat.RegisteredTools);
        Assert.Contains("Only read approved sources.", chat.SystemText);
        Assert.Equal(new[] { 42UL }, storageHandler.ElementRevisions);
        Assert.Equal(42UL, storageHandler.MemoryRevision);
        Assert.Single(memory);
        Assert.Equal("answer from snapshot", memory[0].Content);
        Assert.Equal("agent-1", memory[0].Scope.AgentId);
        Assert.Equal("user-1", memory[0].Scope.UserId);
        Assert.Equal("session-1", memory[0].Scope.SessionId);
        Assert.Equal("task-1", memory[0].Scope.TaskId);
    }

    private sealed class LatestReader(MetagraphStorageClient storage) : IGraphReader
    {
        public async Task<GraphObject?> GetObjectAsync(string objectId, GraphReadContext context, CancellationToken cancellationToken)
        {
            var head = await storage.GetHeadRevisionAsync(cancellationToken);
            var element = await storage.GetElementAsync(objectId, head.Revision, cancellationToken: cancellationToken);
            return new GraphObject(element.Id, element.Type, element.Revision.ToString(), JsonSerializer.SerializeToElement(element.Attributes.ToDictionary(x => x.Key, x => x.Value.Value)));
        }
    }

    private sealed class ToolCallingClient : IChatClient
    {
        private int calls;
        public string[] RegisteredTools { get; private set; } = [];
        public string SystemText { get; private set; } = "";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            calls++;
            if (calls == 1)
            {
                RegisteredTools = options?.Tools?.OfType<AIFunction>().Select(tool => tool.Name).ToArray() ?? [];
                SystemText = (options?.Instructions ?? "") + "\n" +
                    string.Join("\n", messages.Where(message => message.Role == ChatRole.System).Select(message => message.Text));
                var call = new FunctionCallContent("call-1", "getObject", new Dictionary<string, object?> { ["objectId"] = "app-1" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }
            var json = "{\"outcome\":\"answered\",\"summary\":\"answer from snapshot\",\"evidence\":[{\"objectId\":\"app-1\",\"version\":\"42\"}],\"proposalIds\":[]}";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, (await GetResponseAsync(messages, options, cancellationToken)).Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType == typeof(IChatClient) ? this : null;
        public void Dispose() { }
    }

    private sealed class StorageHandler : HttpMessageHandler
    {
        public List<ulong> ElementRevisions { get; } = [];
        public ulong MemoryRevision { get; private set; }
        private string? memoryContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string body;
            switch (request.Method.Method, path)
            {
                case ("GET", "/api/v1/revisions/head"):
                    body = "{\"revision\":42,\"committedAtUtc\":\"2026-12-08T00:00:00Z\"}";
                    break;
                case ("GET", "/api/v1/elements/app-1"):
                    ElementRevisions.Add(ulong.Parse(request.RequestUri.Query.Split("revision=")[1]));
                    body = "{\"id\":\"app-1\",\"kind\":\"Atom\",\"type\":\"Application\",\"revision\":42,\"attributes\":{\"status\":{\"dataType\":\"string\",\"value\":\"open\"}}}";
                    break;
                case ("POST", "/api/v1/memory/items"):
                    using (var document = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))
                    {
                        memoryContent = document.RootElement.GetProperty("content").GetString();
                        MemoryRevision = 42;
                    }
                    body = "{\"id\":\"memory-1\",\"keyId\":\"key-1\",\"scope\":{\"agentId\":\"agent-1\",\"userId\":\"user-1\",\"sessionId\":\"session-1\",\"taskId\":\"task-1\"},\"memoryKind\":\"Episodic\",\"content\":\"answer from snapshot\",\"revision\":42,\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}";
                    break;
                case ("POST", "/api/v1/memory/search"):
                    body = memoryContent is null ? "[]" : "[{\"id\":\"memory-1\",\"keyId\":\"key-1\",\"scope\":{\"agentId\":\"agent-1\",\"userId\":\"user-1\",\"sessionId\":\"session-1\",\"taskId\":\"task-1\"},\"memoryKind\":\"Episodic\",\"content\":\"answer from snapshot\",\"revision\":42,\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]";
                    break;
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}

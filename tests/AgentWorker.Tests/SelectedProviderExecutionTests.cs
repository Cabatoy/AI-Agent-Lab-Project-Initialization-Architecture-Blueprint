using System.Net;
using System.Text;
using Hic.JobProviders;
using Microsoft.Extensions.Logging;

namespace AgentWorker.Tests;

public class SelectedProviderExecutionTests
{
    private const string ProviderKey = "synthetic-provider-key";
    private const string ModelKey = "model-provider-key-sentinel";

    [Theory]
    [InlineData("disabled", "groq", "api.groq.com")]
    [InlineData("ollama", "groq", "api.groq.com")]
    [InlineData("disabled", "gemini", "generativelanguage.googleapis.com")]
    [InlineData("disabled", "openrouter", "openrouter.ai")]
    public async Task SelectedProvider_IsUsedInsteadOfModelProvider(string modelProvider, string providerId, string host)
    {
        var model = new ExplodingModel();
        var logs = new List<string>();
        var posts = new List<string>();
        string? providerBody = null;
        var option = JobProviderCatalog.All.Single(item => item.Id == providerId);
        var personal = new PersonalJobWorker(new JobProviderClient(new StubHandler(async (request, token) =>
        {
            Assert.Equal(option.ChatCompletionsUri, request.RequestUri);
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Equal(ProviderKey, request.Headers.Authorization?.Parameter);
            providerBody = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"hosted-result-ok\"}}]}", Encoding.UTF8, "application/json")
            };
        })), new EnvironmentJobProviderKeySource(name =>
            name == EnvironmentJobProviderKeySource.VariableName(providerId) ? ProviderKey : null));
        var message = Message(providerId);
        using var http = Client((request, token) => Capture(request, token, posts));
        var worker = new Worker(new CollectingLogger<Worker>(logs), model, personal,
            new ModelOptions(modelProvider, "http://127.0.0.1:11434", "llama3", ModelKey, 30),
            "http://127.0.0.1:9");

        await worker.ProcessPersonalJobAsync(http, PersonalJobQueue.Serialize(message), CancellationToken.None);

        Assert.Equal(0, model.Calls);
        Assert.DoesNotContain("11434", providerBody, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderKey, providerBody, StringComparison.Ordinal);
        Assert.DoesNotContain(ModelKey, providerBody, StringComparison.Ordinal);
        Assert.Contains(option.DefaultModel!, providerBody, StringComparison.Ordinal);
        var post = Assert.Single(posts);
        Assert.Contains($"/personal/runs/{message.RunId}/result", post, StringComparison.Ordinal);
        Assert.Contains("hosted-result-ok", post, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"Completed\"", post, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(ModelKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(logs, line => line.Contains(ProviderKey, StringComparison.Ordinal) || line.Contains(ModelKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingKey_FailsWithTheFixedCodeWithoutCallingTheModelProvider()
    {
        var model = new ExplodingModel();
        var logs = new List<string>();
        var posts = new List<string>();
        var calls = 0;
        var personal = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), new EnvironmentJobProviderKeySource(_ => null));
        var message = Message("groq");
        using var http = Client((request, token) => Capture(request, token, posts));
        var worker = new Worker(new CollectingLogger<Worker>(logs), model, personal,
            new ModelOptions("disabled", null, "", ModelKey, 30), "http://127.0.0.1:9");

        await worker.ProcessPersonalJobAsync(http, PersonalJobQueue.Serialize(message), CancellationToken.None);

        Assert.Equal(0, model.Calls);
        Assert.Equal(0, calls);
        var post = Assert.Single(posts);
        Assert.Contains("\"status\":\"Failed\"", post, StringComparison.Ordinal);
        Assert.Contains("\"errorCode\":\"provider-key-rejected\"", post, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(ModelKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(logs, line => line.Contains(ModelKey, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("disabled")]
    [InlineData("DISABLED")]
    public async Task MissingOrDisabledProvider_PostsProviderRequired(string providerId)
    {
        var model = new ExplodingModel();
        var posts = new List<string>();
        var calls = 0;
        var personal = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), new EnvironmentJobProviderKeySource(_ => ProviderKey));
        var message = Message(providerId);
        using var http = Client((request, token) => Capture(request, token, posts));
        var worker = new Worker(new CollectingLogger<Worker>([]), model, personal,
            new ModelOptions("disabled", null, "", null, 30), "http://127.0.0.1:9");

        await worker.ProcessPersonalJobAsync(http, PersonalJobQueue.Serialize(message), CancellationToken.None);

        Assert.Equal(0, model.Calls);
        Assert.Equal(0, calls);
        Assert.Contains("\"errorCode\":\"provider-required\"", Assert.Single(posts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeySmuggledOnTheQueue_IsNotLoggedOrSentToTheProvider()
    {
        var model = new ExplodingModel();
        var logs = new List<string>();
        var posts = new List<string>();
        var calls = 0;
        var personal = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), new EnvironmentJobProviderKeySource(_ => ProviderKey));
        var message = Message("groq");
        var raw = PersonalJobQueue.Serialize(message).TrimEnd('}') + $",\"apiKey\":\"{ProviderKey}\"}}";
        using var http = Client((request, token) => Capture(request, token, posts));
        var worker = new Worker(new CollectingLogger<Worker>(logs), model, personal,
            new ModelOptions("ollama", "http://127.0.0.1:11434", "llama3", ModelKey, 30), "http://127.0.0.1:9");

        await worker.ProcessPersonalJobAsync(http, raw, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.Equal(0, model.Calls);
        var post = Assert.Single(posts);
        Assert.Contains("\"errorCode\":\"provider-key-rejected\"", post, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(ModelKey, post, StringComparison.Ordinal);
        Assert.DoesNotContain(logs, line =>
            line.Contains(ProviderKey, StringComparison.Ordinal) || line.Contains(ModelKey, StringComparison.Ordinal) || line.Contains(raw, StringComparison.Ordinal));
    }

    private static PersonalJobQueueMessage Message(string providerId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), providerId, "Fix login", "Cover the form.");

    private static async Task<HttpResponseMessage> Capture(HttpRequestMessage request, CancellationToken token, List<string> posts)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
        posts.Add(request.RequestUri + "\n" + body);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHandler(send));

    private sealed class ExplodingModel : IModelClient
    {
        public int Calls { get; private set; }
        public Task<ModelResult> GenerateAsync(string prompt, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("MODEL_PROVIDER must not execute a selected personal job.");
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class CollectingLogger<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines.Add(formatter(state, exception));
            if (exception is not null)
                lines.Add(exception.ToString());
        }

        private sealed class NullScope : IDisposable
        {
            internal static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}

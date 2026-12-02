using System.Net;
using System.Text;
using System.Text.Json;
using Hic.JobProviders;

namespace ControlPlane.Api.Tests;

public class PersonalJobQueueTests
{
    private const string Key = "synthetic-provider-key";

    [Fact]
    public void QueuePayload_CarriesTheProviderAndHasNoKeyField()
    {
        var message = Sample("groq");
        var payload = PersonalJobQueue.Serialize(message);

        using var document = JsonDocument.Parse(payload);
        var names = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Equal(["kind", "runId", "taskId", "ownerId", "providerId", "title", "description"], names);
        Assert.Equal(PersonalJobQueue.Kind, document.RootElement.GetProperty("kind").GetString());
        Assert.Equal("groq", document.RootElement.GetProperty("providerId").GetString());
        Assert.DoesNotContain("apiKey", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("api_key", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Key, payload, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(PersonalJobQueueMessage).GetProperties(),
            property => property.Name.Contains("Key", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(PersonalJobWorkerResult).GetProperties(),
            property => property.Name.Contains("Key", StringComparison.OrdinalIgnoreCase));

        Assert.True(PersonalJobQueue.TryParse(payload, out var parsed, out var error));
        Assert.Null(error);
        Assert.Equal(message, parsed);
    }

    [Fact]
    public void TaintedQueuePayload_IsRejectedWithoutCopyingTheKey()
    {
        var message = Sample("groq");
        var payload = PersonalJobQueue.Serialize(message);
        using var document = JsonDocument.Parse(payload);
        var tainted = document.RootElement.GetRawText().TrimEnd('}') + $",\"apiKey\":\"{Key}\"}}";

        Assert.False(PersonalJobQueue.TryParse(tainted, out var parsed, out var error));

        Assert.Equal("provider-key-rejected", error);
        Assert.NotNull(parsed);
        Assert.DoesNotContain(Key, parsed.ToString(), StringComparison.Ordinal);
        Assert.Equal(message.RunId, parsed.RunId);
    }

    [Fact]
    public void CustomEndpointOnTheQueue_IsNotAPersonalJob()
    {
        var message = Sample("groq");
        var payload = PersonalJobQueue.Serialize(message).TrimEnd('}') + ",\"endpoint\":\"http://127.0.0.1:11434\"}";

        Assert.False(PersonalJobQueue.TryParse(payload, out var parsed, out var error));

        Assert.Null(parsed);
        Assert.Equal("provider-request-failed", error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("disabled")]
    [InlineData("DISABLED")]
    public async Task MissingOrDisabledProvider_FailsWithProviderRequiredAndDoesNotCallOut(string? providerId)
    {
        var calls = 0;
        var keys = new RecordingKeys(Key);
        var worker = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), keys);

        var result = await worker.ExecuteAsync(Sample(providerId), CancellationToken.None);

        Assert.Equal("Failed", result.Status);
        Assert.Equal("provider-required", result.ErrorCode);
        Assert.Null(result.Output);
        Assert.Equal(0, calls);
        Assert.Empty(keys.Ids);
    }

    [Fact]
    public async Task MissingKey_FailsWithTheFixedCodeAndDoesNotCallOut()
    {
        var calls = 0;
        var worker = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), new RecordingKeys(null));

        var result = await worker.ExecuteAsync(Sample("groq"), CancellationToken.None);

        Assert.Equal("Failed", result.Status);
        Assert.Equal("provider-key-rejected", result.ErrorCode);
        Assert.Null(result.Output);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("groq", "api.groq.com", "HIC_PROVIDER_KEY_GROQ")]
    [InlineData("gemini", "generativelanguage.googleapis.com", "HIC_PROVIDER_KEY_GEMINI")]
    [InlineData("openrouter", "openrouter.ai", "HIC_PROVIDER_KEY_OPENROUTER")]
    public async Task SelectedHostedProfile_IsCalledWithTheResolvedKey(string providerId, string host, string variable)
    {
        string? body = null;
        var worker = new PersonalJobWorker(new JobProviderClient(new StubHandler(async (request, token) =>
        {
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Equal(JobProviderCatalog.All.Single(option => option.Id == providerId).ChatCompletionsUri, request.RequestUri);
            Assert.Equal(Key, request.Headers.Authorization?.Parameter);
            body = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"hosted-result-ok\"}}]}", Encoding.UTF8, "application/json")
            };
        })), new EnvironmentJobProviderKeySource(name => name == variable ? Key : "model-provider-key-sentinel"));

        var result = await worker.ExecuteAsync(Sample(providerId), CancellationToken.None);

        Assert.Equal("Completed", result.Status);
        Assert.Equal("hosted-result-ok", result.Output);
        Assert.Null(result.ErrorCode);
        Assert.DoesNotContain(Key, body, StringComparison.Ordinal);
        Assert.DoesNotContain("model-provider-key-sentinel", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void KeySource_ReadsOnlyTheFixedVariableForTheSelectedProvider()
    {
        var reads = new List<string>();
        var source = new EnvironmentJobProviderKeySource(name =>
        {
            reads.Add(name);
            return name == "MODEL_API_KEY" ? Key : null;
        });

        Assert.Null(source.Resolve("groq"));
        Assert.Null(source.Resolve("local-ollama"));
        Assert.Null(source.Resolve("disabled"));
        Assert.Equal(["HIC_PROVIDER_KEY_GROQ"], reads);
        Assert.Null(new EnvironmentJobProviderKeySource(_ => "short").Resolve("gemini"));
    }

    [Fact]
    public async Task PhaseTwoProvider_IsNotSelectableOnTheWorker()
    {
        var calls = 0;
        var keys = new RecordingKeys(Key);
        var worker = new PersonalJobWorker(new JobProviderClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })), keys);

        var result = await worker.ExecuteAsync(Sample("local-ollama"), CancellationToken.None);

        Assert.Equal("provider-not-selectable", result.ErrorCode);
        Assert.Equal(0, calls);
        Assert.Empty(keys.Ids);
    }

    private static PersonalJobQueueMessage Sample(string? providerId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), providerId ?? "", "Fix login", "Cover the form.");

    private sealed class RecordingKeys(string? value) : IJobProviderKeySource
    {
        public List<string> Ids { get; } = [];
        public string? Resolve(string providerId)
        {
            Ids.Add(providerId);
            return value;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}

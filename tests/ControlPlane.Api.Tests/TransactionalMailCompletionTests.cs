using ControlPlane.Api.TransactionalMail;

namespace ControlPlane.Api.Tests;

public sealed class TransactionalMailCompletionTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static MailIntent Intent(string locale = "en") =>
        MailIntent.CreatePasswordReset("owner@example.test", locale, "completion-test-key-0001",
            Now.AddMinutes(20), "https://auth.example.test/?reset_token=synthetic-secret", "<Ada>&") with
        { RecipientUserId = Owner };

    private static CaptureTransactionalMailSink Sink(IMailDeliveryStore store) =>
        new(store, "Test", true, "https://auth.example.test", new Clock());

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public void AllTemplatesHaveLocalizedAccessibleEscapedHtmlAndText(string locale)
    {
        var renderer = new TransactionalMailTemplateRenderer("https://auth.example.test");
        var intents = new[]
        {
            Intent(locale),
            MailIntent.CreatePasswordChanged("owner@example.test", locale, "completion-change-0001", Now, "<Ada>&"),
            MailIntent.CreateVerifiedWelcome("owner@example.test", locale, "completion-welcome-0001", Now.AddHours(1), "<Ada>&")
        };
        foreach (var intent in intents)
        {
            var mail = renderer.Render(intent);
            Assert.StartsWith("HIC", mail.Subject);
            Assert.Contains(intent.TemplateKey switch
            {
                TransactionalMailTemplateKeys.PasswordReset => locale == "tr" ? "şifre sıfırlama" : "password reset",
                TransactionalMailTemplateKeys.PasswordChanged => locale == "tr" ? "şifresi değiştirildi" : "password changed",
                _ => locale == "tr" ? "hoş geldiniz" : "welcome"
            }, mail.Subject);
            Assert.Contains(locale == "tr" ? "Merhaba" : "Hello", mail.PlainTextBody);
            Assert.Contains($"lang=\"{locale}\"", mail.HtmlBody);
            Assert.Contains("&lt;Ada&gt;&amp;", mail.HtmlBody);
            Assert.DoesNotContain("<Ada>", mail.HtmlBody);
            Assert.Contains("<Ada>&", mail.PlainTextBody);
            Assert.DoesNotContain("synthetic-secret", mail.ToString());
            Assert.DoesNotContain("owner@example.test", intent.ToString());
            Assert.DoesNotContain("synthetic-secret", intent.ToString());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\r")]
    public void NullAndInvalidSafeFieldsFailWithRedactedValidation(string? value)
    {
        var renderer = new TransactionalMailTemplateRenderer("https://auth.example.test");
        var intent = Intent();
        foreach (var invalid in new[]
        {
            intent with { Recipient = value! },
            intent with { IdempotencyKey = value! },
            intent with { Locale = value! },
            intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["resetUrl"] = value! } },
            intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["displayName"] = value! } },
            intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["resetExpiresAtUtc"] = value! } }
        })
            Assert.Throws<TransactionalMailValidationException>(() => renderer.Render(invalid));
    }

    [Theory]
    [InlineData("https://auth.example.test/\r?reset_token=synthetic-secret")]
    [InlineData(" https://auth.example.test/?reset_token=synthetic-secret")]
    [InlineData("https://auth.example.test/?reset_token=synthetic-secret\t")]
    public void RawUrlWhitespaceIsRejected(string url)
    {
        var intent = Intent();
        intent = intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["resetUrl"] = url } };
        Assert.Throws<TransactionalMailValidationException>(() =>
            new TransactionalMailTemplateRenderer("https://auth.example.test").Render(intent));
    }

    [Fact]
    public async Task StoreSurvivesSenderRestartAndScopesReadsWithoutPersistingBodies()
    {
        var store = new InMemoryMailDeliveryStore();
        var intent = Intent();
        var sink = Sink(store);
        Assert.Equal(TransactionalMailSendStatus.Captured, (await sink.SendAsync(intent)).Status);
        Assert.Equal(TransactionalMailSendStatus.Duplicate, (await Sink(store).SendAsync(intent)).Status);
        var state = Assert.Single(await store.ReadForUserAsync(Owner));
        Assert.Equal(MailDeliveryStatus.Captured, state.Status);
        Assert.Equal(1, state.Attempts);
        Assert.Equal(intent.CorrelationId, state.CorrelationId);
        Assert.Empty(await store.ReadForUserAsync(Guid.NewGuid()));
        Assert.DoesNotContain("owner@example.test", state.ToString());
        Assert.DoesNotContain("synthetic-secret", state.ToString());
    }

    [Fact]
    public async Task ConcurrentConflictingIntentsFailClosedAcrossSenders()
    {
        var store = new InMemoryMailDeliveryStore();
        var sinks = new[] { Sink(store), Sink(store) };
        var original = Intent();
        var conflicting = original with { Recipient = "different@example.test" };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 64).Select(index => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                return (await sinks[index % 2].SendAsync(index % 2 == 0 ? original : conflicting)).Status.ToString();
            }
            catch (TransactionalMailValidationException) { return "conflict"; }
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.Single(results, value => value == nameof(TransactionalMailSendStatus.Captured));
        Assert.Equal(32, results.Count(value => value == "conflict"));
        Assert.Single(sinks.SelectMany(sink => sink.Captures));
    }

    [Fact]
    public async Task ExpiryCancellationAndMissingOwnerDoNotCapture()
    {
        var store = new InMemoryMailDeliveryStore();
        var sink = Sink(store);
        await Assert.ThrowsAsync<TransactionalMailValidationException>(() =>
            sink.SendAsync(Intent() with { SemanticExpiresAtUtc = Now }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sink.SendAsync(Intent(), new CancellationToken(true)));
        await Assert.ThrowsAsync<TransactionalMailValidationException>(() =>
            sink.SendAsync(Intent() with { RecipientUserId = Guid.Empty }));
        Assert.Empty(sink.Captures);
        Assert.Empty(await store.ReadForUserAsync(Owner));
    }

    [Fact]
    public async Task PendingStateNeverAutomaticallyResends()
    {
        var store = new InMemoryMailDeliveryStore();
        var intent = Intent();
        await store.ClaimAsync(MailDeliveryState.Create(intent, Now));
        var sink = Sink(store);
        Assert.Equal(TransactionalMailSendStatus.Pending, (await sink.SendAsync(intent)).Status);
        Assert.Empty(sink.Captures);
    }

    [Fact]
    public async Task KnownCaptureFailureHasFixedCodeAndBoundedExplicitRetries()
    {
        var store = new InMemoryMailDeliveryStore();
        var intent = Intent();
        var state = MailDeliveryState.Create(intent, Now);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var claim = await store.ClaimAsync(state);
            Assert.True(claim.Acquired);
            await store.CompleteAsync(state.DeliveryKeyHash, MailDeliveryStatus.Failed, Now);
            Assert.Equal(attempt, Assert.Single(await store.ReadForUserAsync(Owner)).Attempts);
        }
        Assert.False((await store.ClaimAsync(state)).Acquired);
        var failed = Assert.Single(await store.ReadForUserAsync(Owner));
        Assert.Equal("capture_failed", failed.FailureCode);
        Assert.Equal(TransactionalMailSendStatus.Failed, (await Sink(store).SendAsync(intent)).Status);
    }

    [Fact]
    public async Task CancellationAfterClaimIsKnownUnsentAndCanBeRetriedWithoutLeakingFailures()
    {
        var backing = new InMemoryMailDeliveryStore();
        using var cancellation = new CancellationTokenSource();
        var store = new CancelAfterClaimStore(backing, cancellation);
        var sink = Sink(store);
        var intent = Intent();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sink.SendAsync(intent, cancellation.Token));
        Assert.Empty(sink.Captures);
        var failed = Assert.Single(await backing.ReadForUserAsync(Owner));
        Assert.Equal(MailDeliveryStatus.Failed, failed.Status);
        Assert.Equal("capture_failed", failed.FailureCode);
        // Same intent (including its opaque correlation), not a newly created request.
        Assert.Equal(TransactionalMailSendStatus.Captured, (await Sink(backing).SendAsync(intent)).Status);
        Assert.Equal(2, Assert.Single(await backing.ReadForUserAsync(Owner)).Attempts);
    }

    private sealed class CancelAfterClaimStore(InMemoryMailDeliveryStore backing, CancellationTokenSource cancellation)
        : IMailDeliveryStore
    {
        public async Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default)
        {
            var claim = await backing.ClaimAsync(proposed, cancellationToken);
            cancellation.Cancel();
            return claim;
        }
        public Task CompleteAsync(string key, MailDeliveryStatus status, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            backing.CompleteAsync(key, status, now, cancellationToken);
        public Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
            backing.ReadForUserAsync(userId, cancellationToken);
    }

    [Fact]
    public async Task CallerMutationCannotChangeCapturedContentOrBypassConflict()
    {
        var original = Intent();
        var values = new Dictionary<string, string>(original.Placeholders);
        var intent = original with { Placeholders = values };
        var sink = Sink(new InMemoryMailDeliveryStore());
        await sink.SendAsync(intent);
        values["displayName"] = "Different";
        Assert.Equal("<Ada>&", Assert.Single(sink.Captures).Intent.Placeholders["displayName"]);
        await Assert.ThrowsAsync<TransactionalMailValidationException>(() => sink.SendAsync(intent));
    }

    [Fact]
    public async Task AmbiguousCompletionStaysPendingAndNeverResendsOrExposesExceptionText()
    {
        var backing = new InMemoryMailDeliveryStore();
        var intent = Intent();
        var sink = Sink(new AmbiguousCompletionStore(backing));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sink.SendAsync(intent));
        Assert.DoesNotContain("synthetic-secret", error.ToString());
        Assert.Single(sink.Captures);
        Assert.Equal(MailDeliveryStatus.Pending, Assert.Single(await backing.ReadForUserAsync(Owner)).Status);
        var restarted = Sink(backing);
        Assert.Equal(TransactionalMailSendStatus.Pending, (await restarted.SendAsync(intent)).Status);
        Assert.Empty(restarted.Captures);
    }

    private sealed class AmbiguousCompletionStore(InMemoryMailDeliveryStore backing) : IMailDeliveryStore
    {
        public Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default) =>
            backing.ClaimAsync(proposed, cancellationToken);
        public Task CompleteAsync(string key, MailDeliveryStatus status, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("synthetic-secret");
        public Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
            backing.ReadForUserAsync(userId, cancellationToken);
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    public void EveryTemplateRejectsMissingUnexpectedNullAndOversizePlaceholders(string locale)
    {
        var renderer = new TransactionalMailTemplateRenderer("https://auth.example.test");
        var intents = new[]
        {
            Intent(locale),
            MailIntent.CreatePasswordChanged("owner@example.test", locale, "validation-changed-0001", Now, "Ada"),
            MailIntent.CreateVerifiedWelcome("owner@example.test", locale, "validation-welcome-0001", Now.AddHours(1), "Ada")
        };
        foreach (var intent in intents)
        {
            var missing = new Dictionary<string, string>(intent.Placeholders);
            missing.Remove("displayName");
            var invalid = new[]
            {
                intent with { Placeholders = missing },
                intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["extra"] = "synthetic-secret" } },
                intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["displayName"] = null! } },
                intent with { Placeholders = new Dictionary<string, string>(intent.Placeholders) { ["displayName"] = new string('x', 101) } },
                intent with { IdempotencyKey = new string('x', 129) },
                intent with { Recipient = new string('x', 255) + "@example.test" },
                intent with { Placeholders = null! },
                intent with { CorrelationId = Guid.Empty },
                intent with { TemplateKey = "synthetic-secret" }
            };
            foreach (var item in invalid)
            {
                var error = Assert.Throws<TransactionalMailValidationException>(() => renderer.Render(item));
                Assert.DoesNotContain("synthetic-secret", error.ToString());
            }
        }
        var reset = Intent(locale);
        foreach (var key in new[] { "resetUrl", "resetExpiresAtUtc" })
            Assert.Throws<TransactionalMailValidationException>(() => renderer.Render(reset with
            { Placeholders = new Dictionary<string, string>(reset.Placeholders) { [key] = new string('x', 2049) } }));
    }

    [Theory]
    [InlineData(null, "en")]
    [InlineData("de, tr-TR;q=0.8, en;q=0.7", "tr")]
    [InlineData("tr;q=0,en-US", "en")]
    [InlineData("ar", "en")]
    [InlineData("invalid;q=oops,TR", "tr")]
    public void LocaleSelectionIsBoundedToSupportedLanguages(string? header, string expected) =>
        Assert.Equal(expected, PasswordRecoveryEndpoints.SelectLocale(header));
}

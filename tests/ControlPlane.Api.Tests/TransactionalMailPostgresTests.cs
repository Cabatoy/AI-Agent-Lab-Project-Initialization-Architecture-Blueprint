using ControlPlane.Api.TransactionalMail;
using Dapper;

namespace ControlPlane.Api.Tests;

public sealed class TransactionalMailPostgresTests
{
    [PostgresFact]
    public async Task DurableClaimsArbitrateConcurrentRetriesConflictsAndSenderRestarts()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, db) =>
        {
            var owner = (await UserIdentityStore.CreateAsync(cs, "mail-owner@example.test", "mail-owner")).Identity!;
            var other = (await UserIdentityStore.CreateAsync(cs, "mail-other@example.test", "mail-other")).Identity!;
            var intent = MailIntent.CreatePasswordChanged(owner.NormalizedEmail, "en", "durable-mail-retry-0001",
                DateTimeOffset.UtcNow, "Owner") with { RecipientUserId = owner.Id };
            var stores = new[] { new PostgresMailDeliveryStore(cs), new PostgresMailDeliveryStore(cs) };
            var sinks = stores.Select(store => new CaptureTransactionalMailSink(store, "Test", true)).ToArray();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 32).Select(index => Task.Run(async () =>
            {
                await start.Task;
                return await sinks[index % 2].SendAsync(intent);
            })).ToArray();
            start.SetResult();
            var outcomes = await Task.WhenAll(tasks);
            Assert.Single(outcomes, result => result.Status == TransactionalMailSendStatus.Captured);
            Assert.Single(sinks.SelectMany(sink => sink.Captures));
            Assert.All(outcomes, result => Assert.Contains(result.Status, new[]
            {
                TransactionalMailSendStatus.Captured, TransactionalMailSendStatus.Duplicate, TransactionalMailSendStatus.Pending
            }));
            var restarted = new CaptureTransactionalMailSink(new PostgresMailDeliveryStore(cs), "Test", true);
            Assert.Equal(TransactionalMailSendStatus.Duplicate, (await restarted.SendAsync(intent)).Status);
            Assert.Empty(restarted.Captures);
            await Assert.ThrowsAsync<TransactionalMailValidationException>(() =>
                restarted.SendAsync(intent with { RecipientUserId = other.Id, Recipient = other.NormalizedEmail }));
            var state = Assert.Single(await stores[0].ReadForUserAsync(owner.Id));
            Assert.Equal(MailDeliveryStatus.Captured, state.Status);
            Assert.Equal(1, state.Attempts);
            Assert.Empty(await stores[0].ReadForUserAsync(other.Id));
            Assert.DoesNotContain(owner.NormalizedEmail, state.ToString());
            var columns = (await db.QueryAsync<string>("""
                select column_name from information_schema.columns
                where table_schema = current_schema() and table_name = 'hic_mail_delivery_states'
                order by column_name;
                """)).ToArray();
            Assert.Equal(new[]
            {
                "attempts", "correlation_id", "created_at_utc", "delivery_key_hash", "fingerprint_hash",
                "recipient_user_id", "status", "template_key", "updated_at_utc", "version"
            }, columns);
        });
    }

    [PostgresFact]
    public async Task ConflictingConcurrentIntentsHaveOneWinnerAndNeverSilentlyBecomeDuplicate()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, _) =>
        {
            var owner = (await UserIdentityStore.CreateAsync(cs, "mail-owner@example.test", "mail-owner")).Identity!;
            var original = MailIntent.CreatePasswordChanged(owner.NormalizedEmail, "en", "durable-mail-conflict-0001",
                DateTimeOffset.UtcNow, "Owner") with { RecipientUserId = owner.Id };
            var conflicting = original with { Locale = "tr" };
            var sinks = Enumerable.Range(0, 2).Select(_ =>
                new CaptureTransactionalMailSink(new PostgresMailDeliveryStore(cs), "Test", true)).ToArray();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 32).Select(index => Task.Run(async () =>
            {
                await start.Task;
                try { return (await sinks[index % 2].SendAsync(index % 2 == 0 ? original : conflicting)).Status.ToString(); }
                catch (TransactionalMailValidationException) { return "conflict"; }
            })).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(tasks);
            Assert.Single(results, result => result == nameof(TransactionalMailSendStatus.Captured));
            Assert.Equal(16, results.Count(result => result == "conflict"));
            Assert.Single(sinks.SelectMany(sink => sink.Captures));
        });
    }

    [PostgresFact]
    public async Task PendingNeverResendsAndKnownUnsentFailuresHaveBoundedExplicitRetries()
    {
        await PasswordResetPostgresTests.WithTables(async (cs, _) =>
        {
            var owner = (await UserIdentityStore.CreateAsync(cs, "mail-owner@example.test", "mail-owner")).Identity!;
            var intent = MailIntent.CreatePasswordChanged(owner.NormalizedEmail, "en", "durable-mail-pending-0001",
                DateTimeOffset.UtcNow, "Owner") with { RecipientUserId = owner.Id };
            var store = new PostgresMailDeliveryStore(cs);
            var state = MailDeliveryState.Create(intent, DateTimeOffset.UtcNow);
            Assert.True((await store.ClaimAsync(state)).Acquired);
            var sink = new CaptureTransactionalMailSink(new PostgresMailDeliveryStore(cs), "Test", true);
            Assert.Equal(TransactionalMailSendStatus.Pending, (await sink.SendAsync(intent)).Status);
            Assert.Empty(sink.Captures);
            await store.CompleteAsync(state.DeliveryKeyHash, MailDeliveryStatus.Failed, DateTimeOffset.UtcNow);
            for (var attempt = 2; attempt <= 3; attempt++)
            {
                Assert.True((await store.ClaimAsync(state)).Acquired);
                await store.CompleteAsync(state.DeliveryKeyHash, MailDeliveryStatus.Failed, DateTimeOffset.UtcNow);
            }
            Assert.Equal(TransactionalMailSendStatus.Failed, (await sink.SendAsync(intent)).Status);
            var failed = Assert.Single(await store.ReadForUserAsync(owner.Id));
            Assert.Equal(3, failed.Attempts);
            Assert.Equal("capture_failed", failed.FailureCode);
            Assert.Empty(sink.Captures);
        });
    }
}

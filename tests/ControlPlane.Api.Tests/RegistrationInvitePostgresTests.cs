using System.Security.Cryptography;
using Dapper;

namespace ControlPlane.Api.Tests;

[Trait("Category", "PostgreSQLIntegration")]
public class RegistrationInvitePostgresTests
{
    [PostgresFact]
    public Task ConcurrentRedemptionCreatesOneAccountAndCredential() =>
        WithStore(async (connectionString, _, store) =>
        {
            var token = await store.IssueAsync(" ALICE@example.test ");
            Assert.NotNull(token);
            var outcomes = await Task.WhenAll(
                store.RedeemAsync(token, "alice-one", "synthetic-password"),
                store.RedeemAsync(token, "alice-two", "synthetic-password"));
            Assert.Single(outcomes, outcome => outcome);

            var account = await UserIdentityStore.FindByIdentifierAsync(connectionString, "alice@example.test");
            Assert.NotNull(account);
            Assert.True(await LocalCredentialStore.VerifyAsync(connectionString, account.Id, "synthetic-password"));
            Assert.False(await store.RedeemAsync(token, "alice-three", "synthetic-password"));
        });

    [PostgresFact]
    public Task DuplicateUsernameRollsBackRedemptionAndExpiredTokenIsRejected() =>
        WithStore(async (connectionString, connection, store) =>
        {
            await UserIdentityStore.CreateAsync(connectionString, "existing@example.test", "existing");
            var token = await store.IssueAsync("new@example.test");
            Assert.NotNull(token);
            Assert.False(await store.RedeemAsync(token, " EXISTING ", "synthetic-password"));
            Assert.Null(await UserIdentityStore.FindByEmailAsync(connectionString, "new@example.test"));
            Assert.True(await store.RedeemAsync(token, "new-user", "synthetic-password"));

            Assert.Null(await store.IssueAsync("invalid@localhost"));
            var expired = await store.IssueAsync("expired@example.test");
            await connection.ExecuteAsync("""
                update hic_registration_invites set expires_at_utc = clock_timestamp() - interval '1 second'
                where normalized_email = 'expired@example.test';
                """);
            Assert.False(await store.RedeemAsync(expired, "expired", "synthetic-password"));
        });

    [PostgresFact]
    public Task SeparateInvitesForSameEmailCreateOnlyOneAccount() =>
        WithStore(async (connectionString, connection, store) =>
        {
            var first = await store.IssueAsync("alice@example.test");
            var second = await store.IssueAsync(" ALICE@EXAMPLE.TEST ");
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.NotEqual(first, second);

            var outcomes = await Task.WhenAll(
                store.RedeemAsync(first, "alice-one", "first-synthetic-password"),
                store.RedeemAsync(second, "alice-two", "second-synthetic-password"));
            Assert.Single(outcomes, outcome => outcome);

            var account = await UserIdentityStore.FindByEmailAsync(connectionString, "alice@example.test");
            Assert.NotNull(account);
            Assert.Equal(outcomes[0] ? "alice-one" : "alice-two", account.NormalizedUsername);
            Assert.True(await LocalCredentialStore.VerifyAsync(connectionString, account.Id,
                outcomes[0] ? "first-synthetic-password" : "second-synthetic-password"));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "select count(*)::int from hic_registration_invites where redeemed_at_utc is not null;"));
        });

    private static Task WithStore(Func<string, Npgsql.NpgsqlConnection, RegistrationInviteStore, Task> test) =>
        TaskTransitionPostgresTests.WithDatabase(async (connectionString, connection, _) =>
        {
            await connection.ExecuteAsync(UserIdentitySchema.MigrationSql);
            try
            {
                await connection.ExecuteAsync(LocalCredentialSchema.MigrationSql);
                await connection.ExecuteAsync(RegistrationInviteSchema.MigrationSql);
                await test(connectionString, connection, new RegistrationInviteStore(connectionString,
                    RandomNumberGenerator.GetBytes(32)));
            }
            finally
            {
                await connection.ExecuteAsync("drop table if exists hic_registration_invites restrict;");
                await connection.ExecuteAsync("drop table if exists local_password_credentials restrict;");
                await connection.ExecuteAsync("drop table if exists user_identities restrict;");
            }
        });
}

using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace ControlPlane.Api.TransactionalMail;

internal enum MailDeliveryStatus { Pending, Captured, Failed }

// Allowlisted metadata only. Never add addresses, names, content, tokens or exception details.
internal sealed record MailDeliveryState(
    string DeliveryKeyHash, string FingerprintHash, Guid CorrelationId, Guid RecipientUserId,
    string TemplateKey, int Version, MailDeliveryStatus Status, int Attempts,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc)
{
    public string? FailureCode => Status == MailDeliveryStatus.Failed ? "capture_failed" : null;

    internal static MailDeliveryState Create(MailIntent intent, DateTimeOffset now) => new(
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent.IdempotencyKey))),
        intent.Fingerprint(), intent.CorrelationId, intent.RecipientUserId, intent.TemplateKey,
        intent.Version, MailDeliveryStatus.Pending, 1, now.UtcDateTime, now.UtcDateTime);
}

internal sealed record MailDeliveryClaim(bool Acquired, MailDeliveryState State);

internal interface IMailDeliveryStore
{
    Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default);
    Task CompleteAsync(string deliveryKeyHash, MailDeliveryStatus status, DateTimeOffset now,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

internal sealed class InMemoryMailDeliveryStore : IMailDeliveryStore
{
    private readonly Dictionary<string, MailDeliveryState> _states = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_states.TryGetValue(proposed.DeliveryKeyHash, out var existing))
            {
                _states.Add(proposed.DeliveryKeyHash, proposed);
                return Task.FromResult(new MailDeliveryClaim(true, proposed));
            }
            var claim = MailDeliveryClaims.Existing(existing, proposed);
            if (claim.Acquired)
                _states[proposed.DeliveryKeyHash] = claim.State;
            return Task.FromResult(claim);
        }
    }

    public Task CompleteAsync(string deliveryKeyHash, MailDeliveryStatus status, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var state = _states[deliveryKeyHash];
            if (state.Status != MailDeliveryStatus.Pending || status == MailDeliveryStatus.Pending)
                throw new InvalidOperationException("Invalid mail delivery state transition.");
            _states[deliveryKeyHash] = state with { Status = status, UpdatedAtUtc = now.UtcDateTime };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<MailDeliveryState>>(
                _states.Values.Where(state => state.RecipientUserId == userId).ToArray());
    }
}

internal static class MailDeliveryClaims
{
    internal static MailDeliveryClaim Existing(MailDeliveryState existing, MailDeliveryState proposed)
    {
        if (existing.FingerprintHash != proposed.FingerprintHash)
            throw new TransactionalMailValidationException("Idempotency conflict; mail content withheld.");
        if (existing.Status == MailDeliveryStatus.Failed && existing.Attempts < 3)
            return new(true, existing with
            {
                Status = MailDeliveryStatus.Pending,
                Attempts = existing.Attempts + 1,
                UpdatedAtUtc = proposed.UpdatedAtUtc
            });
        return new(false, existing);
    }
}

internal sealed class PostgresMailDeliveryStore(string connectionString) : IMailDeliveryStore
{
    private const string Columns = """
        delivery_key_hash as DeliveryKeyHash, fingerprint_hash as FingerprintHash,
        correlation_id as CorrelationId, recipient_user_id as RecipientUserId,
        template_key as TemplateKey, version as Version, status as Status, attempts as Attempts,
        created_at_utc as CreatedAtUtc, updated_at_utc as UpdatedAtUtc
        """;

    public async Task<MailDeliveryClaim> ClaimAsync(MailDeliveryState proposed, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var inserted = await connection.ExecuteAsync(new CommandDefinition("""
            insert into hic_mail_delivery_states
                (delivery_key_hash, fingerprint_hash, correlation_id, recipient_user_id, template_key,
                 version, status, attempts, created_at_utc, updated_at_utc)
            values (@DeliveryKeyHash, @FingerprintHash, @CorrelationId, @RecipientUserId, @TemplateKey,
                    @Version, 0, 1, @CreatedAtUtc, @UpdatedAtUtc)
            on conflict (delivery_key_hash) do nothing;
            """, proposed, transaction, cancellationToken: cancellationToken));
        MailDeliveryClaim claim;
        if (inserted == 1)
            claim = new(true, proposed);
        else
        {
            // Global key lookup is internal arbitration, never an account-facing read.
            var existing = await connection.QuerySingleAsync<MailDeliveryState>(new CommandDefinition(
                $"select {Columns} from hic_mail_delivery_states where delivery_key_hash = @DeliveryKeyHash for update;",
                proposed, transaction, cancellationToken: cancellationToken));
            claim = MailDeliveryClaims.Existing(existing, proposed);
            if (claim.Acquired)
                await connection.ExecuteAsync(new CommandDefinition("""
                    update hic_mail_delivery_states set status = 0, attempts = @Attempts, updated_at_utc = @UpdatedAtUtc
                    where delivery_key_hash = @DeliveryKeyHash and recipient_user_id = @RecipientUserId;
                    """, claim.State, transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
        return claim;
    }

    public async Task CompleteAsync(string deliveryKeyHash, MailDeliveryStatus status, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (status is not (MailDeliveryStatus.Captured or MailDeliveryStatus.Failed))
            throw new InvalidOperationException("Invalid mail delivery state transition.");
        await using var connection = new NpgsqlConnection(connectionString);
        if (await connection.ExecuteAsync(new CommandDefinition("""
            update hic_mail_delivery_states set status = @status, updated_at_utc = @now
            where delivery_key_hash = @deliveryKeyHash and status = 0;
            """, new { deliveryKeyHash, status = (int)status, now }, cancellationToken: cancellationToken)) != 1)
            throw new InvalidOperationException("Invalid mail delivery state transition.");
    }

    public async Task<IReadOnlyList<MailDeliveryState>> ReadForUserAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        return (await connection.QueryAsync<MailDeliveryState>(new CommandDefinition(
            $"select {Columns} from hic_mail_delivery_states where recipient_user_id = @userId order by created_at_utc;",
            new { userId }, cancellationToken: cancellationToken))).ToArray();
    }
}

internal static class MailDeliverySchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(MailDeliverySchema).Assembly.GetManifestResourceStream("MailDeliveryMigration")
                ?? throw new InvalidOperationException("Mail delivery migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

using System.Security.Cryptography;
using Dapper;
using Npgsql;
using ControlPlane.Api.TransactionalMail;

internal sealed class RegistrationInviteStore
{
    private readonly string _connectionString;
    private readonly byte[] _key;

    internal RegistrationInviteStore(string connectionString, byte[] key)
    {
        if (key.Length != 32 || key.All(value => value == key[0]))
            throw new ArgumentException("A dedicated 32-byte registration key is required.", nameof(key));

        _connectionString = connectionString;
        _key = (byte[])key.Clone();
    }

    internal async Task<string?> IssueAsync(string? email, CancellationToken cancellationToken = default)
    {
        var recipient = UserIdentityStore.NormalizeEmail(email);
        if (recipient is null || !UserIdentityStore.IsValidEmail(recipient) ||
            !TransactionalMailTemplateRenderer.IsValidRecipient(recipient))
            return null;

        var token = RandomNumberGenerator.GetBytes(32);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition("""
            insert into hic_registration_invites (verifier, normalized_email, expires_at_utc)
            values (@verifier, @recipient, clock_timestamp() + interval '24 hours');
            """, new { verifier = HMACSHA256.HashData(_key, token), recipient }, cancellationToken: cancellationToken));
        return Convert.ToBase64String(token);
    }

    internal async Task<bool> RedeemAsync(string? token, string? username, string? password,
        CancellationToken cancellationToken = default)
    {
        var normalizedUsername = UserIdentityStore.NormalizeUsername(username);
        if (normalizedUsername is null || normalizedUsername.Contains('@') ||
            password is not { Length: >= 12 and <= 1024 } || token is not { Length: 44 })
            return false;

        var decoded = new byte[32];
        if (!Convert.TryFromBase64String(token, decoded, out var written) || written != decoded.Length ||
            Convert.ToBase64String(decoded) != token)
            return false;

        var verifier = HMACSHA256.HashData(_key, decoded);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var recipient = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            update hic_registration_invites set redeemed_at_utc = clock_timestamp()
            where verifier = @verifier and redeemed_at_utc is null and expires_at_utc > clock_timestamp()
            returning normalized_email;
            """, new { verifier }, transaction, cancellationToken: cancellationToken));
        if (recipient is null)
            return false;

        var userId = Guid.NewGuid();
        var inserted = await connection.ExecuteAsync(new CommandDefinition("""
            insert into user_identities (id, normalized_email, normalized_username)
            values (@userId, @recipient, @normalizedUsername)
            on conflict do nothing;
            """, new { userId, recipient, normalizedUsername }, transaction, cancellationToken: cancellationToken));
        if (inserted != 1)
            return false;

        await connection.ExecuteAsync(new CommandDefinition("""
            insert into local_password_credentials (user_id, password_hash)
            values (@userId, @hash);
            """, new { userId, hash = LocalCredentialStore.HashPassword(password) }, transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

internal static class RegistrationInviteSchema
{
    internal static string MigrationSql
    {
        get
        {
            using var stream = typeof(RegistrationInviteSchema).Assembly.GetManifestResourceStream("RegistrationInviteMigration")
                ?? throw new InvalidOperationException("Registration invite migration resource is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

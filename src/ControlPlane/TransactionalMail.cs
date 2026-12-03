using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ControlPlane.Api.TransactionalMail;

public sealed record MailIntent
{
    public const int ContractVersion = 1;

    public required int Version { get; init; }
    public required string TemplateKey { get; init; }
    public required string Recipient { get; init; }
    public required string Locale { get; init; }
    public required string IdempotencyKey { get; init; }
    public required DateTimeOffset SemanticExpiresAtUtc { get; init; }
    public required IReadOnlyDictionary<string, string> Placeholders { get; init; }
    public Guid RecipientUserId { get; init; }
    public Guid CorrelationId { get; init; } = Guid.NewGuid();

    public override string ToString() => "MailIntent { content = [redacted] }";

    public static MailIntent CreatePasswordReset(
        string recipient,
        string locale,
        string idempotencyKey,
        DateTimeOffset resetExpiresAtUtc,
        string resetUrl,
        string displayName)
    {
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["displayName"] = displayName,
            ["resetUrl"] = resetUrl,
            ["resetExpiresAtUtc"] = resetExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture)
        };
        return new MailIntent
        {
            Version = ContractVersion,
            TemplateKey = TransactionalMailTemplateKeys.PasswordReset,
            Recipient = recipient,
            Locale = locale,
            IdempotencyKey = idempotencyKey,
            SemanticExpiresAtUtc = resetExpiresAtUtc,
            Placeholders = new ReadOnlyDictionary<string, string>(placeholders)
        };
    }

    public static MailIntent CreatePasswordChanged(
        string recipient,
        string locale,
        string idempotencyKey,
        DateTimeOffset changedAtUtc,
        string displayName)
    {
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["displayName"] = displayName,
            ["changedAtUtc"] = changedAtUtc.ToString("O", CultureInfo.InvariantCulture)
        };
        return new MailIntent
        {
            Version = ContractVersion,
            TemplateKey = TransactionalMailTemplateKeys.PasswordChanged,
            Recipient = recipient,
            Locale = locale,
            IdempotencyKey = idempotencyKey,
            SemanticExpiresAtUtc = changedAtUtc.AddDays(1),
            Placeholders = new ReadOnlyDictionary<string, string>(placeholders)
        };
    }

    // Rendering only: no verification policy or verified-event integration is implied.
    public static MailIntent CreateVerifiedWelcome(string recipient, string locale, string idempotencyKey,
        DateTimeOffset expiresAtUtc, string displayName) => new()
    {
        Version = ContractVersion,
        TemplateKey = TransactionalMailTemplateKeys.VerifiedWelcome,
        Recipient = recipient,
        Locale = locale,
        IdempotencyKey = idempotencyKey,
        SemanticExpiresAtUtc = expiresAtUtc,
        Placeholders = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string> { ["displayName"] = displayName })
    };

    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version, TemplateKey, RecipientUserId, CorrelationId, Recipient, Locale,
            Expiry = SemanticExpiresAtUtc.ToUniversalTime(),
            Values = Placeholders.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
        })));
}

public static class TransactionalMailTemplateKeys
{
    public const string PasswordReset = "hic.password-reset";
    public const string PasswordChanged = "hic.password-changed";
    public const string VerifiedWelcome = "hic.verified-welcome";
}

public sealed record CapturedMail(
    string Subject,
    string HtmlBody,
    string PlainTextBody,
    MailIntent Intent)
{
    public override string ToString() => "CapturedMail { content = [redacted] }";
}

public enum TransactionalMailSendStatus
{
    Captured,
    Duplicate,
    Pending,
    Failed
}

public sealed record TransactionalMailSendResult(
    TransactionalMailSendStatus Status,
    string IdempotencyKey)
{
    public override string ToString() => $"TransactionalMailSendResult {{ Status = {Status} }}";
}

public interface ITransactionalMailSender
{
    bool IsConfigured { get; }

    Task<TransactionalMailSendResult> SendAsync(
        MailIntent intent,
        CancellationToken cancellationToken = default);
}

public sealed class TransactionalMailValidationException : ArgumentException
{
    public TransactionalMailValidationException(string message) : base(message) { }
}

public sealed class TransactionalMailTemplateRenderer
{
    private readonly Uri? _trustedResetOrigin;

    public TransactionalMailTemplateRenderer(string? trustedResetOrigin = null)
    {
        // Without a configured HTTPS origin, reset mail must fail closed.
        if (Uri.TryCreate(trustedResetOrigin, UriKind.Absolute, out var origin) &&
            origin.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(origin.UserInfo) &&
            origin.AbsolutePath == "/" &&
            string.IsNullOrEmpty(origin.Query) &&
            string.IsNullOrEmpty(origin.Fragment))
            _trustedResetOrigin = origin;
    }

    private static readonly Regex EmailPattern =
        new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant);
    private static readonly Regex IdempotencyPattern =
        new(@"\A[A-Za-z0-9][A-Za-z0-9._:-]{15,127}\z", RegexOptions.CultureInvariant);

    public CapturedMail Render(MailIntent intent)
    {
        if (intent is null || intent.Placeholders is null)
            throw new TransactionalMailValidationException("Mail intent and placeholders are required.");
        if (intent.Placeholders.Count > 3)
            throw new TransactionalMailValidationException("Missing or unexpected template placeholders.");
        // Never retain caller-owned mutable dictionaries in a capture or fingerprint.
        intent = intent with
        {
            Placeholders = new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(intent.Placeholders, StringComparer.Ordinal))
        };
        ValidateIntent(intent);

        var locale = intent.Locale.ToLowerInvariant();
        var displayName = intent.Placeholders["displayName"];

        if (intent.TemplateKey == TransactionalMailTemplateKeys.PasswordReset)
        {
            var resetUrl = intent.Placeholders["resetUrl"];
            var resetExpires = ParseRequiredDate(intent.Placeholders["resetExpiresAtUtc"], "resetExpiresAtUtc");
            var subject = locale == "tr"
                ? "HIC şifre sıfırlama"
                : "HIC password reset";
            var safeName = EscapePlainText(displayName);
            var safeUrl = resetUrl;

            var html = locale == "tr"
                ? $"""
                   <html lang="tr"><body style="font-family:Arial,sans-serif;color:#172033">
                   <h1>Şifrenizi sıfırlayın</h1>
                   <p>Merhaba {EscapeHtml(safeName)},</p>
                   <p>HIC hesabınız için şifre sıfırlama talebini aldık.</p>
                   <p><a href="{EscapeHtml(safeUrl)}">Şifremi sıfırla</a></p>
                   <p>Bu bağlantı {EscapeHtml(resetExpires.ToString("u", CultureInfo.InvariantCulture))} tarihine kadar geçerlidir.</p>
                   </body></html>
                   """
                : $"""
                   <html lang="en"><body style="font-family:Arial,sans-serif;color:#172033">
                   <h1>Reset your password</h1>
                   <p>Hello {EscapeHtml(safeName)},</p>
                   <p>We received a password reset request for your HIC account.</p>
                   <p><a href="{EscapeHtml(safeUrl)}">Reset my password</a></p>
                   <p>This link expires at {EscapeHtml(resetExpires.ToString("u", CultureInfo.InvariantCulture))}.</p>
                   </body></html>
                   """;
            var text = locale == "tr"
                ? $"HIC şifre sıfırlama\n\nMerhaba {safeName},\n\nHIC hesabınız için şifre sıfırlama talebini aldık.\n\nŞifre sıfırlama bağlantısı: {safeUrl}\nBağlantı son kullanma: {resetExpires:u}"
                : $"HIC password reset\n\nHello {safeName},\n\nWe received a password reset request for your HIC account.\n\nReset link: {safeUrl}\nLink expires at: {resetExpires:u}";

            return new CapturedMail(subject, html, text, intent);
        }

        if (intent.TemplateKey == TransactionalMailTemplateKeys.PasswordChanged)
        {
            var changedAt = ParseRequiredDate(intent.Placeholders["changedAtUtc"], "changedAtUtc");
            var subject = locale == "tr" ? "HIC şifresi değiştirildi" : "HIC password changed";
            var safeName = EscapePlainText(displayName);
            var html = locale == "tr"
                ? $"""
                   <html lang="tr"><body style="font-family:Arial,sans-serif;color:#172033">
                   <h1>Şifreniz değiştirildi</h1>
                   <p>Merhaba {EscapeHtml(safeName)},</p>
                   <p>HIC hesabınızın şifresi {EscapeHtml(changedAt.ToString("u", CultureInfo.InvariantCulture))} tarihinde değiştirildi.</p>
                   </body></html>
                   """
                : $"""
                   <html lang="en"><body style="font-family:Arial,sans-serif;color:#172033">
                   <h1>Password changed</h1>
                   <p>Hello {EscapeHtml(safeName)},</p>
                   <p>The password for your HIC account was changed at {EscapeHtml(changedAt.ToString("u", CultureInfo.InvariantCulture))}.</p>
                   </body></html>
                   """;
            var text = locale == "tr"
                ? $"HIC şifresi değiştirildi\n\nMerhaba {safeName},\n\nHIC hesabınızın şifresi {changedAt:u} tarihinde değiştirildi."
                : $"HIC password changed\n\nHello {safeName},\n\nThe password for your HIC account was changed at {changedAt:u}.";

            return new CapturedMail(subject, html, text, intent);
        }

        if (intent.TemplateKey == TransactionalMailTemplateKeys.VerifiedWelcome)
        {
            var subject = locale == "tr" ? "HIC hesabınıza hoş geldiniz" : "HIC welcome to your account";
            var greeting = locale == "tr" ? "Merhaba" : "Hello";
            var message = locale == "tr" ? "HIC hesabınıza hoş geldiniz." : "Welcome to your HIC account.";
            return new CapturedMail(subject,
                $"<html lang=\"{locale}\"><body><h1>{EscapeHtml(subject)}</h1><p>{greeting} {EscapeHtml(displayName)},</p><p>{message}</p></body></html>",
                $"{subject}\n\n{greeting} {displayName},\n\n{message}", intent);
        }

        throw new TransactionalMailValidationException("Unknown template key.");
    }

    internal static bool IsValidRecipient(string? recipient) =>
        !string.IsNullOrEmpty(recipient) && recipient.Length <= 254 &&
        !recipient.Any(char.IsControl) && EmailPattern.IsMatch(recipient);

    private void ValidateIntent(MailIntent intent)
    {
        if (intent.Version != MailIntent.ContractVersion)
            throw new TransactionalMailValidationException("Unsupported mail contract version.");
        if (!IsValidRecipient(intent.Recipient))
            throw new TransactionalMailValidationException("Recipient is not a valid email address.");
        if (intent.Locale is not ("tr" or "en"))
            throw new TransactionalMailValidationException("Only TR/EN locales are supported.");
        if (intent.IdempotencyKey is null || intent.IdempotencyKey.Length > 128 ||
            !IdempotencyPattern.IsMatch(intent.IdempotencyKey))
            throw new TransactionalMailValidationException("Idempotency key is invalid.");
        if (intent.Placeholders is null)
            throw new TransactionalMailValidationException("Placeholders are required.");

        if (intent.TemplateKey == TransactionalMailTemplateKeys.PasswordReset)
            ValidateReset(intent);
        else if (intent.TemplateKey == TransactionalMailTemplateKeys.PasswordChanged)
            ValidateChanged(intent);
        else if (intent.TemplateKey == TransactionalMailTemplateKeys.VerifiedWelcome)
        {
            AssertExactKeys(intent.Placeholders, "displayName");
            AssertSafeText(intent.Placeholders["displayName"], "displayName", 100);
        }
        else
            throw new TransactionalMailValidationException("Unknown template key.");

        if (intent.SemanticExpiresAtUtc == default || intent.CorrelationId == Guid.Empty)
            throw new TransactionalMailValidationException("Semantic expiry is required.");
    }

    private void ValidateReset(MailIntent intent)
    {
        AssertExactKeys(intent.Placeholders, "displayName", "resetUrl", "resetExpiresAtUtc");
        AssertSafeText(intent.Placeholders["displayName"], "displayName", 100);
        var resetUrl = intent.Placeholders["resetUrl"];
        if (string.IsNullOrEmpty(resetUrl) || resetUrl.Length > 2048 ||
            resetUrl.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) ||
            !Uri.TryCreate(resetUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            _trustedResetOrigin is null ||
            !string.Equals(uri.GetLeftPart(UriPartial.Authority),
                _trustedResetOrigin.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase))
            throw new TransactionalMailValidationException("Reset URL must use the configured trusted HTTPS origin.");
        if (ParseRequiredDate(intent.Placeholders["resetExpiresAtUtc"], "resetExpiresAtUtc") != intent.SemanticExpiresAtUtc)
            throw new TransactionalMailValidationException("Reset expiry does not match intent expiry.");
    }

    private static void ValidateChanged(MailIntent intent)
    {
        AssertExactKeys(intent.Placeholders, "displayName", "changedAtUtc");
        AssertSafeText(intent.Placeholders["displayName"], "displayName", 100);
        ParseRequiredDate(intent.Placeholders["changedAtUtc"], "changedAtUtc");
    }

    private static void AssertExactKeys(IReadOnlyDictionary<string, string> placeholders, params string[] required)
    {
        if (placeholders.Count != required.Length ||
            required.Any(key => !placeholders.ContainsKey(key)))
            throw new TransactionalMailValidationException("Missing or unexpected template placeholders.");
    }

    private static void AssertSafeText(string value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength ||
            value.Any(char.IsControl))
            throw new TransactionalMailValidationException($"Placeholder {name} is missing or invalid.");
    }

    private static DateTimeOffset ParseRequiredDate(string value, string name)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || value.Any(char.IsControl) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var result))
            throw new TransactionalMailValidationException($"Placeholder {name} is missing or invalid.");
        return result;
    }

    private static string EscapeHtml(string value) => WebUtility.HtmlEncode(value);

    private static string EscapePlainText(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}

public sealed class CaptureTransactionalMailSink : ITransactionalMailSender
{
    private readonly ConcurrentDictionary<string, CapturedMail> _captures = new(StringComparer.Ordinal);
    private readonly TransactionalMailTemplateRenderer _renderer;
    private readonly IMailDeliveryStore _deliveryStore;
    private readonly TimeProvider _clock;

    public CaptureTransactionalMailSink(
        string environmentName, bool explicitlyEnabled, string? trustedResetOrigin = null,
        TimeProvider? timeProvider = null)
        : this(new InMemoryMailDeliveryStore(), environmentName, explicitlyEnabled, trustedResetOrigin, timeProvider)
    { }

    internal CaptureTransactionalMailSink(IMailDeliveryStore deliveryStore,
        string environmentName, bool explicitlyEnabled, string? trustedResetOrigin = null,
        TimeProvider? timeProvider = null)
    {
        if (explicitlyEnabled != true)
            throw new InvalidOperationException("Development capture sink requires explicit enablement.");
        if (string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Development capture sink is forbidden in Production.");
        _renderer = new TransactionalMailTemplateRenderer(trustedResetOrigin);
        _deliveryStore = deliveryStore;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyCollection<CapturedMail> Captures =>
        _captures.Values.ToArray();

    public bool IsConfigured => true;

    public async Task<TransactionalMailSendResult> SendAsync(
        MailIntent intent,
        CancellationToken cancellationToken = default)
    {
        try { return await SendCoreAsync(intent, cancellationToken); }
        catch (TransactionalMailValidationException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            throw new InvalidOperationException("Mail capture could not be confirmed; details withheld.");
        }
    }

    private async Task<TransactionalMailSendResult> SendCoreAsync(
        MailIntent intent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var captured = _renderer.Render(intent);
        intent = captured.Intent;
        if (intent.RecipientUserId == Guid.Empty || intent.SemanticExpiresAtUtc <= _clock.GetUtcNow())
            throw new TransactionalMailValidationException("Mail owner or semantic expiry is invalid.");
        var state = MailDeliveryState.Create(intent, _clock.GetUtcNow());
        var claim = await _deliveryStore.ClaimAsync(state, cancellationToken);
        if (!claim.Acquired)
            return new(claim.State.Status switch
            {
                MailDeliveryStatus.Captured => TransactionalMailSendStatus.Duplicate,
                MailDeliveryStatus.Failed => TransactionalMailSendStatus.Failed,
                _ => TransactionalMailSendStatus.Pending
            }, intent.IdempotencyKey);

        // Bodies are volatile. Metadata is NOT an outbox: pending/ambiguous results never resend.
        // A cancellation/expiry observed here is definitely before capture and can be retried explicitly.
        // Once capture starts, any ambiguous result must stay pending.
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (intent.SemanticExpiresAtUtc <= _clock.GetUtcNow())
                throw new TransactionalMailValidationException("Mail semantic expiry has elapsed.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or TransactionalMailValidationException)
        {
            await _deliveryStore.CompleteAsync(state.DeliveryKeyHash, MailDeliveryStatus.Failed,
                _clock.GetUtcNow(), CancellationToken.None);
            throw;
        }
        if (!_captures.TryAdd(state.DeliveryKeyHash, captured))
            throw new InvalidOperationException("Capture state is ambiguous; automatic resend is forbidden.");
        await _deliveryStore.CompleteAsync(state.DeliveryKeyHash, MailDeliveryStatus.Captured,
            _clock.GetUtcNow(), CancellationToken.None);
        return new(TransactionalMailSendStatus.Captured, intent.IdempotencyKey);
    }

    public void Clear() => _captures.Clear();
}

public sealed class UnconfiguredTransactionalMailSender : ITransactionalMailSender
{
    public bool IsConfigured => false;

    public Task<TransactionalMailSendResult> SendAsync(
        MailIntent intent,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "No transactional mail transport is configured. The offline capture sink is not a production transport.");
}

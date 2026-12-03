namespace ControlPlane.Api.TransactionalMail;

internal static class TransactionalMailConfiguration
{
    internal static ITransactionalMailSender Create(IConfiguration configuration, string environmentName,
        IMailDeliveryStore? deliveryStore = null)
    {
        var provider = configuration["Email:Provider"];
        if (provider is null)
        {
            var legacyCapture = configuration["HIC_MAIL_CAPTURE_ENABLED"];
            provider = legacyCapture is not null
                ? (string.Equals(legacyCapture, "true", StringComparison.OrdinalIgnoreCase) ? "InMemorySink" : "Disabled")
                : (string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase) ? "InMemorySink" : "Disabled");
        }

        return provider switch
        {
            "InMemorySink" => new CaptureTransactionalMailSink(deliveryStore ?? new InMemoryMailDeliveryStore(),
                environmentName, explicitlyEnabled: true,
                trustedResetOrigin: configuration["HIC_MAIL_TRUSTED_RESET_ORIGIN"]),
            "Disabled" => new UnconfiguredTransactionalMailSender(),
            _ => throw new InvalidOperationException("Unsupported transactional mail provider.")
        };
    }
}

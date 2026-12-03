using ControlPlane.Api.TransactionalMail;
using Microsoft.Extensions.Configuration;

namespace ControlPlane.Api.Tests;

public class TransactionalMailConfigurationTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public void LocalSinkIsDefaultInDevelopmentAndTest(string environment)
    {
        var sender = TransactionalMailConfiguration.Create(Configuration(), environment);
        Assert.IsType<CaptureTransactionalMailSink>(sender);
    }

    [Fact]
    public void ProductionDefaultsToUnconfiguredAndRejectsCapture()
    {
        Assert.False(TransactionalMailConfiguration.Create(Configuration(), "Production").IsConfigured);
        Assert.Throws<InvalidOperationException>(() =>
            TransactionalMailConfiguration.Create(Configuration(("Email:Provider", "InMemorySink")), "Production"));
    }

    [Fact]
    public void ProviderIsSelectedFromConfiguration()
    {
        Assert.False(TransactionalMailConfiguration.Create(
            Configuration(("Email:Provider", "Disabled")), "Development").IsConfigured);
        Assert.IsType<CaptureTransactionalMailSink>(TransactionalMailConfiguration.Create(
            Configuration(("Email:Provider", "InMemorySink")), "Test"));
        Assert.Throws<InvalidOperationException>(() =>
            TransactionalMailConfiguration.Create(Configuration(("Email:Provider", "unknown")), "Test"));
    }

    [Fact]
    public void LegacyExplicitDisableAndEnableAreRespected()
    {
        Assert.False(TransactionalMailConfiguration.Create(
            Configuration(("HIC_MAIL_CAPTURE_ENABLED", "false")), "Development").IsConfigured);
        Assert.IsType<CaptureTransactionalMailSink>(TransactionalMailConfiguration.Create(
            Configuration(("HIC_MAIL_CAPTURE_ENABLED", "true")), "Test"));
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(
            value => value.Key, value => (string?)value.Value)).Build();
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Tests;

public class HicAuthDataProtectionTests
{
    [Fact]
    public void DefaultKeyringUsesAppSpecificPerUserPersistentDirectory()
    {
        var userData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.False(string.IsNullOrWhiteSpace(userData));
        Assert.Equal(Path.Combine(userData, "HIC", "ControlPlane", "DataProtection-Keys"),
            HicAuthDataProtection.ResolveDirectory(null));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("relative/keyring")]
    public void ConfiguredKeyringMustBeExplicitAbsoluteDirectory(string path)
    {
        Assert.Throws<InvalidOperationException>(() => HicAuthDataProtection.ResolveDirectory(path));
    }

    [Fact]
    public void AppIdentityIsStableAndProviderSpecificTraceCannotLogDataProtectionKeys()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIC", "Tests", "keyring-options-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration[HicAuthDataProtection.DirectorySetting] = directory;
            builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager", LogLevel.Trace);
            builder.Services.Configure<LoggerFilterOptions>(options =>
                options.Rules.Add(new LoggerFilterRule("Console",
                    "microsoft.aspnetcore.dataprotection.keymanagement.xmlkeymanager", LogLevel.Trace, null)));
            HicAuthDataProtection.Configure(builder);
            using var services = builder.Services.BuildServiceProvider();
            Assert.Equal("HIC.ControlPlane.Authentication.v1",
                services.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator);
            Assert.False(services.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager").IsEnabled(LogLevel.Debug));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.*.KeyManagement.XmlKeyManager", null)]
    [InlineData("Microsoft.AspNetCore.*.KeyManagement.XmlKeyManager", "HicFilterTest")]
    [InlineData("microsoft.aspnetcore.*.keymanagement.xmlkeymanager", "HicFilterTest")]
    [InlineData(null, "HicFilterTest")]
    public void ActualDataProtectionCategoryCannotBypassSuppressionAndOtherFiltersArePreserved(
        string? pattern, string? providerName)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIC", "Tests", "keyring-filter-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration[HicAuthDataProtection.DirectorySetting] = directory;
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new FilterTestProvider());
            builder.Services.Configure<LoggerFilterOptions>(options =>
            {
                options.Rules.Clear();
                options.Rules.Add(new LoggerFilterRule(null, null, LogLevel.Trace,
                    (_, category, level) => category != "HIC.Rejected" && level != LogLevel.Information));
                options.Rules.Add(new LoggerFilterRule(providerName, pattern, LogLevel.Trace,
                    (_, category, level) => category != "HIC.Rejected" && level != LogLevel.Information));
            });
            HicAuthDataProtection.Configure(builder);
            using var services = builder.Services.BuildServiceProvider();
            var factory = services.GetRequiredService<ILoggerFactory>();
            var keys = factory.CreateLogger("Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager");
            Assert.False(keys.IsEnabled(LogLevel.Debug), "Data Protection Debug logging must remain disabled.");
            Assert.False(keys.IsEnabled(LogLevel.Trace), "Data Protection Trace logging must remain disabled.");
            Assert.False(keys.IsEnabled(LogLevel.Error), "Data Protection logging must remain disabled at every level.");
            var unrelated = factory.CreateLogger("HIC.Allowed");
            Assert.True(unrelated.IsEnabled(LogLevel.Trace));
            Assert.True(unrelated.IsEnabled(LogLevel.Warning));
            Assert.False(unrelated.IsEnabled(LogLevel.Information));
            Assert.False(factory.CreateLogger("HIC.Rejected").IsEnabled(LogLevel.Debug));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [ProviderAlias("HicFilterTest")]
    private sealed class FilterTestProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new FilterTestLogger();
        public void Dispose() { }
    }

    private sealed class FilterTestLogger : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}

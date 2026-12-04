using Microsoft.Extensions.Configuration;
using PedagoraPilot.Api;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class ObservabilitySchemaBootstrapTests
{
    [Fact]
    public void Uses_effective_sink_connection_instead_of_business_database()
    {
        var configuration = Build("Host=logging;Database=logs");
        Assert.Equal(new[] { "Host=logging;Database=logs" }, ObservabilitySchemaBootstrap.GetSinkConnectionStrings(configuration));
    }

    [Fact]
    public void Resolves_named_connection_string()
    {
        var configuration = Build("Logging");
        Assert.Equal(new[] { "Host=logging;Database=logs" }, ObservabilitySchemaBootstrap.GetSinkConnectionStrings(configuration));
    }

    [Theory]
    [InlineData("Console", "observability", "true")]
    [InlineData("PostgreSQL", "other", "true")]
    [InlineData("PostgreSQL", "observability", "false")]
    public void Does_not_initialize_unrelated_or_manually_managed_sinks(string name, string schema, string autoCreate)
    {
        var configuration = Build("Logging", name, schema, autoCreate);
        Assert.Empty(ObservabilitySchemaBootstrap.GetSinkConnectionStrings(configuration));
    }

    [Fact]
    public void Missing_sink_does_not_use_default_connection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=business;Database=business"
        }).Build();
        Assert.Empty(ObservabilitySchemaBootstrap.GetSinkConnectionStrings(configuration));
    }

    private static IConfiguration Build(string connection, string name = "PostgreSQL", string schema = "observability", string autoCreate = "true") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=business;Database=business",
            ["ConnectionStrings:Logging"] = "Host=logging;Database=logs",
            ["Serilog:WriteTo:9:Name"] = name,
            ["Serilog:WriteTo:9:Args:schemaName"] = schema,
            ["Serilog:WriteTo:9:Args:needAutoCreateTable"] = autoCreate,
            ["Serilog:WriteTo:9:Args:connectionString"] = connection
        }).Build();
}

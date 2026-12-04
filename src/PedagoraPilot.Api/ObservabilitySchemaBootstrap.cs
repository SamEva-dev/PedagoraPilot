using Npgsql;
using PedagoraPilot.Infrastructure.Persistence;
using Serilog;

namespace PedagoraPilot.Api;

/// <summary>Prepares the schema required by the independently managed Serilog sink.</summary>
public static class ObservabilitySchemaBootstrap
{
    // The sink owns the table layout. Only create its namespace here.
    // Serialize concurrent first starts in the same database, and avoid requiring
    // CREATE DATABASE privileges when an administrator already created the schema.
    private const string EnsureSchemaSql = """
        DO $pedagora$
        BEGIN
            PERFORM pg_advisory_xact_lock(72631042001::bigint);
            IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'observability') THEN
                CREATE SCHEMA IF NOT EXISTS observability;
            END IF;
        END;
        $pedagora$;
        """;

    public static IEnumerable<string> GetSinkConnectionStrings(IConfiguration configuration)
    {
        return configuration.GetSection("Serilog:WriteTo").GetChildren()
            .Where(sink => string.Equals(sink["Name"], "PostgreSQL", StringComparison.OrdinalIgnoreCase))
            .Select(sink => sink.GetSection("Args"))
            .Where(args => string.Equals(args["schemaName"], SchemaNames.Observability, StringComparison.Ordinal)
                && args.GetValue<bool>("needAutoCreateTable"))
            .Select(args => args["connectionString"])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => configuration.GetConnectionString(value!) ?? value!)
            .Distinct(StringComparer.Ordinal);
    }

    public static async Task EnsureAsync(IConfiguration configuration)
    {
        foreach (var connectionString in GetSinkConnectionStrings(configuration))
        {
            try
            {
                var settings = new NpgsqlConnectionStringBuilder(connectionString);
                settings.Timeout = settings.Timeout == 0 ? 5 : Math.Min(settings.Timeout, 5);
                await using var connection = new NpgsqlConnection(settings.ConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = EnsureSchemaSql;
                command.CommandTimeout = 10;
                await command.ExecuteNonQueryAsync();
                Log.Information("PostgreSQL observability schema is ready.");
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException or ArgumentException or InvalidOperationException)
            {
                // The bootstrap console logger is still active. Do not print the
                // connection string or exception message (which may contain secrets).
                // Keep the existing application availability policy for optional logs.
                Log.Warning("Unable to initialize the PostgreSQL observability schema. ErrorType={ErrorType}, SqlState={SqlState}. Check the logging database and schema privileges. Console/file logging remain configured.",
                    exception.GetType().Name, (exception as PostgresException)?.SqlState);
            }
        }
    }
}

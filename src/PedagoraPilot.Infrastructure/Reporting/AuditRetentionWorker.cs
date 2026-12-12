using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PedagoraPilot.Infrastructure.Reporting;

public sealed class AuditRetentionWorker(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<AuditRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Migrations finish before the host starts. Run daily; changes require explicit configuration approval.
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                var policy = AuditRetentionPolicy.Read(configuration);
                if (!policy.Enabled || policy.Organizations.Length == 0) continue;
                var cutoff = DateTimeOffset.UtcNow.AddDays(-policy.Days);
                await using var scope = scopes.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<AuditRetentionRepository>();
                long count = 0;
                foreach (var organization in policy.Organizations)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    // Recheck the live hold/approval policy before every bounded deletion.
                    var current = AuditRetentionPolicy.Read(configuration);
                    if (!current.Enabled || current.Days != policy.Days || current.DryRun != policy.DryRun || !current.Organizations.Contains(organization)) continue;
                    count += policy.DryRun ? await repository.CountAsync(organization, cutoff, stoppingToken)
                        : await repository.PurgeBatchAsync(organization, cutoff, stoppingToken);
                }
                logger.LogInformation("Audit retention {Mode}: {Count} events, cutoff {Cutoff}.", policy.DryRun ? "preview" : "purge", count, cutoff);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError("Audit retention failed ({FailureType}); no retry until next cycle.", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

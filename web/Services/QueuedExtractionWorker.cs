using DistillForge.Application.Services;
using DistillForge.Core.Contracts;
using DistillForge.Data;
using Microsoft.EntityFrameworkCore;

namespace DistillForge.Web.Services;

public sealed class QueuedExtractionWorker(IServiceScopeFactory scopes, ILogger<QueuedExtractionWorker> logger) : BackgroundService
{
    private readonly System.Threading.Channels.Channel<Guid> _queue = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _pending = new();

    public void Enqueue(Guid id)
    {
        if (_pending.TryAdd(id, 0)) _queue.Writer.TryWrite(id);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DistillForgeDbContext>();
                var queued = await db.ExtractionRuns.IgnoreQueryFilters().AsNoTracking()
                    .Where(r => r.Status == ExtractionRunStatus.Queued)
                    .OrderBy(r => r.CreatedAt).Select(r => r.Id).Take(20).ToListAsync(stoppingToken);
                foreach (var id in queued) Enqueue(id);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Failed to scan queued extractions."); }

            while (_queue.Reader.TryRead(out var id))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<ExtractionRunner>().RunAsync(id, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex) { logger.LogError(ex, "Queued extraction {RunId} failed.", id); }
                finally { _pending.TryRemove(id, out _); }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

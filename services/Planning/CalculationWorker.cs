using System.Diagnostics;

sealed class CalculationWorker(CalculationJobs jobs, ILogger<CalculationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = await jobs.Claim(stoppingToken);
                if (job is null) await Task.Delay(1000, stoppingToken);
                else await Run(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Ошибка исполнителя фонового расчёта; задача останется в БД");
                try { await Task.Delay(3000, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task Run(ClaimedCalculation job, CancellationToken stoppingToken)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var latest = job.Checkpoint;
        var persisted = job.Checkpoint;
        var phase = "preparing";
        var watch = Stopwatch.StartNew();
        long savedElapsed = 0;
        var task = Task.Run(() =>
        {
            if (job.Checkpoint is not null && CalculationValidation.Validate(job.Input, job.Checkpoint.Lessons, cancel.Token) is { } checkpointError)
                throw new InvalidOperationException(checkpointError);
            var computed = PartitionedCalculation.Calculate(job.Input, Guid.NewGuid(), cancel.Token,
                p => Volatile.Write(ref phase, p.Phase), job.SolverSeconds, job.Checkpoint,
                checkpoint => Volatile.Write(ref latest, checkpoint));
            if (CalculationValidation.Validate(job.Input, computed.Snapshot.Placed, cancel.Token) is { } validationError)
                throw new InvalidOperationException(validationError);
            return computed;
        }, CancellationToken.None);
        try
        {
            while (!task.IsCompleted)
            {
                await Task.WhenAny(task, Task.Delay(1000, stoppingToken));
                stoppingToken.ThrowIfCancellationRequested();
                var elapsed = watch.ElapsedMilliseconds;
                var checkpoint = Volatile.Read(ref latest);
                var state = await jobs.Pulse(job, ReferenceEquals(checkpoint, persisted) ? null : checkpoint,
                    Volatile.Read(ref phase), elapsed - savedElapsed, stoppingToken);
                persisted = checkpoint;
                savedElapsed = elapsed;
                if (state != "running") { await cancel.CancelAsync(); break; }
            }
            ComputedCalculation? result = null;
            var finalState = "completed";
            try { result = await task; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { finalState = stoppingToken.IsCancellationRequested ? "queued" : "paused"; }
            catch (Exception ex) { logger.LogError(ex, "Ошибка расчёта {JobId}", job.Id); finalState = "failed"; }
            using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await jobs.Finish(job, Volatile.Read(ref latest), result, finalState, watch.ElapsedMilliseconds - savedElapsed, saveTimeout.Token);
        }
        finally
        {
            await cancel.CancelAsync();
            try { await task; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogDebug(ex, "Вычисление {JobId} остановлено", job.Id); }
            // При потере БД/остановке хоста последняя подтверждённая контрольная точка
            // восстанавливается после истечения аренды. Незавершённая запись не считается успешной.
        }
    }
}

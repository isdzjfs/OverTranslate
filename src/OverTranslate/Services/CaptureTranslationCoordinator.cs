namespace OverTranslate.Services;

/// <summary>
/// Coordinates concurrent capture translation with auxiliary pixel work (snapshot, colour sampling,
/// and backdrop repair) so fast translation errors cancel auxiliary work and surface immediately
/// without waiting for background CPU inpainting to finish.
/// </summary>
internal static class CaptureTranslationCoordinator
{
    public static async Task<(TTranslation Translation, TColors Colors, TBackdrop Backdrop)> AwaitWithFastFailAsync<TTranslation, TColors, TBackdrop>(
        Task<TTranslation> translationTask,
        Task<TColors> colorTask,
        Task<TBackdrop> backdropTask,
        CancellationTokenSource auxCts,
        Task? snapshotTask = null)
    {
        TTranslation translated;
        try
        {
            translated = await translationTask.ConfigureAwait(false);
        }
        catch
        {
            CancelAndDisposeAuxInBackground(auxCts, snapshotTask, colorTask, backdropTask);
            throw;
        }

        try
        {
            await Task.WhenAll(colorTask, backdropTask).ConfigureAwait(false);
            var colors = await colorTask.ConfigureAwait(false);
            var backdrop = await backdropTask.ConfigureAwait(false);
            if (snapshotTask is null || snapshotTask.IsCompleted)
            {
                ObserveFaults(snapshotTask);
                auxCts.Dispose();
            }
            else
            {
                CancelAndDisposeAuxInBackground(auxCts, snapshotTask, colorTask, backdropTask);
            }

            return (translated, colors, backdrop);
        }
        catch
        {
            CancelAndDisposeAuxInBackground(auxCts, snapshotTask, colorTask, backdropTask);
            throw;
        }
    }

    private static void CancelAndDisposeAuxInBackground(
        CancellationTokenSource auxCts,
        Task? snapshotTask,
        Task colorTask,
        Task backdropTask)
    {
        try
        {
            auxCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        ObserveFaults(snapshotTask);
        ObserveFaults(colorTask);
        ObserveFaults(backdropTask);

        Task allAux = snapshotTask is null
            ? Task.WhenAll(colorTask, backdropTask)
            : Task.WhenAll(snapshotTask, colorTask, backdropTask);

        if (allAux.IsCompleted)
        {
            auxCts.Dispose();
            return;
        }

        _ = allAux.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            auxCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveFaults(Task? task)
    {
        if (task is null) return;
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

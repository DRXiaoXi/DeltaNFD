namespace DeltaNFD.Services.Backends;

/// <summary>Keeps the shared Procman connection available to the UI and native tray.</summary>
internal static class RtssBackendSession
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _stop;
    private static Task _connection = Task.CompletedTask;

    internal static void StartIfEnabled()
    {
        if (AppSettingsStore.Read().EffectiveRtssManagement is not { Enabled: true }) return;
        lock (Gate)
        {
            if (!_connection.IsCompleted) return;
            _stop?.Dispose();
            _stop = new();
            var token = _stop.Token;
            _connection = Task.Run(() => ConnectAsync(token));
        }
    }

    internal static async Task StopAsync()
    {
        Task connection;
        lock (Gate)
        {
            _stop?.Cancel();
            connection = _connection;
        }
        await connection.ConfigureAwait(false);
    }

    private static async Task ConnectAsync(CancellationToken token)
    {
        var lastError = "";
        try
        {
            while (!token.IsCancellationRequested && AppSettingsStore.Read().EffectiveRtssManagement is { Enabled: true })
            {
                if (!OfflineModeGuard.BlocksNormalAutomation)
                {
                    try { await BackendProcmanService.Instance.WaitForRtssBackendDisconnectAsync(token).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        if (token.IsCancellationRequested) return;
                        if (lastError != ex.Message) Log.Warn("RTSS 托管后端连接未完成：" + ex.Message);
                        lastError = ex.Message;
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}

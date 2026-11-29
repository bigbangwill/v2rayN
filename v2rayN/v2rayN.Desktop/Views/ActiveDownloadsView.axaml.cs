using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;
using v2rayN.Desktop.Common;

namespace v2rayN.Desktop.Views;

[SupportedOSPlatform("windows")]
public partial class ActiveDownloadsView : UserControl
{
    private CancellationTokenSource? _sampling;
    private Window? _window;

    public ActiveDownloadsView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window != null)
        {
            _window.PropertyChanged += WindowVisibilityChanged;
            UpdateSampling();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window != null)
        {
            _window.PropertyChanged -= WindowVisibilityChanged;
            _window = null;
        }
        StopSampling();
        base.OnDetachedFromVisualTree(e);
    }

    private void WindowVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty)
        {
            UpdateSampling();
        }
    }

    private void UpdateSampling()
    {
        if (_window is { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            StartSampling();
        }
        else
        {
            StopSampling();
        }
    }

    private void StartSampling()
    {
        if (_sampling != null)
        {
            return;
        }

        _sampling = new CancellationTokenSource();
        ShowRows([], "Measuring download activity…");
        _ = SampleWhileOpenAsync(_sampling);
    }

    private void StopSampling()
    {
        var sampling = _sampling;
        _sampling = null;
        sampling?.Cancel();
    }

    private async Task SampleWhileOpenAsync(CancellationTokenSource sampling)
    {
        var token = sampling.Token;
        var monitor = new ProxyDownloadMonitor();
        TunnelDownloadMonitor? tunnelMonitor = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                var target = CoreManager.Instance.GetDownloadMonitor();
                if (target.Pipe == null && !target.UseTunnelApi)
                {
                    monitor.Reset();
                    tunnelMonitor?.Reset();
                    ShowRows([], "Start a supported Xray or sing-box profile to see downloads.");
                    continue;
                }

                try
                {
                    DownloadRow[] rows;
                    if (target.UseTunnelApi)
                    {
                        monitor.Reset();
                        tunnelMonitor ??= new TunnelDownloadMonitor();
                        rows = await Task.Run(() => tunnelMonitor.SampleAsync(token), token);
                    }
                    else
                    {
                        tunnelMonitor?.Reset();
                        rows = await Task.Run(
                            () => monitor.SampleAsync(target.Pipe!, target.MainCorePid, target.PreCorePid, token), token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (target == CoreManager.Instance.GetDownloadMonitor())
                    {
                        ShowRows(rows, "No active downloads.");
                    }
                }
                catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException
                    or OperationCanceledException or HttpRequestException or JsonException)
                {
                    token.ThrowIfCancellationRequested();
                    monitor.Reset();
                    tunnelMonitor?.Reset();
                    ShowRows([], "Waiting for download statistics. If this persists, reload the core.");
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_sampling, sampling))
            {
                _sampling = null;
            }
            tunnelMonitor?.Dispose();
            sampling.Dispose();
        }
    }

    private void ShowRows(DownloadRow[] rows, string message)
    {
        if (rows.Length != 0 || processRows.Items.Count != 0)
        {
            processRows.ItemsSource = rows;
        }
        emptyState.IsVisible = rows.Length == 0;
        if (emptyState.Text != message)
        {
            emptyState.Text = message;
        }
    }
}

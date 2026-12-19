// CodeWalker.RPFExplorer.WpfPrototype/WpfApplicationBridge.cs
using CodeWalker.AI.Bridge;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Phase 2 & Phase 5: Non-blocking Application Bridge connecting MCP tools and Named Pipe clients
    /// to the live WPF MainWindow and ModelViewerWindow instances via a bounded async task queue
    /// and Dispatcher.InvokeAsync (never blocking the main UI thread).
    /// </summary>
    internal sealed class WpfApplicationBridge : IApplicationBridge, IDisposable
    {
        private readonly MainWindow mainWindow;
        private readonly Channel<Func<Task>> queue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly Task workerTask;
        private bool disposed;

        public WpfApplicationBridge(MainWindow mainWindow)
        {
            this.mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
            workerTask = Task.Run(ProcessQueueAsync);
        }

        public bool IsGuiConnected => !disposed && !mainWindow.Dispatcher.HasShutdownStarted;

        private async Task ProcessQueueAsync()
        {
            try
            {
                await foreach (var work in queue.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await work().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Individual work item exceptions are propagated through their TaskCompletionSource.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private Task<T> EnqueueUiAsync<T>(Func<T> uiAction, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            async Task ExecuteAsync()
            {
                if (ct.IsCancellationRequested || mainWindow.Dispatcher.HasShutdownStarted)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                try
                {
                    var result = await mainWindow.Dispatcher.InvokeAsync(uiAction, DispatcherPriority.Normal, ct);
                    tcs.TrySetResult(result);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }

            if (!queue.Writer.TryWrite(ExecuteAsync))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await queue.Writer.WriteAsync(ExecuteAsync, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }, ct);
            }

            return tcs.Task;
        }

        private Task<T> EnqueueUiTaskAsync<T>(Func<Task<T>> uiAsyncAction, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            async Task ExecuteAsync()
            {
                if (ct.IsCancellationRequested || mainWindow.Dispatcher.HasShutdownStarted)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                try
                {
                    var innerTask = await mainWindow.Dispatcher.InvokeAsync(uiAsyncAction, DispatcherPriority.Normal, ct);
                    var result = await innerTask.ConfigureAwait(false);
                    tcs.TrySetResult(result);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }

            if (!queue.Writer.TryWrite(ExecuteAsync))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await queue.Writer.WriteAsync(ExecuteAsync, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }, ct);
            }

            return tcs.Task;
        }

        public Task<AppStatusSnapshot> GetStatusAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeStatusSnapshot(), ct);

        public Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeOpenDocumentsSnapshot(), ct);

        public Task<ActiveArchiveSnapshot> GetActiveArchiveAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeActiveArchiveSnapshot(), ct);

        public Task<ApplicationSettingsSnapshot> GetSettingsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeSettingsSnapshot(), ct);

        public Task<bool> OpenArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.OpenArchiveFromBridgeAsync(archivePath), ct);

        public Task<bool> CloseArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.CloseArchiveFromBridge(archivePath), ct);

        public Task<bool> RefreshArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.RefreshArchiveFromBridgeAsync(archivePath), ct);

        public Task<ViewerStateSnapshot> GetViewerStateAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null)
                {
                    return new ViewerStateSnapshot
                    {
                        IsOpen = false,
                        IsSceneLoaded = false,
                        ActiveViewerCount = 0,
                        StatusText = "No Model Viewer window is currently open."
                    };
                }
                return viewer.GetAiStateSnapshot();
            }, ct);

        public Task<ViewerModelInfoSnapshot> GetViewerModelInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiModelInfoSnapshot(), ct);

        public Task<ViewerGeometryInfoSnapshot> GetViewerGeometryInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiGeometryInfoSnapshot(), ct);

        public Task<IReadOnlyList<ViewerMaterialInfoSnapshot>> GetViewerMaterialsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiMaterialsSnapshot() ?? Array.Empty<ViewerMaterialInfoSnapshot>(), ct);

        public Task<IReadOnlyList<ViewerTextureRefSnapshot>> GetViewerTexturesAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiTexturesSnapshot() ?? Array.Empty<ViewerTextureRefSnapshot>(), ct);

        public Task<IReadOnlyList<ViewerShaderInfoSnapshot>> GetViewerShaderInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiShadersSnapshot() ?? Array.Empty<ViewerShaderInfoSnapshot>(), ct);

        public Task<ViewerCameraStateSnapshot> GetViewerCameraStateAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiCameraStateSnapshot(), ct);

        public Task<ViewerScreenshotResult> TakeViewerScreenshotAsync(string outputPath, int width, int height, bool includeBase64, CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null)
                {
                    return new ViewerScreenshotResult
                    {
                        Success = false,
                        Error = "No Model Viewer window is currently open."
                    };
                }
                return viewer.CaptureAiScreenshot(outputPath, width, height, includeBase64);
            }, ct);

        public Task<ViewerStateSnapshot> LoadAssetInViewerAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.LoadAssetInViewerFromBridgeAsync(archivePath, entryPath, localFilePath, ct), ct);

        public Task<bool> UnloadViewerAssetAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null) return false;
                viewer.Close();
                return true;
            }, ct);

        public Task ReportAiActivityAsync(McpActivityEvent activity, CancellationToken ct = default)
        {
            mainWindow.ReportAiActivityFromBridge(activity, recordInOpLog: true);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            queue.Writer.TryComplete();
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }
}

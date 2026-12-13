using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;

namespace StrmTool
{
    /// <summary>
    /// 在后台恢复被重置的元数据。
    /// </summary>
    public class ItemUpdateListener : IDisposable
    {
        // 有界恢复队列：防止大库刷新风暴时无界创建后台任务，超出后由恢复计划任务兜底。
        private const int MaxPendingRestores = 2048;
        private const int MaxRestoreWorkers = 8;

        private readonly record struct RestoreWorkItem(Guid ItemId, string FileName, TaskCompletionSource<bool> Completion);

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly MediaInfoCache _mediaCache;
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _runningTasks;
        private readonly Channel<RestoreWorkItem> _restoreQueue;
        private readonly Task[] _workers;
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private volatile PluginConfiguration _config;
        private volatile bool _isDisposed = false;

        public ItemUpdateListener(
            ILibraryManager libraryManager,
            ILogger logger,
            PluginConfiguration config,
            MediaInfoCache mediaCache = null)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _mediaCache = mediaCache ?? new MediaInfoCache(logger);
            _runningTasks = new ConcurrentDictionary<Guid, TaskCompletionSource<bool>>();
            _config = config;

            _restoreQueue = Channel.CreateBounded<RestoreWorkItem>(new BoundedChannelOptions(MaxPendingRestores)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });

            int workerCount = Math.Clamp(config?.MaxConcurrentExtract ?? 5, 1, MaxRestoreWorkers);
            _workers = Enumerable.Range(0, workerCount)
                .Select(_ => Task.Run(ProcessQueueAsync))
                .ToArray();

            // 订阅Item更新事件
            _libraryManager.ItemUpdated += OnItemUpdated;
            _logger.LogInformation("Item update listener initialized (workers={Workers})", workerCount);
        }

        /// <summary>
        /// 刷新配置引用
        /// </summary>
        public void RefreshConfig()
        {
            _config = PluginConfigurationProvider.GetCurrent(_config);
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            if (_isDisposed)
                return;

            try
            {
                RefreshConfig();

                if (_config == null || !_config.EnableMediaInfoCache || _config.ForceRefreshIgnoreCache)
                {
                    return;
                }

                // 检查是否是strm文件
                if (!StrmMediaInfoService.IsStrmFile(e.Item.Path))
                {
                    return;
                }

                var fileName = Path.GetFileNameWithoutExtension(e.Item.Path);

                // 原子性地检查并标记为正在恢复，防止竞态条件
                // 同时作为任务跟踪键，避免同一 item 创建多个任务
                var taskKey = e.Item.Id;

                // 先注册完成信号，再启动真正的异步任务，保证去重和 Dispose 等待覆盖整个恢复过程。
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_runningTasks.TryAdd(taskKey, completion))
                {
                    _logger.LogDebug("Item {Name} already being restored, skipping", fileName);
                    return;
                }

                if (_isDisposed)
                {
                    _runningTasks.TryRemove(taskKey, out _);
                    completion.TrySetResult(true);
                    return;
                }

                // 缓存校验涉及磁盘 I/O，统一入有界队列由固定 worker 处理，避免阻塞事件线程或无界并发
                var workItem = new RestoreWorkItem(taskKey, fileName, completion);
                if (!_restoreQueue.Writer.TryWrite(workItem))
                {
                    _runningTasks.TryRemove(taskKey, out _);
                    completion.TrySetResult(true);
                    if (!_isDisposed)
                    {
                        _logger.LogWarning("Metadata restore queue is full ({Max}), skipping {Name}. Run the restore scheduled task if needed.",
                            MaxPendingRestores, fileName);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OnItemUpdated handler");
            }
        }

        private async Task ProcessQueueAsync()
        {
            try
            {
                await foreach (var workItem in _restoreQueue.Reader.ReadAllAsync(_disposeCts.Token).ConfigureAwait(false))
                {
                    await EvaluateRestoreAsync(workItem.ItemId, workItem.FileName, workItem.Completion).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in item update restore worker");
            }
        }

        /// <summary>
        /// 后台评估是否需要恢复元数据：读取缓存（磁盘 I/O）并校验，命中后才执行恢复。
        /// </summary>
        private async Task EvaluateRestoreAsync(Guid taskKey, string fileName, TaskCompletionSource<bool> completion)
        {
            try
            {
                if (_isDisposed)
                {
                    return;
                }

                RefreshConfig();
                var config = _config;
                if (config == null || !config.EnableMediaInfoCache || config.ForceRefreshIgnoreCache)
                {
                    return;
                }

                // 排队期间 item、路径或缓存都可能变化；重新获取后再校验
                var item = _libraryManager.GetItemById(taskKey);
                if (item == null || !StrmMediaInfoService.IsStrmFile(item.Path))
                {
                    _logger.LogDebug("Item {Name} is no longer available for restore", fileName);
                    return;
                }

                var cacheData = await _mediaCache.GetFullCacheAsync(item.Path, cancellationToken: _disposeCts.Token)
                    .ConfigureAwait(false);
                if (cacheData == null)
                {
                    return;
                }

                if (StrmMediaInfoService.NeedsRestore(item, cacheData, _libraryManager))
                {
                    await RestoreItemMetadataAsync(taskKey, fileName).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Restore evaluation cancelled for {Name}", fileName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error evaluating restore for {Name}", fileName);
            }
            finally
            {
                // 整个评估/恢复过程仅由这一层释放去重记录，避免误删后续任务。
                _runningTasks.TryRemove(taskKey, out _);
                completion.TrySetResult(true);
            }
        }

        private async Task RestoreItemMetadataAsync(Guid taskKey, string fileName)
        {
            try
            {
                if (_isDisposed)
                {
                    return;
                }

                RefreshConfig();
                var config = _config;
                if (config == null || !config.EnableMediaInfoCache || config.ForceRefreshIgnoreCache)
                {
                    return;
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                cts.CancelAfter(TimeSpan.FromMinutes(config.MetadataRestoreTimeoutMinutes));

                // 排队期间 item、路径或缓存都可能变化；写入前重新读取并只恢复仍丢失的字段。
                var item = _libraryManager.GetItemById(taskKey);
                if (item == null || !StrmMediaInfoService.IsStrmFile(item.Path))
                {
                    _logger.LogDebug("Item {Name} is no longer available for restore", fileName);
                    return;
                }

                var cacheData = await _mediaCache.GetFullCacheAsync(item.Path, cancellationToken: cts.Token)
                    .ConfigureAwait(false);
                if (cacheData == null || !StrmMediaInfoService.NeedsRestore(item, cacheData, _libraryManager))
                {
                    return;
                }

                cts.Token.ThrowIfCancellationRequested();
                _logger.LogInformation("Restoring metadata for {Name}", fileName);

                // Jellyfin 不会重置媒体流信息，因此这里只恢复元数据字段
                if (await StrmMediaInfoService.RestoreMetadataFromCacheAsync(
                        item, cacheData, _libraryManager, cts.Token, _logger).ConfigureAwait(false))
                {
                    _logger.LogInformation("Successfully restored metadata for {Name}", fileName);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Restore operation cancelled for {Name}", fileName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to restore metadata for {Name}", fileName);
            }
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;

            try
            {
                _libraryManager.ItemUpdated -= OnItemUpdated;
            }
            catch (ObjectDisposedException)
            {
            }

            _restoreQueue.Writer.TryComplete();
            _disposeCts.Cancel();

            // 清理尚未被 worker 取走的排队项，释放其完成信号与去重表记录
            while (_restoreQueue.Reader.TryRead(out var dropped))
            {
                _runningTasks.TryRemove(dropped.ItemId, out _);
                dropped.Completion.TrySetResult(true);
            }

            // 等待固定 worker 与正在执行的恢复操作完成（最多等待30秒）
            try
            {
                var workers = Task.WhenAll(_workers);
                if (!workers.Wait(TimeSpan.FromSeconds(30)))
                {
                    _logger.LogWarning("Timeout waiting for item update restore workers to stop");
                    _ = workers.ContinueWith(_ => _disposeCts.Dispose(), TaskScheduler.Default);
                }
                else
                {
                    _disposeCts.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error waiting for background tasks to complete");
                _disposeCts.Dispose();
            }

            _logger.LogInformation("Item update listener disposed");
        }
    }
}

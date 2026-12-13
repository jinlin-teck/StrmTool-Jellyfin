using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Model.Entities;

namespace StrmTool
{
    public class ExtractTask : IScheduledTask, IDisposable
    {
        protected volatile bool _disposed = false;
        protected readonly ILogger _logger;
        protected readonly StrmMediaInfoService _mediaInfoService;
        protected readonly MediaInfoCache _mediaCache;
        protected volatile PluginConfiguration _config;
        protected readonly SemaphoreSlim _semaphore;

        private readonly ILibraryManager _libraryManager;
        private readonly AutoExtractRuntime _autoExtractRuntime;

        public ExtractTask(
            ILibraryManager libraryManager,
            IMediaEncoder mediaEncoder,
            IMediaStreamRepository mediaStreamRepository,
            ILogger<ExtractTask> logger)
        {
            _logger = logger;
            _mediaInfoService = new StrmMediaInfoService(libraryManager, mediaEncoder, mediaStreamRepository, logger);
            _mediaCache = new MediaInfoCache(logger);

            if (Plugin.Instance == null)
            {
                _logger.LogWarning("Plugin instance not found, using default configuration");
            }

            _config = PluginConfigurationProvider.GetCurrent();

            _semaphore = new SemaphoreSlim(_config.MaxConcurrentExtract);

            _libraryManager = libraryManager;
            _autoExtractRuntime = new AutoExtractRuntime(
                _libraryManager,
                _logger,
                _mediaCache,
                () => PluginConfigurationProvider.GetCurrent(_config),
                HandleAutoExtractItemAsync);
        }

        public string Category => "StrmTool";
        public string Key => "StrmToolTask";
        public string Description => Plugin.Instance?.GetLocalizedString("StrmTool.TaskDescription") ?? "Extract media technical information (codec, resolution, subtitles) from strm files";
        public string Name => Plugin.Instance?.GetLocalizedString("StrmTool.TaskName") ?? "Extract Strm Media Info";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }

        protected void RefreshConfig()
        {
            // 注意：MaxConcurrentExtract 需要 Jellyfin 重启后生效
            // 避免在运行时替换 semaphore 导致并发控制失效
            _config = PluginConfigurationProvider.GetCurrent(_config);
        }

        /// <summary>
        /// 处理 strm 文件项的通用方法（委托给 <see cref="StrmLibraryTaskBase.RunItemsAsync"/> 统一骨架；
        /// 使用共享 <see cref="_semaphore"/>，与自动提取后台队列共用并发预算）。
        /// </summary>
        protected Task<int> ProcessStrmItemsAsync(
            List<BaseItem> items,
            Func<BaseItem, CancellationToken, Task<bool>> processItemAsync,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            return StrmLibraryTaskBase.RunItemsAsync(
                items, _semaphore, _config.MaxConcurrentExtract, processItemAsync, progress, _logger, cancellationToken);
        }

        internal enum ExtractItemOutcome
        {
            CacheHit,
            CacheRebuiltLocally,
            ProbeSucceeded,
            ProbeFailed,
            CacheWriteFailed,
            ReadFailed,
            SaveFailed
        }

        internal readonly record struct ProcessItemResult(
            ExtractItemOutcome Outcome,
            List<MediaStream> BeforeStreams,
            List<MediaStream> AfterStreams,
            bool Probed,
            bool CacheWriteFailed)
        {
            public bool Succeeded => Outcome is ExtractItemOutcome.CacheHit
                or ExtractItemOutcome.CacheRebuiltLocally
                or ExtractItemOutcome.ProbeSucceeded;
        }

        private sealed class ExtractionRunStats
        {
            public int CacheHits;
            public int CacheRebuilt;
            public int ProbeSucceeded;
            public int ProbeFailed;
            public int CacheWriteFailed;
            public int ReadFailed;
            public int SaveFailed;

            public void Record(ProcessItemResult result)
            {
                switch (result.Outcome)
                {
                    case ExtractItemOutcome.CacheHit:
                        Interlocked.Increment(ref CacheHits);
                        break;
                    case ExtractItemOutcome.CacheRebuiltLocally:
                        Interlocked.Increment(ref CacheRebuilt);
                        break;
                    case ExtractItemOutcome.ProbeSucceeded:
                        Interlocked.Increment(ref ProbeSucceeded);
                        break;
                    case ExtractItemOutcome.ProbeFailed:
                        Interlocked.Increment(ref ProbeFailed);
                        break;
                    case ExtractItemOutcome.ReadFailed:
                        Interlocked.Increment(ref ReadFailed);
                        break;
                    case ExtractItemOutcome.SaveFailed:
                        Interlocked.Increment(ref SaveFailed);
                        break;
                }

                if (result.CacheWriteFailed)
                {
                    Interlocked.Increment(ref CacheWriteFailed);
                }
            }
        }

        private enum CacheLoadOutcome
        {
            Loaded,
            Miss,
            SaveFailed
        }

        /// <summary>
        /// 使用已读取的缓存数据与库流快照加载并保存媒体流，随后恢复缺失元数据。
        /// 先持久化流再恢复元数据，避免保存失败时污染条目内存字段；保存失败时不退回远程探测。
        /// </summary>
        private async Task<CacheLoadOutcome> TryLoadFromCacheAsync(
            BaseItem item,
            MediaInfoCacheData cacheData,
            List<MediaStream> existingStreams,
            string logPrefix,
            CancellationToken cancellationToken)
        {
            if (cacheData == null || !StrmMediaInfoService.HasUsableMediaStreamsForItem(item, cacheData.MediaStreams))
            {
                return CacheLoadOutcome.Miss;
            }

            // 旧版缓存尚未探测音频内嵌标签：若当前音频仍缺少专辑/艺术家信息，走一次探测以补齐标签并升级缓存
            if (cacheData.AudioTagsProbed != true &&
                StrmMediaInfoService.HasMissingAudioMetadata(item, _libraryManager))
            {
                return CacheLoadOutcome.Miss;
            }

            try
            {
                await _mediaInfoService.SaveMediaStreamsAsync(item, cacheData.MediaStreams, existingStreams, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("{Name}: Used cached media info ({Count} streams)",
                    item.Name, cacheData.MediaStreams.Count);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Name}: Failed to save cached media streams", item.Name);
                return CacheLoadOutcome.SaveFailed;
            }

            if (StrmMediaInfoService.NeedsRestore(item, cacheData, _libraryManager) &&
                await StrmMediaInfoService.RestoreMetadataFromCacheAsync(
                    item, cacheData, _libraryManager, cancellationToken, _logger).ConfigureAwait(false))
            {
                _logger.LogInformation("{Prefix} - Restored metadata for {Name} (Size={Size})", logPrefix, item.Name, cacheData.Size);
            }

            return CacheLoadOutcome.Loaded;
        }

        private bool NeedsAudioMetadataRefresh(BaseItem item, bool checkParentAlbum = false)
        {
            if (!StrmMediaInfoService.HasMissingAudioMetadata(item, _libraryManager, checkParentAlbum))
            {
                return false;
            }

            if (!_config.EnableMediaInfoCache || _config.ForceRefreshIgnoreCache)
            {
                return true;
            }

            var read = _mediaCache.ReadFullCache(item.Path);
            if (read.Status == CacheReadStatus.ReadFailed)
            {
                return false;
            }

            if (!read.IsValid)
            {
                return true;
            }

            return read.Data.AudioTagsProbed != true ||
                   StrmMediaInfoService.NeedsRestore(item, read.Data, checkParentAlbum ? _libraryManager : null);
        }

        private bool HasInvalidCache(BaseItem item)
        {
            if (!_config.EnableMediaInfoCache || _config.ForceRefreshIgnoreCache)
            {
                return false;
            }

            var read = _mediaCache.ReadMediaStreamsCache(item.Path);
            return read.Status switch
            {
                CacheReadStatus.Valid => !StrmMediaInfoService.HasUsableMediaStreamsForItem(item, read.Data.MediaStreams),
                CacheReadStatus.Invalid => true,
                CacheReadStatus.Missing => _mediaCache.HasPendingCacheRebuild(item.Path),
                CacheReadStatus.ReadFailed => false,
                _ => false
            };
        }

        /// <summary>
        /// 当坏缓存已被隔离待重建或已有有效缓存缺少可用媒体流（如纯元数据缓存）、且库内具备完整信息时，
        /// 优先保留原有效元数据并在本地重建缓存，避免不必要的远程探测。
        /// 临时读取失败（ReadFailed）绝不进入本逻辑。
        /// </summary>
        private async Task<(bool Rebuilt, bool CacheWriteFailed)> TryRebuildCacheLocallyAsync(
            BaseItem item,
            List<MediaStream> beforeStreams,
            CacheReadResult cacheRead,
            string logPrefix,
            CancellationToken cancellationToken)
        {
            if (!_config.EnableMediaInfoCache ||
                _config.ForceRefreshIgnoreCache ||
                _config.ForceRefreshIgnoreExisting)
            {
                return (false, false);
            }

            if (cacheRead.Status == CacheReadStatus.ReadFailed)
            {
                return (false, false);
            }

            if (!StrmMediaInfoService.HasUsableMediaStreamsForItem(item, beforeStreams) ||
                StrmMediaInfoService.HasMissingLocalLyrics(item, beforeStreams) ||
                NeedsAudioMetadataRefresh(item, checkParentAlbum: true))
            {
                return (false, false);
            }

            bool hasPreservableExistingCache = cacheRead.IsValid &&
                                               !StrmMediaInfoService.HasUsableMediaStreamsForItem(item, cacheRead.Data.MediaStreams);
            bool pendingRebuild = !hasPreservableExistingCache &&
                                  (cacheRead.Status == CacheReadStatus.Invalid ||
                                   (cacheRead.Status == CacheReadStatus.Missing && _mediaCache.HasPendingCacheRebuild(item.Path)));

            if (!hasPreservableExistingCache && !pendingRebuild)
            {
                return (false, false);
            }

            // 已隔离且无法读取原缓存元数据时，必须确认库内技术元数据完整，防止把 Jellyfin 重置值固化进缓存
            if (pendingRebuild && !HasCompleteTechnicalMetadataForLocalRebuild(item, beforeStreams))
            {
                _logger.LogDebug("{Prefix} - {Name}: Library metadata incomplete for quarantined cache rebuild; falling back to probe",
                    logPrefix, item.Name);
                return (false, false);
            }

            if (string.IsNullOrWhiteSpace(StrmMediaInfoService.ReadStrmTargetPath(item.Path, _logger)))
            {
                _logger.LogWarning("{Prefix} - {Name}: STRM file missing, empty, or unreadable; skipping local cache rebuild",
                    logPrefix, item.Name);
                return (false, true);
            }

            // 存在有效原缓存（如纯元数据缓存 mediaStreams: []）时，先用其恢复缺失元数据，再合并库内媒体流
            if (hasPreservableExistingCache && StrmMediaInfoService.NeedsRestore(item, cacheRead.Data, _libraryManager))
            {
                await StrmMediaInfoService.RestoreMetadataFromCacheAsync(
                    item, cacheRead.Data, _libraryManager, cancellationToken, _logger).ConfigureAwait(false);
            }

            var metadata = MediaInfoCacheData.FromLibraryItem(item, beforeStreams, _libraryManager);
            if (hasPreservableExistingCache)
            {
                MergePreservedCacheMetadata(metadata, cacheRead.Data);
            }

            bool saved = await _mediaCache.SaveFullCacheAsync(
                item.Path,
                beforeStreams,
                metadata,
                onlyIfMissing: pendingRebuild,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (saved)
            {
                _logger.LogInformation("{Prefix} - {Name}: Rebuilt media info cache locally from library ({Count} streams)",
                    logPrefix, item.Name, beforeStreams.Count);
                return (true, false);
            }

            // 并发场景下若已有其他路径刚写好有效缓存，视为已重建完成
            if (pendingRebuild)
            {
                var recheck = _mediaCache.ReadMediaStreamsCache(item.Path);
                if (recheck.IsValid && StrmMediaInfoService.HasUsableMediaStreamsForItem(item, recheck.Data.MediaStreams))
                {
                    return (true, false);
                }
            }

            _logger.LogWarning("{Prefix} - {Name}: Failed to rebuild media info cache locally", logPrefix, item.Name);
            return (false, true);
        }

        private static bool HasCompleteTechnicalMetadataForLocalRebuild(BaseItem item, IReadOnlyList<MediaStream> streams)
        {
            if (item == null || !StrmMediaInfoService.HasUsableMediaStreamsForItem(item, streams))
            {
                return false;
            }

            if (item.RunTimeTicks.GetValueOrDefault() <= 0)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(item.Container) ||
                string.Equals(item.Container, "strm", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            long size = item.Size.GetValueOrDefault();
            if (size <= 0)
            {
                return false;
            }

            long minExpectedSize = 1024;
            try
            {
                if (!string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
                {
                    minExpectedSize = Math.Max(minExpectedSize, new FileInfo(item.Path).Length * 2);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
            }

            if (size <= minExpectedSize)
            {
                return false;
            }

            if (item is Video || item.MediaType == Jellyfin.Data.Enums.MediaType.Video)
            {
                bool hasResolution = (item.Width > 0 && item.Height > 0) ||
                                     StrmMediaInfoService.GetHighestResolutionVideoStream(streams) != null;
                if (!hasResolution)
                {
                    return false;
                }
            }

            return true;
        }

        private static void MergePreservedCacheMetadata(MediaInfoCacheData target, MediaInfoCacheData preserved)
        {
            if (target == null || preserved == null)
            {
                return;
            }

            if (preserved.Size > 0 && (target.Size <= 0 || target.Size < preserved.Size / 10))
            {
                target.Size = preserved.Size;
            }

            if (preserved.RunTimeTicks.GetValueOrDefault() > 0 && target.RunTimeTicks.GetValueOrDefault() <= 0)
            {
                target.RunTimeTicks = preserved.RunTimeTicks;
            }

            if ((string.IsNullOrWhiteSpace(target.Container) ||
                 string.Equals(target.Container, "strm", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(preserved.Container))
            {
                target.Container = preserved.Container;
            }

            if (target.Width <= 0 && preserved.Width > 0)
            {
                target.Width = preserved.Width;
            }

            if (target.Height <= 0 && preserved.Height > 0)
            {
                target.Height = preserved.Height;
            }

            if (target.TotalBitrate <= 0 && preserved.TotalBitrate > 0)
            {
                target.TotalBitrate = preserved.TotalBitrate;
            }

            if (target.AudioTagsProbed != true && preserved.AudioTagsProbed.HasValue)
            {
                target.AudioTagsProbed = preserved.AudioTagsProbed;
            }

            if (string.IsNullOrWhiteSpace(target.Title) && !string.IsNullOrWhiteSpace(preserved.Title))
            {
                target.Title = preserved.Title;
            }

            if (string.IsNullOrWhiteSpace(target.Album) && !string.IsNullOrWhiteSpace(preserved.Album))
            {
                target.Album = preserved.Album;
            }

            if ((target.Artists == null || target.Artists.Count == 0) && preserved.Artists is { Count: > 0 })
            {
                target.Artists = preserved.Artists.ToList();
            }

            if ((target.AlbumArtists == null || target.AlbumArtists.Count == 0) && preserved.AlbumArtists is { Count: > 0 })
            {
                target.AlbumArtists = preserved.AlbumArtists.ToList();
            }

            if (!target.TrackNumber.HasValue && preserved.TrackNumber.HasValue)
            {
                target.TrackNumber = preserved.TrackNumber;
            }

            if (!target.DiscNumber.HasValue && preserved.DiscNumber.HasValue)
            {
                target.DiscNumber = preserved.DiscNumber;
            }

            if (!target.ProductionYear.HasValue && preserved.ProductionYear.HasValue)
            {
                target.ProductionYear = preserved.ProductionYear;
            }

            if ((target.Genres == null || target.Genres.Count == 0) && preserved.Genres is { Count: > 0 })
            {
                target.Genres = preserved.Genres.ToList();
            }
        }

        /// <summary>
        /// 探测媒体流并保存到缓存
        /// </summary>
        /// <param name="item">库条目</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>探测结果与缓存写入状态</returns>
        private async Task<(MediaProbeResult Result, bool CacheWriteFailed)> ProbeAndCacheAsync(
            BaseItem item, CancellationToken cancellationToken)
        {
            var probeResult = await _mediaInfoService.ProbeMediaStreamsAsync(item, cancellationToken).ConfigureAwait(false);
            bool cacheWriteFailed = false;

            if (_config.EnableMediaInfoCache && probeResult.Success)
            {
                bool saved = await _mediaCache.SaveFullCacheAsync(
                    item.Path,
                    probeResult.MediaStreams,
                    MediaInfoCacheData.FromProbeResult(probeResult),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!saved)
                {
                    cacheWriteFailed = true;
                    _logger.LogWarning("{Name}: Probe succeeded, but failed to write cache file", item.Name);
                }
            }

            return (probeResult, cacheWriteFailed);
        }

        /// <summary>
        /// 自动提取队列的单条处理：按配置延迟后执行提取（含超时保护）。
        /// </summary>
        private async Task HandleAutoExtractItemAsync(Guid itemId, CancellationToken cancellationToken)
        {
            RefreshConfig();
            if (!_config.EnableAutoExtract)
                return;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(_config.MetadataRestoreTimeoutMinutes));
            await Task.Delay(_config.RefreshDelayMs, cts.Token).ConfigureAwait(false);

            if (!_disposed)
            {
                var item = _libraryManager.GetItemById(itemId);
                if (item == null)
                {
                    _logger.LogWarning("Auto-extract item {ItemId} no longer exists", itemId);
                    return;
                }

                await ExtractSingleItemAsync(item, cts.Token).ConfigureAwait(false);
            }
        }

        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            RefreshConfig();
            _logger.LogInformation("Starting strm file scan...");

            try
            {
                var allStrmItems = _mediaInfoService.GetAllStrmItems(cancellationToken);
                int totalFound = allStrmItems.Count;

                // 过滤阶段含缓存校验（磁盘 I/O），并行执行以缩短大库扫描的等待时间
                var strmItems = StrmLibraryTaskBase.FilterItemsInParallel(allStrmItems, item =>
                {
                    try
                    {
                        if (!_mediaInfoService.TryGetItemMediaStreams(item, out var mediaStreams))
                        {
                            _logger.LogWarning("Skipping {Name} during scan: failed to read existing media streams", item.Name);
                            return false;
                        }

                        bool hasUsableStreams = StrmMediaInfoService.HasUsableMediaStreamsForItem(item, mediaStreams);

                        return _config.ForceRefreshIgnoreExisting || !hasUsableStreams || HasInvalidCache(item) || StrmMediaInfoService.HasMissingLocalLyrics(item, mediaStreams) || NeedsAudioMetadataRefresh(item);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error checking media streams for {Name}", item.Name);
                        return false;
                    }
                }, cancellationToken);

                _logger.LogInformation("Found {Count} strm files in library, {NeedRefresh} need media info",
                    totalFound, strmItems.Count);

                if (strmItems.Count == 0)
                {
                    progress.Report(100);
                    _logger.LogInformation("Nothing to process, task complete.");
                    return;
                }

                await ProcessStrmFiles(strmItems, progress, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("STRM file scan cancelled");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fatal error during strm file scan");
                throw;
            }
        }

        private async Task ProcessStrmFiles(List<BaseItem> strmItems, IProgress<double> progress, CancellationToken cancellationToken)
        {
            var stats = new ExtractionRunStats();
            int succeeded = await ProcessStrmItemsAsync(
                strmItems,
                (item, ct) => ProcessSingleItemAsync(item, stats, ct),
                progress,
                cancellationToken);

            _logger.LogInformation(
                "Task complete. {Succeeded}/{Total} succeeded (CacheHit={CacheHits}, CacheRebuilt={CacheRebuilt}, ProbeSucceeded={ProbeSucceeded}, ProbeFailed={ProbeFailed}, CacheWriteFailed={CacheWriteFailed}, ReadFailed={ReadFailed}, SaveFailed={SaveFailed}).",
                succeeded,
                strmItems.Count,
                stats.CacheHits,
                stats.CacheRebuilt,
                stats.ProbeSucceeded,
                stats.ProbeFailed,
                stats.CacheWriteFailed,
                stats.ReadFailed,
                stats.SaveFailed);
        }

        /// <summary>
        /// 核心处理逻辑：从缓存加载、本地重建已隔离/纯元数据缓存或探测媒体流
        /// </summary>
        private async Task<ProcessItemResult> ProcessItemCoreAsync(
            BaseItem item,
            string logPrefix,
            CancellationToken cancellationToken,
            List<MediaStream> preloadedBeforeStreams = null)
        {
            var beforeStreams = preloadedBeforeStreams;
            if (beforeStreams == null && !_mediaInfoService.TryGetItemMediaStreams(item, out beforeStreams))
            {
                _logger.LogWarning("{Prefix} - {Name}: Failed to read existing media streams, aborting", logPrefix, item.Name);
                return new ProcessItemResult(
                    ExtractItemOutcome.ReadFailed,
                    new List<MediaStream>(),
                    new List<MediaStream>(),
                    Probed: false,
                    CacheWriteFailed: false);
            }

            _logger.LogDebug("{Prefix} - Before: {Count} streams", logPrefix, beforeStreams.Count);

            var cacheRead = new CacheReadResult(CacheReadStatus.Missing, null);
            if (_config.EnableMediaInfoCache && !_config.ForceRefreshIgnoreCache)
            {
                cacheRead = await _mediaCache.ReadFullCacheAsync(item.Path, cancellationToken).ConfigureAwait(false);
                if (cacheRead.Status == CacheReadStatus.ReadFailed)
                {
                    _logger.LogWarning("{Prefix} - {Name}: Transient cache read failure, skipping to preserve existing cache",
                        logPrefix, item.Name);
                    return new ProcessItemResult(
                        ExtractItemOutcome.ReadFailed,
                        beforeStreams,
                        beforeStreams,
                        Probed: false,
                        CacheWriteFailed: false);
                }

                // 首先尝试从有效缓存加载
                if (cacheRead.IsValid)
                {
                    var loadOutcome = await TryLoadFromCacheAsync(
                        item, cacheRead.Data, beforeStreams, logPrefix, cancellationToken).ConfigureAwait(false);
                    if (loadOutcome == CacheLoadOutcome.Loaded)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var afterCacheStreams = _mediaInfoService.GetItemMediaStreams(item);
                        return new ProcessItemResult(
                            ExtractItemOutcome.CacheHit,
                            beforeStreams,
                            afterCacheStreams,
                            Probed: false,
                            CacheWriteFailed: false);
                    }

                    if (loadOutcome == CacheLoadOutcome.SaveFailed)
                    {
                        return new ProcessItemResult(
                            ExtractItemOutcome.SaveFailed,
                            beforeStreams,
                            beforeStreams,
                            Probed: false,
                            CacheWriteFailed: false);
                    }
                }
            }

            // 坏缓存已隔离或有效纯元数据缓存缺少可用流且库内已有完整信息时，优先本地导出重建，避免不必要的远程探测
            var (rebuiltLocally, localWriteFailed) = await TryRebuildCacheLocallyAsync(
                item, beforeStreams, cacheRead, logPrefix, cancellationToken).ConfigureAwait(false);
            if (rebuiltLocally)
            {
                return new ProcessItemResult(
                    ExtractItemOutcome.CacheRebuiltLocally,
                    beforeStreams,
                    beforeStreams,
                    Probed: false,
                    CacheWriteFailed: false);
            }

            if (localWriteFailed)
            {
                return new ProcessItemResult(
                    ExtractItemOutcome.CacheWriteFailed,
                    beforeStreams,
                    beforeStreams,
                    Probed: false,
                    CacheWriteFailed: true);
            }

            // 缓存未命中，执行探测并保存到缓存
            var (probeResult, probeCacheWriteFailed) = await ProbeAndCacheAsync(
                item, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var afterStreams = _mediaInfoService.GetItemMediaStreams(item);
            var outcome = probeResult.Success ? ExtractItemOutcome.ProbeSucceeded : ExtractItemOutcome.ProbeFailed;

            return new ProcessItemResult(
                outcome,
                beforeStreams,
                afterStreams,
                Probed: true,
                CacheWriteFailed: probeCacheWriteFailed);
        }

        private Task<bool> ProcessSingleItemAsync(BaseItem item, CancellationToken cancellationToken)
        {
            return ProcessSingleItemAsync(item, stats: null, cancellationToken);
        }

        private async Task<bool> ProcessSingleItemAsync(BaseItem item, ExtractionRunStats stats, CancellationToken cancellationToken)
        {
            _logger.LogDebug("Processing {Name}", item.Name);

            var result = await ProcessItemCoreAsync(
                item,
                "StrmTool",
                cancellationToken).ConfigureAwait(false);
            stats?.Record(result);

            // 仅在实际发起远程探测后按 RefreshDelayMs 限速（缓存命中/本地重建不延迟），
            // 避免并发 worker 对远程媒体服务器造成瞬时探测风暴
            if (result.Probed && _config.RefreshDelayMs > 0)
            {
                await Task.Delay(_config.RefreshDelayMs, cancellationToken).ConfigureAwait(false);
            }

            bool hasVideo = result.AfterStreams.Any(s => s.Type == MediaStreamType.Video);
            bool hasAudio = result.AfterStreams.Any(s => s.Type == MediaStreamType.Audio);

            _logger.LogInformation(
                "{Name}: {Outcome}. Streams {Before}→{After}. Video:{Video}, Audio:{Audio}",
                item.Name,
                result.Outcome,
                result.BeforeStreams.Count,
                result.AfterStreams.Count,
                hasVideo,
                hasAudio
            );

            if (!result.Succeeded)
            {
                _logger.LogWarning("{Name}: Extraction did not succeed ({Outcome})", item.Name, result.Outcome);
            }

            return result.Succeeded;
        }

        public async Task ExtractSingleItemAsync(BaseItem item, CancellationToken cancellationToken)
        {
            RefreshConfig();
            var fileName = Path.GetFileNameWithoutExtension(item.Path);

            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _logger.LogDebug("Auto-extracting media info for STRM file: {Name}", fileName);

                if (!_mediaInfoService.TryGetItemMediaStreams(item, out var beforeStreams))
                {
                    _logger.LogWarning("Skipping auto-extract for {Name}: failed to read existing media streams", fileName);
                    return;
                }

                _logger.LogDebug("Before: {Count} streams", beforeStreams.Count);

                bool hasUsableStreams = StrmMediaInfoService.HasUsableMediaStreamsForItem(item, beforeStreams);

                if (!_config.ForceRefreshIgnoreExisting && hasUsableStreams && !HasInvalidCache(item) && !StrmMediaInfoService.HasMissingLocalLyrics(item, beforeStreams) && !NeedsAudioMetadataRefresh(item, checkParentAlbum: true))
                {
                    _logger.LogInformation("{Name} already has media stream info, skipping", fileName);
                    return;
                }

                // 缓存加载复用已读取的库流快照；远程探测完成后会重新读取最新媒体流
                var result = await ProcessItemCoreAsync(
                    item,
                    "Auto-extract",
                    cancellationToken,
                    beforeStreams).ConfigureAwait(false);

                _logger.LogInformation(
                    "Auto-extract complete for {Name} ({Outcome}). Streams {Before}→{After}",
                    fileName,
                    result.Outcome,
                    beforeStreams.Count,
                    result.AfterStreams.Count
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in auto-extract for {Name}", fileName);
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
                return;

            _disposed = true;

            if (disposing)
            {
                _autoExtractRuntime.Dispose();
            }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace StrmTool.Tests
{
    public sealed class TaskRegressionTests
    {
        [Fact]
        public void FilterStopsWhenCancelledInsidePredicate()
        {
            using var cts = new CancellationTokenSource();
            int visited = 0;
            Assert.ThrowsAny<OperationCanceledException>(() => Filter(Enumerable.Range(0, 10000).ToArray(), _ =>
            {
                Interlocked.Increment(ref visited);
                cts.Cancel();
                return true;
            }, cts.Token));
            Assert.InRange(visited, 1, 8);
        }

        [Fact]
        public void EmptyFilterStillObservesCancellation()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => Filter(Array.Empty<int>(), _ => true, cts.Token));
        }

        [Fact]
        public void FilterPreservesAllMatches()
        {
            var result = Filter(Enumerable.Range(0, 100).ToArray(), n => n % 2 == 0, CancellationToken.None);
            Assert.Equal(Enumerable.Range(0, 50).Select(n => n * 2), result.OrderBy(n => n));
        }

        [Fact]
        public void LibraryQueryChecksCancellationBeforeCallingManager()
        {
            // null manager would fail if accessed; cancellation must precede the query.
            var service = new StrmMediaInfoService(null, null, null, NullLogger.Instance);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => service.GetAllStrmItems(cts.Token));
        }

        [Fact]
        public async Task OnlyOuterEvaluationOwnsRestoreCompletion()
        {
            var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
            using var listener = new ItemUpdateListener(library, NullLogger.Instance, new PluginConfiguration());
            listener.Dispose();

            var type = typeof(ItemUpdateListener);
            var tasks = (ConcurrentDictionary<Guid, TaskCompletionSource<bool>>)type
                .GetField("_runningTasks", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(listener);
            var id = Guid.NewGuid();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(tasks.TryAdd(id, completion));

            // 内层即使提前返回也不能释放外层的生命周期/去重记录。
            var restore = type.GetMethod("RestoreItemMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            await (Task)restore.Invoke(listener, new object[] { id, "movie" });
            Assert.Same(completion, tasks[id]);
            Assert.False(completion.Task.IsCompleted);

            var evaluate = type.GetMethod("EvaluateRestoreAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            await (Task)evaluate.Invoke(listener, new object[] { id, "movie", completion });
            Assert.False(tasks.ContainsKey(id));
            Assert.True(completion.Task.IsCompletedSuccessfully);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AutoExtractQueuesExistingStreamsWithoutReadingThemOnEventThread(bool forceRefresh)
        {
            var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
            using var task = new ExtractHarness(library, forceRefresh);
            var item = new LibraryVideo { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "movie.strm") };
            var type = typeof(ExtractTask);
            var runtime = type.GetField("_autoExtractRuntime", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(task);
            runtime.GetType().GetMethod("OnStrmFileDetected", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(runtime, new object[] { null, item });

            var queue = runtime.GetType().GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(runtime);
            var isQueued = (bool)queue.GetType()
                .GetMethod("IsQueued", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(queue, new object[] { item.Id });
            Assert.True(isQueued);
            Assert.Equal(0, item.StreamReads);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExportTaskPreservesExistingCacheIncludingChangedSource(bool changeSource)
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var item = new LibraryVideo { Id = Guid.NewGuid(), Path = Path.Combine(directory, "movie.strm") };
                File.WriteAllText(item.Path, "https://example.invalid/a.mkv");
                var cache = new MediaInfoCache(NullLogger.Instance);
                Assert.True(await cache.SaveFullCacheAsync(item.Path, ((IHasMediaSources)item).GetMediaStreams(), CacheMeta(100, 1000, "mkv")));
                var cachePath = Path.Combine(directory, "movie.strmtool.json");
                string original = File.ReadAllText(cachePath);
                if (changeSource)
                    File.WriteAllText(item.Path, "https://example.invalid/b.mkv");

                var task = CreateExportTask(item);
                await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                Assert.Equal(original, File.ReadAllText(cachePath));
                Assert.True(cache.TryGetFullCache(item.Path, out _));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task ExportSingleItemReportsActualWriteFailure()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var item = new LibraryVideo { Id = Guid.NewGuid(), Path = Path.Combine(directory, "movie.strm") };
                File.WriteAllText(item.Path, "https://example.invalid/a.mkv");
                Directory.CreateDirectory(Path.Combine(directory, "movie.strmtool.json"));
                var task = CreateExportTask(item);
                var service = new StrmMediaInfoService(null, null, null, NullLogger.Instance);
                var method = typeof(ExportStrmInfoTask).GetMethod("ExportSingleItemAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                bool saved = await (Task<bool>)method.Invoke(task, new object[]
                {
                    service, new MediaInfoCache(NullLogger.Instance), item, CancellationToken.None
                });
                Assert.False(saved);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \r\n\t  ")]
        public async Task ExportTaskSkipsMissingOrEmptyStrmFiles(string strmContent)
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-export-empty-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var item = new LibraryVideo { Id = Guid.NewGuid(), Path = Path.Combine(directory, "movie.strm") };
                if (strmContent != null)
                {
                    File.WriteAllText(item.Path, strmContent);
                }

                var task = CreateExportTask(item);
                await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

                Assert.False(File.Exists(Path.Combine(directory, "movie.strmtool.json")));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static MediaInfoCacheData CacheMeta(long size, long? runTimeTicks, string container)
        {
            return new MediaInfoCacheData
            {
                Size = size,
                RunTimeTicks = runTimeTicks,
                Container = container
            };
        }

        private static ExportStrmInfoTask CreateExportTask(BaseItem item)
        {
            var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
            ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { item };
            return new ExportStrmInfoTask(library,
                DispatchProxy.Create<IMediaEncoder, NoOpLibraryProxy>(),
                DispatchProxy.Create<IMediaStreamRepository, NoOpLibraryProxy>(),
                NullLogger<ExportStrmInfoTask>.Instance);
        }

        private sealed class LibraryVideo : Video, IHasMediaSources
        {
            public List<MediaStream> Streams { get; set; } = new()
            {
                new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264" }
            };
            public int StreamReads { get; private set; }
            public int Saves { get; private set; }
            IReadOnlyList<MediaStream> IHasMediaSources.GetMediaStreams()
            {
                StreamReads++;
                return Streams;
            }
            public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
            {
                Saves++;
                return Task.CompletedTask;
            }
        }

        private sealed class LibraryAudio : Audio, IHasMediaSources
        {
            public List<MediaStream> Streams { get; set; } = new();
            public int Saves { get; private set; }
            IReadOnlyList<MediaStream> IHasMediaSources.GetMediaStreams() => Streams;
            public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
            {
                Saves++;
                return Task.CompletedTask;
            }
        }

        private sealed class ExtractHarness : ExtractTask
        {
            public ExtractHarness(
                ILibraryManager library,
                bool forceRefresh,
                IMediaEncoder encoder = null,
                IMediaStreamRepository repository = null,
                bool enableCache = true,
                bool ignoreCache = false,
                int refreshDelayMs = 20000,
                ILogger<ExtractTask> logger = null)
                : base(library, encoder, repository, logger ?? NullLogger<ExtractTask>.Instance)
            {
                _config = new PluginConfiguration
                {
                    EnableAutoExtract = true,
                    EnableMediaInfoCache = enableCache,
                    ForceRefreshIgnoreExisting = forceRefresh,
                    ForceRefreshIgnoreCache = ignoreCache,
                    RefreshDelayMs = refreshDelayMs
                };
            }
        }

        [Fact]
        public async Task SubtitleOnlyCacheDoesNotOverwriteVideoStreamsOnExtractOrRestore()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-subonly-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string strmPath = Path.Combine(directory, "movie.strm");
                string cachePath = Path.Combine(directory, "movie.strmtool.json");
                File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");
                File.WriteAllText(cachePath, "{\"isValid\":true,\"size\":5000000,\"mediaStreams\":[{\"Index\":0,\"Type\":2,\"Codec\":\"srt\"}]}");

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "Movie",
                    Path = strmPath,
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 }
                    }
                };

                int repoSaves = 0;
                int probeCalls = 0;
                var repository = CreateProxy<IMediaStreamRepository>((method, args) =>
                {
                    if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                    {
                        repoSaves++;
                        video.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                    }

                    return null;
                });
                var encoder = CreateProxy<IMediaEncoder>((method, args) =>
                {
                    if (method.Name == nameof(IMediaEncoder.GetMediaInfo))
                    {
                        probeCalls++;
                    }

                    return Task.FromResult<MediaInfo>(null);
                });
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };

                // 开启 ForceRefreshIgnoreExisting 时，仅含字幕的缓存绝不能覆盖已有视频流
                using (var extractTask = new ExtractHarness(library, forceRefresh: true, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }

                Assert.Equal(1, probeCalls);
                Assert.Equal(0, repoSaves);
                Assert.Contains(video.Streams, s => s.Type == MediaStreamType.Video);

                // RestoreStrmInfoTask：无流视频遇到仅含字幕缓存时不写入异常流，但仍可兼容纯元数据恢复
                video.Streams.Clear();
                video.Size = 10;
                var restoreTask = new RestoreStrmInfoTask(library, encoder, repository, NullLogger<RestoreStrmInfoTask>.Instance);
                await restoreTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);

                Assert.Equal(0, repoSaves);
                Assert.Empty(video.Streams);
                Assert.Equal(5000000L, video.Size);

                // 音频条目遇到仅含视频流的缓存时，也不得覆盖写入
                string audioStrm = Path.Combine(directory, "song.strm");
                string audioCache = Path.Combine(directory, "song.strmtool.json");
                File.WriteAllText(audioStrm, "https://example.invalid/song.mp3");
                File.WriteAllText(audioCache, "{\"isValid\":true,\"mediaStreams\":[{\"Index\":0,\"Type\":1,\"Codec\":\"h264\"}]}");
                var audio = new LibraryAudio { Id = Guid.NewGuid(), Name = "Song", Path = audioStrm };
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { audio };
                await restoreTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);

                Assert.Equal(0, repoSaves);
                Assert.Empty(audio.Streams);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task QuarantinedCacheByUpdateListenerIsRebuiltLocallyByExtractTaskWithoutProbing()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-rebuild-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string strmPath = Path.Combine(directory, "movie.strm");
                string cachePath = Path.Combine(directory, "movie.strmtool.json");
                File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");
                File.WriteAllText(cachePath, "{corrupt-json");

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "Movie",
                    Path = strmPath,
                    Size = 2000000,
                    RunTimeTicks = 36000000000,
                    Container = "mkv",
                    Width = 1920,
                    Height = 1080,
                    TotalBitrate = 5000000
                };

                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };

                // 模拟 ItemUpdateListener 提前读取坏缓存并将其隔离为 .bak
                var cache = new MediaInfoCache(NullLogger.Instance);
                using (var listener = new ItemUpdateListener(library, NullLogger.Instance, new PluginConfiguration(), cache))
                {
                    var evaluate = typeof(ItemUpdateListener).GetMethod("EvaluateRestoreAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    await (Task)evaluate.Invoke(listener, new object[] { video.Id, "movie", tcs });
                }

                Assert.False(File.Exists(cachePath));
                Assert.True(File.Exists(cachePath + ".bak"));
                Assert.True(cache.HasPendingCacheRebuild(strmPath));

                // 随后运行 ExtractTask（默认非强制刷新）：应识别待重建状态并从已有完整库信息本地导出，不触发远程探测
                int probeCalls = 0;
                var encoder = CreateProxy<IMediaEncoder>((method, args) =>
                {
                    if (method.Name == nameof(IMediaEncoder.GetMediaInfo))
                    {
                        probeCalls++;
                    }

                    return Task.FromResult<MediaInfo>(null);
                });
                var repository = CreateProxy<IMediaStreamRepository>((_, _) => null);

                using (var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                    Assert.Equal(0, probeCalls);
                    Assert.True(File.Exists(cachePath));
                    Assert.False(cache.HasPendingCacheRebuild(strmPath));
                    Assert.True(cache.TryGetFullCache(strmPath, out var rebuilt));
                    Assert.Equal(2000000L, rebuilt.Size);
                    Assert.Contains(rebuilt.MediaStreams, s => s.Type == MediaStreamType.Video && s.Codec == "h264");

                    // 再次运行应直接跳过，仍不触发远程探测
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                    Assert.Equal(0, probeCalls);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task ItemUpdateListenerLimitsGlobalRestoreConcurrency()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-listener-conc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                const int maxWorkers = 2;
                const int itemCount = 12;
                var items = new Dictionary<Guid, BaseItem>();
                for (int i = 0; i < itemCount; i++)
                {
                    var id = Guid.NewGuid();
                    items[id] = new LibraryVideo { Id = id, Name = "Movie" + i, Path = Path.Combine(directory, $"movie-{i}.strm") };
                }

                int inFlight = 0;
                int maxObserved = 0;
                int completed = 0;
                var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var library = CreateProxy<ILibraryManager>((method, args) =>
                {
                    if (method.Name == nameof(ILibraryManager.GetItemById))
                    {
                        int current = Interlocked.Increment(ref inFlight);
                        int prevMax;
                        while (current > (prevMax = Volatile.Read(ref maxObserved)))
                        {
                            Interlocked.CompareExchange(ref maxObserved, current, prevMax);
                        }

                        Thread.Sleep(25);
                        Interlocked.Decrement(ref inFlight);
                        if (Interlocked.Increment(ref completed) == itemCount)
                        {
                            allDone.TrySetResult(true);
                        }

                        return items.TryGetValue((Guid)args[0], out var found) ? found : null;
                    }

                    return null;
                });

                var config = new PluginConfiguration
                {
                    EnableMediaInfoCache = true,
                    ForceRefreshIgnoreCache = false,
                    MaxConcurrentExtract = maxWorkers
                };
                using var listener = new ItemUpdateListener(library, NullLogger.Instance, config);
                var onItemUpdated = typeof(ItemUpdateListener).GetMethod("OnItemUpdated", BindingFlags.Instance | BindingFlags.NonPublic);

                foreach (var item in items.Values)
                {
                    onItemUpdated.Invoke(listener, new object[] { library, new ItemChangeEventArgs { Item = item } });
                }

                await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(itemCount, completed);
                Assert.InRange(maxObserved, 1, maxWorkers);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task ForceRefreshProbeFailureIsNotCountedAsSuccessWhenOldStreamsRemain()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-probefail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string strmPath = Path.Combine(directory, "movie.strm");
                File.WriteAllText(strmPath, "https://example.invalid/broken.mkv");

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "BrokenMovie",
                    Path = strmPath,
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" }
                    }
                };
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };
                var encoder = CreateProxy<IMediaEncoder>((method, args) => Task.FromResult<MediaInfo>(null));
                var repository = CreateProxy<IMediaStreamRepository>((_, _) => null);
                var logger = new CapturingLogger<ExtractTask>();

                using var extractTask = new ExtractHarness(
                    library,
                    forceRefresh: true,
                    encoder: encoder,
                    repository: repository,
                    enableCache: true,
                    ignoreCache: true,
                    refreshDelayMs: 0,
                    logger: logger);

                var processSingle = typeof(ExtractTask).GetMethod(
                    "ProcessSingleItemAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(BaseItem), typeof(CancellationToken) },
                    null);
                Assert.NotNull(processSingle);

                bool singleSucceeded = await (Task<bool>)processSingle.Invoke(extractTask, new object[] { video, CancellationToken.None });
                Assert.False(singleSucceeded);

                await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                Assert.Contains(logger.Messages, m => m.Contains("0/1 succeeded", StringComparison.Ordinal) && m.Contains("ProbeFailed=1", StringComparison.Ordinal));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task TransientCacheReadFailureDoesNotOverwriteValidCacheDuringLocalRebuild()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-transient-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string strmPath = Path.Combine(directory, "movie.strm");
                string cachePath = Path.Combine(directory, "movie.strmtool.json");
                File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");

                var cache = new MediaInfoCache(NullLogger.Instance);
                Assert.True(await cache.SaveFullCacheAsync(
                    strmPath,
                    new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 } },
                    CacheMeta(8_000_000, 7_200_000_000, "mkv")));
                string originalJson = File.ReadAllText(cachePath);

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "Movie",
                    Path = strmPath,
                    Size = 40,
                    Container = "strm",
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 }
                    }
                };
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };
                int probeCalls = 0;
                var encoder = CreateProxy<IMediaEncoder>((method, _) =>
                {
                    if (method.Name == nameof(IMediaEncoder.GetMediaInfo)) probeCalls++;
                    return Task.FromResult<MediaInfo>(null);
                });
                var repository = CreateProxy<IMediaStreamRepository>((_, _) => null);

                using (new FileStream(cachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Equal(CacheReadStatus.ReadFailed, cache.ReadFullCache(strmPath).Status);
                    Assert.Equal(CacheReadStatus.ReadFailed, cache.ReadMediaStreamsCache(strmPath).Status);

                    using var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0);
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                    await extractTask.ExtractSingleItemAsync(video, CancellationToken.None);

                    // 即使强制刷新开启缓存读取，临时读取失败也不得触发本地重建覆盖
                    using var processTask = new ExtractHarness(library, forceRefresh: true, encoder: encoder, repository: repository, refreshDelayMs: 0);
                    var processSingle = typeof(ExtractTask).GetMethod(
                        "ProcessSingleItemAsync",
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        null,
                        new[] { typeof(BaseItem), typeof(CancellationToken) },
                        null);
                    Assert.False(await (Task<bool>)processSingle.Invoke(processTask, new object[] { video, CancellationToken.None }));
                }

                Assert.Equal(0, probeCalls);
                Assert.False(File.Exists(cachePath + ".bak"));
                Assert.Equal(originalJson, File.ReadAllText(cachePath));
                Assert.True(cache.TryGetFullCache(strmPath, out var intact));
                Assert.Equal(8_000_000L, intact.Size);
                Assert.Equal("hevc", Assert.Single(intact.MediaStreams).Codec);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData(0L)]
        public async Task LocalRebuildPreservesValidMetadataFromPureMetadataCacheAndChecksCompletenessOnQuarantine(long? libraryRunTimeTicks)
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-pure-meta-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                // 场景 1：纯元数据缓存 (mediaStreams: []) + 库内 Size/RunTimeTicks 已被重置 -> 本地重建必须保留原有效元数据
                string strmPath = Path.Combine(directory, "pure.strm");
                string cachePath = Path.Combine(directory, "pure.strmtool.json");
                File.WriteAllText(strmPath, "https://example.invalid/pure.mkv");
                File.WriteAllText(cachePath, "{\"version\":\"1.0\",\"isValid\":true,\"size\":8000000,\"runTimeTicks\":1234567,\"container\":\"mkv\",\"mediaStreams\":[]}");

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "PureMetaMovie",
                    Path = strmPath,
                    Size = 40,
                    RunTimeTicks = libraryRunTimeTicks,
                    Container = "strm",
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 }
                    }
                };
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };
                int probeCalls = 0;
                var encoder = CreateProxy<IMediaEncoder>((method, _) =>
                {
                    if (method.Name == nameof(IMediaEncoder.GetMediaInfo)) probeCalls++;
                    return Task.FromResult(new MediaInfo
                    {
                        Size = 9_000_000,
                        RunTimeTicks = 5_000_000,
                        Container = "mp4",
                        Bitrate = 4000000,
                        MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 } }
                    });
                });
                var repository = CreateProxy<IMediaStreamRepository>((method, args) =>
                {
                    if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams) && args[0] is Guid id)
                    {
                        var target = ((NoOpLibraryProxy)(object)library).Items.Find(i => i.Id == id) as LibraryVideo;
                        if (target != null) target.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                    }

                    return null;
                });

                using (var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }

                Assert.Equal(0, probeCalls);
                Assert.Equal(8_000_000L, video.Size);
                Assert.Equal(1_234_567L, video.RunTimeTicks);
                Assert.Equal("mkv", video.Container);

                var cache = new MediaInfoCache(NullLogger.Instance);
                Assert.True(cache.TryGetFullCache(strmPath, out var rebuilt));
                Assert.Equal(8_000_000L, rebuilt.Size);
                Assert.Equal(1_234_567L, rebuilt.RunTimeTicks);
                Assert.Equal("mkv", rebuilt.Container);
                Assert.Contains(rebuilt.MediaStreams, s => s.Type == MediaStreamType.Video && s.Codec == "h264");

                // 场景 2：坏缓存已隔离无法读取原数据，且库内 Size/RunTimeTicks 已重置 -> 不得把重置值固化进缓存，应回退远程探测
                string corruptStrm = Path.Combine(directory, "corrupt.strm");
                string corruptCache = Path.Combine(directory, "corrupt.strmtool.json");
                File.WriteAllText(corruptStrm, "https://example.invalid/corrupt.mp4");
                File.WriteAllText(corruptCache, "{bad-json");
                Assert.False(cache.TryGetFullCache(corruptStrm, out _));

                var resetVideo = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "ResetMovie",
                    Path = corruptStrm,
                    Size = 40,
                    RunTimeTicks = null,
                    Container = "strm",
                    Streams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" } }
                };
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { resetVideo };

                using (var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }

                Assert.Equal(1, probeCalls);
                Assert.True(cache.TryGetFullCache(corruptStrm, out var probedCache));
                Assert.Equal(9_000_000L, probedCache.Size);
                Assert.Equal(5_000_000L, probedCache.RunTimeTicks);
                Assert.Equal("mp4", probedCache.Container);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void LocalCacheMergeTreatsZeroRuntimeAsMissing()
        {
            var target = CacheMeta(8_000_000, 0, "mkv");
            var preserved = CacheMeta(8_000_000, 1_234_567, "mkv");
            var merge = typeof(ExtractTask).GetMethod("MergePreservedCacheMetadata", BindingFlags.Static | BindingFlags.NonPublic);

            merge.Invoke(null, new object[] { target, preserved });

            Assert.Equal(1_234_567L, target.RunTimeTicks);
        }

        [Fact]
        public async Task CoreStreamValidationDistinguishesPrimaryFromExternalTracksAcrossExtractAndRestore()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-core-streams-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                // 场景 1：视频条目库内仅剩外置音轨，存在有效视频缓存 -> 提取任务与恢复任务都不应跳过，应恢复视频流并保留外置音轨
                string videoStrm = Path.Combine(directory, "movie.strm");
                File.WriteAllText(videoStrm, "https://example.invalid/movie.mkv");
                var cache = new MediaInfoCache(NullLogger.Instance);
                Assert.True(await cache.SaveFullCacheAsync(
                    videoStrm,
                    new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 } },
                    CacheMeta(5_000_000, 3_600_000_000, "mkv")));

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "ExternalAudioOnlyVideo",
                    Path = videoStrm,
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Audio, Codec = "aac", IsExternal = true, Path = Path.Combine(directory, "movie.aac") }
                    }
                };
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };
                int repoSaves = 0;
                var repository = CreateProxy<IMediaStreamRepository>((method, args) =>
                {
                    if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                    {
                        repoSaves++;
                        if (args[0] is Guid id && id == video.Id)
                            video.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                    }

                    return null;
                });
                var encoder = CreateProxy<IMediaEncoder>((_, _) => Task.FromResult<MediaInfo>(null));

                using (var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }

                Assert.Equal(1, repoSaves);
                Assert.Contains(video.Streams, s => !s.IsExternal && s.Type == MediaStreamType.Video && s.Codec == "h264");
                Assert.Contains(video.Streams, s => s.IsExternal && s.Type == MediaStreamType.Audio && s.Codec == "aac");

                // 恢复任务同样应识别仅剩外置音轨的视频条目并从缓存恢复视频流
                video.Streams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Audio, Codec = "aac", IsExternal = true, Path = Path.Combine(directory, "movie.aac") }
                };
                repoSaves = 0;
                var restoreTask = new RestoreStrmInfoTask(library, encoder, repository, NullLogger<RestoreStrmInfoTask>.Instance);
                await restoreTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                Assert.Equal(1, repoSaves);
                Assert.Contains(video.Streams, s => !s.IsExternal && s.Type == MediaStreamType.Video);

                // 场景 2：音频条目原有内置 FLAC 流，缓存仅包含外置 AAC 音轨 -> 不得通过核心流校验，不得覆盖内置 FLAC
                string audioStrm = Path.Combine(directory, "song.strm");
                string audioCache = Path.Combine(directory, "song.strmtool.json");
                File.WriteAllText(audioStrm, "https://example.invalid/song.flac");
                File.WriteAllText(audioCache, "{\"isValid\":true,\"mediaStreams\":[{\"Index\":0,\"Type\":0,\"Codec\":\"aac\",\"IsExternal\":true,\"Path\":\"song.aac\"}]}");

                var audio = new LibraryAudio
                {
                    Id = Guid.NewGuid(),
                    Name = "FlacSong",
                    Path = audioStrm,
                    Streams = new List<MediaStream>
                    {
                        new() { Index = 0, Type = MediaStreamType.Audio, Codec = "flac", IsExternal = false }
                    }
                };
                Assert.True(cache.TryGetFullCache(audioStrm, out var extOnlyCache));
                Assert.False(StrmMediaInfoService.HasUsableMediaStreamsForItem(audio, extOnlyCache.MediaStreams));

                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { audio };
                repoSaves = 0;
                using (var extractTask = new ExtractHarness(library, forceRefresh: true, encoder: encoder, repository: repository, refreshDelayMs: 0))
                {
                    await extractTask.ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }

                Assert.Equal(0, repoSaves);
                Assert.Equal("flac", Assert.Single(audio.Streams).Codec);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task CacheRestoreSaveFailureDoesNotMutateMetadataOrTriggerRemoteProbe()
        {
            string directory = Path.Combine(Path.GetTempPath(), "strmtool-cache-savefail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string strmPath = Path.Combine(directory, "movie.strm");
                File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");

                var cache = new MediaInfoCache(NullLogger.Instance);
                Assert.True(await cache.SaveFullCacheAsync(
                    strmPath,
                    new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 } },
                    CacheMeta(8_000_000, 7_200_000_000, "mkv")));

                var video = new LibraryVideo
                {
                    Id = Guid.NewGuid(),
                    Name = "Movie",
                    Path = strmPath,
                    Size = 40,
                    Container = "strm",
                    Streams = new List<MediaStream>()
                };
                var library = DispatchProxy.Create<ILibraryManager, NoOpLibraryProxy>();
                ((NoOpLibraryProxy)(object)library).Items = new List<BaseItem> { video };

                int probeCalls = 0;
                var encoder = CreateProxy<IMediaEncoder>((method, _) =>
                {
                    if (method.Name == nameof(IMediaEncoder.GetMediaInfo)) probeCalls++;
                    return Task.FromResult<MediaInfo>(null);
                });
                var repository = CreateProxy<IMediaStreamRepository>((method, _) =>
                {
                    if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                    {
                        throw new InvalidOperationException("simulated repository write failure");
                    }

                    return null;
                });

                using var extractTask = new ExtractHarness(library, forceRefresh: false, encoder: encoder, repository: repository, refreshDelayMs: 0);
                await extractTask.ExtractSingleItemAsync(video, CancellationToken.None);

                // 复用初次读取快照（仅 1 次读取），写入失败时不得污染内存元数据，也不得触发远程探测
                Assert.Equal(1, video.StreamReads);
                Assert.Equal(40L, video.Size);
                Assert.Equal("strm", video.Container);
                Assert.Equal(0, video.Saves);
                Assert.Equal(0, probeCalls);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static T CreateProxy<T>(Func<MethodInfo, object[], object> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, DelegateProxy>();
            ((DelegateProxy)(object)proxy).Handler = handler;
            return proxy;
        }

        public class DelegateProxy : DispatchProxy
        {
            public Func<MethodInfo, object[], object> Handler { get; set; }
            protected override object Invoke(MethodInfo targetMethod, object[] args) => Handler(targetMethod, args);
        }

        private sealed class CapturingLogger<T> : ILogger<T>
        {
            public ConcurrentQueue<string> Messages { get; } = new();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => Messages.Enqueue(formatter(state, exception));
        }

        [Fact]
        public async Task CancelledRunDoesNotCountOrReportProgressForInterruptedItems()
        {
            using var cts = new CancellationTokenSource();
            var reports = new ConcurrentQueue<double>();
            var progress = new InlineProgress(reports.Enqueue);
            var items = Enumerable.Range(0, 2).Select(_ => (BaseItem)new LibraryVideo()).ToList();

            // 两个 worker 同时处理两个条目，均在处理中取消：
            // 若进度计数放在 finally 中，取消的条目会被计入并将进度推至 100。
            Func<BaseItem, CancellationToken, Task<bool>> action = async (_, ct) =>
            {
                await Task.Yield();
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return true;
            };

            var method = typeof(StrmLibraryTaskBase).GetMethod(
                "RunItemsAsync",
                BindingFlags.Static | BindingFlags.NonPublic,
                null,
                new[]
                {
                    typeof(IReadOnlyList<BaseItem>), typeof(SemaphoreSlim), typeof(int),
                    typeof(Func<BaseItem, CancellationToken, Task<bool>>), typeof(IProgress<double>),
                    typeof(Microsoft.Extensions.Logging.ILogger), typeof(CancellationToken)
                },
                null);
            Assert.NotNull(method);

            using var gate = new SemaphoreSlim(2, 2);
            var invocation = (Task<int>)method.Invoke(null, new object[]
            {
                items, gate, 2, action, progress, NullLogger.Instance, cts.Token
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await invocation);
            Assert.DoesNotContain(100, reports);
        }

        private sealed class InlineProgress(Action<double> report) : IProgress<double>
        {
            public void Report(double value) => report(value);
        }

        private static List<int> Filter(IReadOnlyList<int> items, Func<int, bool> predicate, CancellationToken token)
        {
            var method = typeof(StrmLibraryTaskBase)
                .GetMethod("FilterItemsInParallel", BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(typeof(int));
            try
            {
                return (List<int>)method.Invoke(null, new object[] { items, predicate, token });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public class NoOpLibraryProxy : DispatchProxy
        {
            public List<BaseItem> Items { get; set; }
            protected override object Invoke(MethodInfo targetMethod, object[] args) => targetMethod.Name switch
            {
                "GetItemList" => Items,
                "GetItemById" => Items?.Find(item => item.Id == (Guid)args[0]),
                _ => null
            };
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace StrmTool.Tests
{
    public sealed class MediaInfoCacheTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "strmtool-tests-" + Guid.NewGuid().ToString("N"));
        private readonly MediaInfoCache _cache = new MediaInfoCache(NullLogger.Instance);
        private string StrmPath => Path.Combine(_directory, "movie.strm");
        private string CachePath => Path.Combine(_directory, "movie.strmtool.json");

        public MediaInfoCacheTests()
        {
            Directory.CreateDirectory(_directory);
        }

        [Theory]
        [InlineData("/media/../secret.mp4", true)]
        [InlineData(@"C:\media\..\secret.mp4", true)]
        [InlineData(@"\\server\share\..\secret.mp4", true)]
        [InlineData("../movie.mp4", true)]
        [InlineData("/media/..", true)]
        [InlineData("..", true)]
        [InlineData("/media/./movie.mp4", false)]
        [InlineData("/media/movie..mp4", false)]
        [InlineData("/media/..movie.mp4", false)]
        [InlineData("/media/movie..", false)]
        [InlineData("/media/movie\0.mp4", true)]
        [InlineData("https://example.invalid/media/../secret.mp4", true)]
        [InlineData("https://example.invalid/media/%2e%2e/secret.mp4", true)]
        [InlineData("https://example.invalid/media%2f..%2fsecret.mp4", true)]
        [InlineData("https://example.invalid/media/%00movie.mp4", true)]
        [InlineData("https://example.invalid/movie.mp4?token=../value", false)]
        [InlineData("https://example.invalid?token=/../value", false)]
        [InlineData("https://example.invalid/movie.mp4#../fragment", false)]
        [InlineData("/media/%2e%2e/movie.mp4", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void TraversalValidationChecksPathSegmentsInsteadOfFilenameOrUrlParameters(string path, bool expected)
        {
            Assert.Equal(expected, MediaInfoCache.ContainsPathTraversal(path));
        }

        [Fact]
        public void LegacyConfigurationXmlWithRemovedFieldDeserializesCleanly()
        {
            var serializer = new XmlSerializer(typeof(PluginConfiguration));
            using var reader = new StringReader("<PluginConfiguration><VerifyStrmContentHash>true</VerifyStrmContentHash></PluginConfiguration>");
            var config = (PluginConfiguration)serializer.Deserialize(reader);
            Assert.True(config.EnableAutoExtract);
            Assert.True(config.EnableMediaInfoCache);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ValidCacheCanBeReadWithoutChangingTheFile(bool streamsOnly)
        {
            await SaveOriginalAsync();
            string originalJson = File.ReadAllText(CachePath);

            Assert.True(ReadCache(streamsOnly));
            Assert.Equal(originalJson, File.ReadAllText(CachePath));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ChangedStrmUrlReusesCacheWithoutChangingTheFile(bool streamsOnly)
        {
            await SaveOriginalAsync();
            string originalJson = File.ReadAllText(CachePath);
            File.WriteAllText(StrmPath, "https://example.invalid/media-b.mkv");

            Assert.True(ReadCache(streamsOnly));
            Assert.True(_cache.TryGetFullCache(StrmPath, out var reused));
            Assert.Equal(100, reused.Size);
            Assert.Equal("h264", Assert.Single(reused.MediaStreams).Codec);
            Assert.Equal(originalJson, File.ReadAllText(CachePath));
        }

        [Fact]
        public void LegacyCacheWithExtraFingerprintFieldRemainsReadable()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-b.mkv");
            const string legacyJson = "{\"version\":\"1.0\",\"isValid\":true,\"size\":100,\"strmContentHash\":\"LEGACY\",\"mediaStreams\":[{\"Index\":0,\"Type\":1,\"Codec\":\"h264\"}]}";
            File.WriteAllText(CachePath, legacyJson);

            Assert.True(_cache.TryGetFullCache(StrmPath, out var reused));
            Assert.Equal(100, reused.Size);
            Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out var streams));
            Assert.Equal("h264", Assert.Single(streams).Codec);
            Assert.Equal(legacyJson, File.ReadAllText(CachePath));
        }

        [Theory]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("{\"isValid\":false,\"mediaStreams\":[]}")]
        [InlineData("{invalid-json")]
        public void InvalidCacheIsRejectedAndQuarantined(string json)
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            File.WriteAllText(CachePath, json);

            Assert.False(_cache.TryGetFullCache(StrmPath, out _));
            Assert.False(_cache.TryGetCachedMediaStreams(StrmPath, out _));

            // 坏缓存被隔离为 .bak，原文件不再保留，后续探测会重新生成
            Assert.False(File.Exists(CachePath));
            Assert.True(File.Exists(CachePath + ".bak"));
        }

        [Fact]
        public async Task QuarantinedCacheCanBeRegeneratedByProbeSave()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            File.WriteAllText(CachePath, "{invalid-json");

            Assert.False(_cache.TryGetFullCache(StrmPath, out _));
            Assert.True(File.Exists(CachePath + ".bak"));

            // 模拟重新探测后的保存：缓存文件重新生成且可正常读取
            await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"));
            Assert.True(File.Exists(CachePath));
            Assert.True(_cache.TryGetFullCache(StrmPath, out var regenerated));
            Assert.Equal(100, regenerated.Size);
        }

        [Fact]
        public void StreamsReaderRequiresMediaStreamsAndQuarantinesMissingStreams()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            const string json = "{\"isValid\":true,\"size\":100}";
            File.WriteAllText(CachePath, json);

            Assert.True(_cache.TryGetFullCache(StrmPath, out _));
            Assert.False(_cache.TryGetCachedMediaStreams(StrmPath, out _));

            // 缺少媒体流的坏缓存被隔离为 .bak
            Assert.False(File.Exists(CachePath));
            Assert.True(File.Exists(CachePath + ".bak"));
        }

        [Fact]
        public void EmptyMediaStreamsArrayIsAcceptedByBothReadersWithoutQuarantine()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            const string json = "{\"isValid\":true,\"size\":100,\"mediaStreams\":[]}";
            File.WriteAllText(CachePath, json);

            Assert.True(_cache.TryGetFullCache(StrmPath, out var full));
            Assert.Empty(full.MediaStreams);
            Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out var streams));
            Assert.Empty(streams);

            Assert.True(File.Exists(CachePath));
            Assert.False(File.Exists(CachePath + ".bak"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RepeatedReadsDoNotPersistReturnedSnapshots(bool streamsOnly)
        {
            await SaveOriginalAsync();
            string originalJson = File.ReadAllText(CachePath);

            for (int i = 0; i < 128; i++)
            {
                if (streamsOnly)
                {
                    Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out var streams));
                    Assert.Single(streams).Codec = "modified-by-caller";
                }
                else
                {
                    Assert.True(_cache.TryGetFullCache(StrmPath, out var snapshot));
                    snapshot.Size = 999;
                    Assert.Single(snapshot.MediaStreams).Codec = "modified-by-caller";
                }
            }

            Assert.Equal(originalJson, File.ReadAllText(CachePath));
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        [Fact]
        public async Task ConcurrentReadsDoNotOverwriteNewProbeData()
        {
            await SaveOriginalAsync();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(async () =>
            {
                await start.Task;
                for (int i = 0; i < 128; i++)
                {
                    Assert.True(_cache.TryGetFullCache(StrmPath, out _));
                    Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out _));
                }
            })).ToArray();
            var writer = Task.Run(async () =>
            {
                await start.Task;
                for (int i = 0; i < 8; i++)
                {
                    await _cache.SaveFullCacheAsync(StrmPath, Streams("hevc"), CacheMeta(200, 2000, "mp4"));
                }
            });

            start.SetResult(true);
            await Task.WhenAll(readers.Append(writer));

            Assert.True(_cache.TryGetFullCache(StrmPath, out var current));
            Assert.Equal(200, current.Size);
            Assert.Equal(2000L, current.RunTimeTicks);
            Assert.Equal("mp4", current.Container);
            Assert.Equal("hevc", Assert.Single(current.MediaStreams).Codec);
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        [Fact]
        public async Task ExportPreservesExistingCache()
        {
            await SaveOriginalAsync();
            string originalJson = File.ReadAllText(CachePath);
            File.WriteAllText(StrmPath, "https://example.invalid/media-b.mkv");

            Assert.False(await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"),
                onlyIfMissing: true));

            Assert.Equal(originalJson, File.ReadAllText(CachePath));
            Assert.True(_cache.TryGetFullCache(StrmPath, out _));
        }

        [Theory]
        [InlineData("{invalid-json")]
        [InlineData("{\"isValid\":true,\"mediaStreams\":[]}")]
        public async Task ExportDoesNotOverwriteCorruptOrLegacyCache(string json)
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            File.WriteAllText(CachePath, json);
            Assert.False(await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"),
                onlyIfMissing: true));
            Assert.Equal(json, File.ReadAllText(CachePath));
        }

        [Fact]
        public async Task ConcurrentExportsAcrossInstancesOnlyCreateOneCache()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                new MediaInfoCache(NullLogger.Instance).SaveFullCacheAsync(
                    StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"), onlyIfMissing: true)));
            Assert.Single(results, saved => saved);
            Assert.True(_cache.TryGetFullCache(StrmPath, out _));
        }

        [Fact]
        public async Task SubtitleSnapshotDoesNotMutateInputAndRestoresAbsolutePaths()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            string subtitlePath = Path.Combine(_directory, "movie.zh.srt");
            string remotePath = "https://example.invalid/movie.en.srt";
            var streams = Streams("h264");
            streams.Add(new MediaStream { Index = 1, Type = MediaStreamType.Subtitle, IsExternal = true, Path = subtitlePath });
            streams.Add(new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, IsExternal = true, IsExternalUrl = true, Path = remotePath });
            Assert.True(await _cache.SaveFullCacheAsync(StrmPath, streams, CacheMeta(100, 1000, "mkv")));

            Assert.Equal(subtitlePath, streams[1].Path);
            var serialized = JsonSerializer.Deserialize<MediaInfoCacheData>(File.ReadAllText(CachePath));
            Assert.Equal("movie.zh.srt", serialized.MediaStreams[1].Path);
            Assert.Equal(remotePath, serialized.MediaStreams[2].Path);
            Assert.True(_cache.TryGetFullCache(StrmPath, out var full));
            Assert.Equal(subtitlePath, full.MediaStreams[1].Path);
            Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out var restored));
            Assert.Equal(subtitlePath, restored[1].Path);
            Assert.Equal(remotePath, restored[2].Path);
        }

        [Fact]
        public async Task SubtitlesOutsideStrmDirectoryAreNotMappedToWrongFiles()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            var streams = Streams("h264");
            string outside = Path.Combine(Path.GetTempPath(), "elsewhere", "movie.srt");
            streams.Add(new MediaStream { Type = MediaStreamType.Subtitle, IsExternal = true, Path = outside });
            Assert.True(await _cache.SaveFullCacheAsync(StrmPath, streams, CacheMeta(100, 1000, "mkv")));
            Assert.Equal(outside, streams[1].Path);
            Assert.True(_cache.TryGetCachedMediaStreams(StrmPath, out var restored));
            Assert.Single(restored);
            Assert.DoesNotContain(outside, File.ReadAllText(CachePath));
        }

        [Fact]
        public void LegacyAbsoluteSubtitlePathsOutsideDirectoryAreDroppedOnRead()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            string outside = Path.Combine(Path.GetTempPath(), "elsewhere", "movie.srt");
            var data = new MediaInfoCacheData
            {
                Version = "1.0",
                IsValid = true,
                MediaStreams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                    new() { Index = 1, Type = MediaStreamType.Subtitle, IsExternal = true, Path = outside }
                }
            };
            File.WriteAllText(CachePath, JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            }));

            Assert.True(_cache.TryGetFullCache(StrmPath, out var full));
            Assert.Single(full.MediaStreams);
            Assert.DoesNotContain(full.MediaStreams, s => s.Type == MediaStreamType.Subtitle);
        }

        [Fact]
        public async Task AsyncReadAppliesSameValidationAsSyncRead()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            Assert.True(await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv")));

            var cache = await _cache.GetFullCacheAsync(StrmPath);
            Assert.NotNull(cache);
            Assert.Equal(100, cache.Size);

            File.WriteAllText(CachePath, "{invalid-json");
            Assert.Null(await _cache.GetFullCacheAsync(StrmPath));
            Assert.True(File.Exists(CachePath + ".bak"));
        }

        [Fact]
        public async Task WriteFailureReturnsFalseWithoutLeavingTemporaryFiles()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            // 使用目录占据目标路径，跨平台确定性触发 rename 失败（不依赖用户权限）。
            Directory.CreateDirectory(CachePath);
            Assert.False(await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv")));
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        [Fact]
        public async Task TransientReadFailureDoesNotQuarantineValidCache()
        {
            await SaveOriginalAsync();
            using (var exclusive = new FileStream(CachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(_cache.TryGetFullCache(StrmPath, out _));
                Assert.False(_cache.TryGetCachedMediaStreams(StrmPath, out _));
                Assert.True(File.Exists(CachePath));
                Assert.False(File.Exists(CachePath + ".bak"));
            }
            Assert.True(_cache.TryGetFullCache(StrmPath, out _));
        }

        [Fact]
        public async Task QuarantineAndWriterShareLockAcrossCacheInstances()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            File.WriteAllText(CachePath, "{invalid-json");
            using var logger = new BlockingQuarantineLogger();
            var reader = Task.Run(() => new MediaInfoCache(logger).TryGetFullCache(StrmPath, out _));
            Task<bool> writer = null;
            bool snapshotRequested = false;
            IEnumerable<MediaStream> TrackedStreams()
            {
                snapshotRequested = true;
                yield return new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" };
            }
            try
            {
                await logger.Quarantined.Task.WaitAsync(TimeSpan.FromSeconds(10));
                writer = _cache.SaveFullCacheAsync(Path.Combine(_directory, ".", "movie.strm"), TrackedStreams(), CacheMeta(200, 2000, "mp4"));
                // 别名路径必须归一到同一锁；写入不能越过锁去序列化快照或创建临时文件。
                Assert.False(snapshotRequested);
                Assert.False(writer.IsCompleted);
                Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
            }
            finally
            {
                logger.Release.Set();
                await reader.WaitAsync(TimeSpan.FromSeconds(10));
                if (writer != null)
                    await writer.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.True(await writer);
            Assert.True(_cache.TryGetFullCache(StrmPath, out var current));
            Assert.Equal("hevc", Assert.Single(current.MediaStreams).Codec);
            Assert.Equal("{invalid-json", File.ReadAllText(CachePath + ".bak"));
        }

        [Fact]
        public async Task CancelledSaveDoesNotCreateCache()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _cache.SaveFullCacheAsync(
                StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"), cancellationToken: cts.Token));
            Assert.False(File.Exists(CachePath));
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        [Fact]
        public void PruneQuarantineBackupsPreservesManualBackupsAndHandlesWildcardNames()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");

            // 创建多个时间很早的用户手工备份与非标准命名备份
            var manualBackups = new[]
            {
                CachePath + ".manual.bak",
                CachePath + ".before-upgrade.bak",
                CachePath + ".0.bak",
                CachePath + ".01.bak",
                CachePath + ".custom.1.bak"
            };
            var oldTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var path in manualBackups)
            {
                File.WriteAllText(path, "user-backup");
                File.SetLastWriteTimeUtc(path, oldTime);
            }

            // 连续触发 7 次坏缓存隔离，超出插件保留上限 5 份
            for (int i = 0; i < 7; i++)
            {
                File.WriteAllText(CachePath, "{invalid-" + i);
                File.SetLastWriteTimeUtc(CachePath, oldTime.AddMinutes(i + 1));
                Assert.False(_cache.TryGetFullCache(StrmPath, out _));
            }

            // 用户手工备份全部完好保留
            foreach (var path in manualBackups)
            {
                Assert.True(File.Exists(path), $"Manual backup should not be pruned: {path}");
                Assert.Equal("user-backup", File.ReadAllText(path));
            }

            // 插件自身隔离备份被限制在 5 份以内
            var manualSet = new HashSet<string>(manualBackups, StringComparer.Ordinal);
            var pluginBackups = Directory.EnumerateFiles(_directory, "*.bak")
                .Where(path => !manualSet.Contains(path))
                .ToList();
            Assert.Equal(5, pluginBackups.Count);

            // 非 Windows 平台进一步验证文件名包含 ? 和 * 通配符时不会误删其他条目的备份
            if (!OperatingSystem.IsWindows())
            {
                var wildcardStrm = Path.Combine(_directory, "movie?*.strm");
                var wildcardCache = Path.Combine(_directory, "movie?*.strmtool.json");
                var unrelatedBackup = Path.Combine(_directory, "movieXY.strmtool.json.bak");
                File.WriteAllText(wildcardStrm, "https://example.invalid/w.mkv");
                File.WriteAllText(unrelatedBackup, "other-movie");
                File.SetLastWriteTimeUtc(unrelatedBackup, oldTime);

                for (int i = 0; i < 6; i++)
                {
                    File.WriteAllText(wildcardCache, "{bad-" + i);
                    File.SetLastWriteTimeUtc(wildcardCache, oldTime.AddMinutes(10 + i));
                    Assert.False(_cache.TryGetFullCache(wildcardStrm, out _));
                }

                Assert.True(File.Exists(unrelatedBackup));
                Assert.Equal("other-movie", File.ReadAllText(unrelatedBackup));
            }
        }

        [Fact]
        public async Task HasPendingCacheRebuildTracksQuarantinedCacheUntilRebuilt()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            Assert.False(_cache.HasPendingCacheRebuild(StrmPath));

            // 仅存在用户手工备份时，不应误判为待重建
            File.WriteAllText(CachePath + ".manual.bak", "manual");
            Assert.False(_cache.HasPendingCacheRebuild(StrmPath));

            // 坏缓存被隔离后应标记待重建
            File.WriteAllText(CachePath, "{invalid-json");
            Assert.False(_cache.TryGetFullCache(StrmPath, out _));
            Assert.False(_cache.HasCacheFile(StrmPath));
            Assert.True(_cache.HasPendingCacheRebuild(StrmPath));

            // 重新写入有效缓存后，待重建状态清除
            Assert.True(await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv")));
            Assert.True(_cache.HasCacheFile(StrmPath));
            Assert.False(_cache.HasPendingCacheRebuild(StrmPath));
        }

        private sealed class BlockingQuarantineLogger : ILogger, IDisposable
        {
            public TaskCompletionSource<bool> Quarantined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public ManualResetEventSlim Release { get; } = new(false);
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (formatter(state, exception).Contains("moved to", StringComparison.Ordinal))
                {
                    Quarantined.TrySetResult(true);
                    if (!Release.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Quarantine test was not released");
                }
            }
            public void Dispose() => Release.Dispose();
        }

        private async Task<MediaInfoCacheData> SaveOriginalAsync()
        {
            File.WriteAllText(StrmPath, "https://example.invalid/media-a.mkv");
            await _cache.SaveFullCacheAsync(StrmPath, Streams("h264"), CacheMeta(100, 1000, "mkv"));
            Assert.True(_cache.TryGetFullCache(StrmPath, out var original));
            return original;
        }

        private bool ReadCache(bool streamsOnly)
        {
            return streamsOnly
                ? _cache.TryGetCachedMediaStreams(StrmPath, out _)
                : _cache.TryGetFullCache(StrmPath, out _);
        }

        private static MediaInfoCacheData CacheMeta(long size, long? runTimeTicks, string container, int totalBitrate = 0)
        {
            return new MediaInfoCacheData
            {
                Size = size,
                RunTimeTicks = runTimeTicks,
                Container = container,
                TotalBitrate = totalBitrate
            };
        }

        private static List<MediaStream> Streams(string codec)
        {
            return new List<MediaStream>
            {
                new MediaStream { Index = 0, Codec = codec, Type = MediaStreamType.Video }
            };
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}

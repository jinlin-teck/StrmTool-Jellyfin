using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace StrmTool.Tests;

public sealed class MediaInfoServiceTests
{
    [Fact]
    public async Task SavingStreamsPreservesExternalTracksAndUpdatesVideoFields()
    {
        var subtitle = new MediaStream { Index = 0, Type = MediaStreamType.Subtitle, IsExternal = true, Path = "/movie.zh.srt", Language = "zho" };
        var audio = new MediaStream { Index = 3, Type = MediaStreamType.Audio, IsExternal = true, Path = "/movie.en.aac" };
        var item = new TestVideo { Id = Guid.NewGuid(), DefaultVideoStreamIndex = 1, Streams = new List<MediaStream> { subtitle, audio } };
        var incoming = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video },
            new() { Index = 1, Type = MediaStreamType.Audio },
            new() { Index = 2, Type = MediaStreamType.Subtitle, IsExternal = true, Path = subtitle.Path, Language = "old" }
        };
        List<MediaStream> saved = null;
        var repository = Proxy<IMediaStreamRepository>((method, args) => { saved = ((IReadOnlyList<MediaStream>)args[1]).ToList(); return null; });
        var service = new StrmMediaInfoService(null, null, repository, NullLogger.Instance);
        await service.SaveMediaStreamsAsync(item, incoming, CancellationToken.None);
        Assert.Equal(4, saved.Count);
        Assert.Equal(4, saved.Select(s => s.Index).Distinct().Count());
        Assert.Equal("zho", saved.Single(s => s.Type == MediaStreamType.Subtitle).Language);
        Assert.Contains(saved, s => s.Path == audio.Path);
        Assert.Equal(0, item.DefaultVideoStreamIndex);
        Assert.True(item.HasSubtitles);
        Assert.Equal(1, item.Saves);
        Assert.Equal(0, subtitle.Index);
        Assert.Equal(2, incoming[2].Index);
    }

    [Theory]
    [InlineData(EmbeddedSubtitleOptions.AllowAll, true, true)]
    [InlineData(EmbeddedSubtitleOptions.AllowText, true, false)]
    [InlineData(EmbeddedSubtitleOptions.AllowImage, false, true)]
    [InlineData(EmbeddedSubtitleOptions.AllowNone, false, false)]
    public async Task SavingStrmVideoStreamsAppliesLibrarySubtitlePolicy(
        EmbeddedSubtitleOptions policy, bool keepText, bool keepImage)
    {
        var item = new TestVideo
        {
            Id = Guid.NewGuid(), Path = "/movie.strm",
            Streams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Subtitle, IsExternal = true, Path = "/movie.zh.srt" },
                new() { Type = MediaStreamType.Audio, IsExternal = true, Path = "/movie.en.aac" }
            }
        };
        var incoming = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video },
            new() { Index = 1, Type = MediaStreamType.Subtitle, Codec = "subrip" },
            new() { Index = 2, Type = MediaStreamType.Audio },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "pgssub" }
        };
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            Assert.Equal(nameof(ILibraryManager.GetLibraryOptions), method.Name);
            Assert.Same(item, args[0]);
            return new LibraryOptions { AllowEmbeddedSubtitles = policy };
        });
        var repository = Proxy<IMediaStreamRepository>((method, args) =>
        {
            item.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
            return null;
        });
        var service = new StrmMediaInfoService(library, null, repository, NullLogger.Instance);

        var saved = await service.SaveMediaStreamsAsync(item, incoming, CancellationToken.None);

        Assert.Equal(4, incoming.Count);
        Assert.Equal(saved.Select(s => s.Index), item.Streams.Select(s => s.Index));
        Assert.Contains(saved, s => s.Type == MediaStreamType.Audio && s.Index == 2);
        Assert.Equal(keepText, saved.Any(s => s.Index == 1 && s.Codec == "subrip"));
        Assert.Equal(keepImage, saved.Any(s => s.Index == 3 && s.Codec == "pgssub"));
        Assert.Contains(saved, s => s.IsExternal && s.Index == 4 && s.Path == "/movie.zh.srt");
        Assert.Contains(saved, s => s.IsExternal && s.Index == 5 && s.Path == "/movie.en.aac");
        Assert.Equal(0, item.DefaultVideoStreamIndex);
        Assert.True(item.HasSubtitles);
    }

    [Fact]
    public async Task ExtractionKeepsCompleteProbeCacheAndAppliesCurrentLibraryPolicyOnRestore()
    {
        var directory = Directory.CreateTempSubdirectory("strmtool-subtitles-");
        try
        {
            var item = new TestVideo { Id = Guid.NewGuid(), Path = Path.Combine(directory.FullName, "movie.strm"), HasSubtitles = true };
            File.WriteAllText(item.Path, "https://example.invalid/movie.mkv");
            var libraryOptions = new LibraryOptions { AllowEmbeddedSubtitles = EmbeddedSubtitleOptions.AllowNone };
            var library = Proxy<ILibraryManager>((method, args) =>
                method.Name == nameof(ILibraryManager.GetLibraryOptions) ? libraryOptions : null);
            var mediaInfo = new MediaInfo
            {
                MediaStreams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Video },
                    new() { Index = 1, Type = MediaStreamType.Subtitle, Codec = "subrip" },
                    new() { Index = 2, Type = MediaStreamType.Subtitle, Codec = "pgssub" }
                }
            };
            int probes = 0;
            var encoder = Proxy<IMediaEncoder>((method, args) =>
            {
                probes++;
                return Task.FromResult(mediaInfo);
            });
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                item.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                return null;
            });
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: true, ignoreCache: false);

            await task.ExtractSingleItemAsync(item, CancellationToken.None);
            Assert.Single(item.Streams);
            Assert.False(item.HasSubtitles);

            var cache = new MediaInfoCache(NullLogger.Instance);
            Assert.True(cache.TryGetFullCache(item.Path, out var cached));
            Assert.Equal(new[] { 0, 1, 2 }, cached.MediaStreams.Select(s => s.Index));

            libraryOptions.AllowEmbeddedSubtitles = EmbeddedSubtitleOptions.AllowAll;
            await task.ExtractSingleItemAsync(item, CancellationToken.None);
            Assert.Equal(new[] { 0, 1, 2 }, item.Streams.Select(s => s.Index));
            Assert.True(item.HasSubtitles);

            libraryOptions.AllowEmbeddedSubtitles = EmbeddedSubtitleOptions.AllowNone;
            await task.ExtractSingleItemAsync(item, CancellationToken.None);
            Assert.Single(item.Streams);
            Assert.False(item.HasSubtitles);
            Assert.Equal(1, probes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ExtractionPersistsFreshMetadataRegardlessOfCacheSettings(bool cacheEnabled, bool ignoreCache)
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var item = new TestVideo
            {
                Id = Guid.NewGuid(), Path = Path.Combine(directory, "movie.strm"),
                DefaultVideoStreamIndex = 99, HasSubtitles = true,
                Size = 100000, RunTimeTicks = 72000000000, Container = "mkv", Width = 1920, Height = 1080, TotalBitrate = 1000
            };
            File.WriteAllText(item.Path, "https://example.invalid/new.mp4");
            if (!cacheEnabled || ignoreCache)
            {
                var cache = new MediaInfoCache(NullLogger.Instance);
                await cache.SaveFullCacheAsync(item.Path,
                    new List<MediaStream> { new() { Type = MediaStreamType.Video, Index = 0, Width = 1920, Height = 1080 } },
                    new MediaInfoCacheData { Size = 100000, RunTimeTicks = 72000000000, Container = "mkv" });
            }
            else
            {
                // 坏缓存会被自动隔离并触发重新探测
                File.WriteAllText(Path.Combine(directory, "movie.strmtool.json"), "{invalid-json");
            }
            var mediaInfo = new MediaInfo
            {
                Size = 200000, RunTimeTicks = 36000000000, Container = "mp4", Bitrate = 2000,
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Width = 3840, Height = 2160 } }
            };
            var encoder = Proxy<IMediaEncoder>((method, args) => Task.FromResult(mediaInfo));
            var repository = Proxy<IMediaStreamRepository>((method, args) => { item.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList(); return null; });
            var library = Proxy<ILibraryManager>((method, args) => null);
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled, ignoreCache);
            await task.ExtractSingleItemAsync(item, CancellationToken.None);
            Assert.Equal(200000L, item.Size);
            Assert.Equal(36000000000L, item.RunTimeTicks);
            Assert.Equal("mp4", item.Container);
            Assert.Equal(3840, item.Width);
            Assert.Equal(2160, item.Height);
            Assert.Equal(2000, item.TotalBitrate);
            Assert.Equal(0, item.DefaultVideoStreamIndex);
            Assert.False(item.HasSubtitles);
            Assert.True(item.IsShortcut);
            Assert.Equal("https://example.invalid/new.mp4", item.ShortcutPath);
            Assert.True(item.Saves > 0);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ExtractionReusesExistingCacheAfterStrmUrlChanges()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var item = new TestVideo { Id = Guid.NewGuid(), Path = Path.Combine(directory, "movie.strm") };
            File.WriteAllText(item.Path, "https://example.invalid/115/movie.mkv");
            var cache = new MediaInfoCache(NullLogger.Instance);
            await cache.SaveFullCacheAsync(item.Path,
                new List<MediaStream> { new() { Type = MediaStreamType.Video, Index = 0, Codec = "hevc", Width = 3840, Height = 2160 } },
                new MediaInfoCacheData { Size = 100000, RunTimeTicks = 72000000000, Container = "mkv", Width = 3840, Height = 2160, TotalBitrate = 2000 });

            File.WriteAllText(item.Path, "https://example.invalid/115-openapi/movie.mkv");
            int probeCalls = 0;
            var encoder = Proxy<IMediaEncoder>((method, args) =>
            {
                if (method.Name == nameof(IMediaEncoder.GetMediaInfo)) probeCalls++;
                return Task.FromResult<MediaInfo>(null);
            });
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                    item.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                return null;
            });
            var library = Proxy<ILibraryManager>((method, args) => null);
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: true, ignoreCache: false, ignoreExisting: false);
            await task.ExtractSingleItemAsync(item, CancellationToken.None);

            Assert.Equal(0, probeCalls);
            Assert.Single(item.Streams);
            Assert.Equal(100000L, item.Size);
            Assert.Equal(3840, item.Width);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task SavingAudioStreamsDiscoversLocalLyricsAndSetsAudioFlags()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-audio-lyric-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "song.strm");
            string lrcPath = Path.Combine(directory, "song.lrc");
            File.WriteAllText(strmPath, "https://example.invalid/music/song.mp3");
            File.WriteAllText(lrcPath, "[00:00.00]Test lyric");

            var audio = new TestAudio { Id = Guid.NewGuid(), Path = strmPath };
            var incoming = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" },
                new() { Index = 1, Type = MediaStreamType.EmbeddedImage, Codec = "mjpeg" }
            };
            List<MediaStream> saved = null;
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                saved = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                return null;
            });
            var service = new StrmMediaInfoService(null, null, repository, NullLogger.Instance);

            await service.SaveMediaStreamsAsync(audio, incoming, CancellationToken.None);

            Assert.Equal(3, saved.Count);
            var lyricStream = Assert.Single(saved, s => s.Type == MediaStreamType.Lyric);
            Assert.Equal(lrcPath, lyricStream.Path);
            Assert.Equal(2, lyricStream.Index);
            Assert.True(audio.HasLyrics);
            Assert.Equal(new[] { lrcPath }, audio.LyricFiles);

            // 删除本地歌词文件后再次保存：陈旧本地歌词流自愈剔除，并同步清空 LyricFiles
            audio.Streams = saved;
            File.Delete(lrcPath);
            await service.SaveMediaStreamsAsync(audio, incoming, CancellationToken.None);
            Assert.DoesNotContain(saved, s => s.Type == MediaStreamType.Lyric);
            Assert.False(audio.HasLyrics);
            Assert.Empty(audio.LyricFiles);

            // 残留的 HasLyrics 在无任何歌词证据时应复位
            audio.HasLyrics = true;
            await service.SaveMediaStreamsAsync(audio, incoming, CancellationToken.None);
            Assert.False(audio.HasLyrics);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SavingAudioLyricsFailureDoesNotMutateAudioMetadata()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-audio-savefail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "song.strm");
            File.WriteAllText(strmPath, "https://example.invalid/music/song.mp3");
            File.WriteAllText(Path.Combine(directory, "song.lrc"), "[00:00.00]Test lyric");
            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                HasLyrics = false,
                LyricFiles = Array.Empty<string>()
            };
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
                throw new InvalidOperationException("simulated repository write failure"));
            var service = new StrmMediaInfoService(null, null, repository, NullLogger.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveMediaStreamsAsync(
                audio,
                new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" } },
                CancellationToken.None));

            Assert.False(audio.HasLyrics);
            Assert.Empty(audio.LyricFiles);
            Assert.Equal(0, audio.Saves);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CacheRestoreRecoversAudioLyricFlagsAndShortcutPath()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-audio-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "song.strm");
            string lrcPath = Path.Combine(directory, "song.lrc");
            string remoteUrl = "https://example.invalid/music/song.mp3";
            File.WriteAllText(strmPath, remoteUrl);
            File.WriteAllText(lrcPath, "[00:00.00]Lyric");

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                Size = 5000000,
                RunTimeTicks = 100000000,
                Container = "mp3",
                TotalBitrate = 192000,
                HasLyrics = false,
                LyricFiles = Array.Empty<string>(),
                IsShortcut = false,
                ShortcutPath = null
            };

            var cacheData = new MediaInfoCacheData
            {
                IsValid = true,
                Size = 5000000,
                RunTimeTicks = 100000000,
                Container = "mp3",
                TotalBitrate = 192000,
                MediaStreams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" },
                    new() { Index = 1, Type = MediaStreamType.Lyric, Path = lrcPath }
                }
            };

            Assert.True(StrmMediaInfoService.NeedsRestore(audio, cacheData));
            Assert.True(StrmMediaInfoService.TryRestoreMetadataFromCache(audio, cacheData));
            Assert.True(audio.HasLyrics);
            Assert.Equal(new[] { lrcPath }, audio.LyricFiles);
            Assert.True(audio.IsShortcut);
            Assert.Equal(remoteUrl, audio.ShortcutPath);
            Assert.False(StrmMediaInfoService.NeedsRestore(audio, cacheData));
            Assert.False(StrmMediaInfoService.TryRestoreMetadataFromCache(audio, cacheData));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CacheRestoreClearsStaleShortcutWhenTargetBecomesLocal()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-local-shortcut-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string localPath = Path.Combine(directory, "movie.mkv");
            File.WriteAllText(localPath, "local media");
            File.WriteAllText(strmPath, localPath);

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                IsShortcut = true,
                ShortcutPath = "https://example.invalid/old.mkv"
            };
            var cacheData = new MediaInfoCacheData
            {
                IsValid = true,
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "aac" } }
            };

            Assert.True(StrmMediaInfoService.NeedsRestore(audio, cacheData));
            Assert.True(StrmMediaInfoService.TryRestoreMetadataFromCache(audio, cacheData));
            Assert.False(audio.IsShortcut);
            Assert.Null(audio.ShortcutPath);
            Assert.False(StrmMediaInfoService.NeedsRestore(audio, cacheData));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ProbeClearsShortcutWhenTargetChangedToLocalFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-local-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string localPath = Path.Combine(directory, "movie.mkv");
            File.WriteAllText(localPath, "local media");
            File.WriteAllText(strmPath, localPath);

            var item = new TestVideo
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                IsShortcut = true,
                ShortcutPath = "https://example.invalid/old.mkv"
            };
            var mediaInfo = new MediaInfo
            {
                Size = 1024,
                Container = "mkv",
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Width = 1920, Height = 1080 } }
            };
            var encoder = Proxy<IMediaEncoder>((method, args) => Task.FromResult(mediaInfo));
            var repository = Proxy<IMediaStreamRepository>((method, args) => null);
            var library = Proxy<ILibraryManager>((method, args) => null);
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: false, ignoreCache: false);

            await task.ExtractSingleItemAsync(item, CancellationToken.None);

            Assert.False(item.IsShortcut);
            Assert.Null(item.ShortcutPath);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task PeopleReadFailureDoesNotReplaceExistingPeople()
    {
        var audio = new TestAudio
        {
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Name = "婉君",
            Album = "皇牌影视金曲1",
            Artists = new[] { "卓依婷" },
            AlbumArtists = new[] { "卓依婷" }
        };

        int updatePeopleCalls = 0;
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ILibraryManager.GetPeople):
                    throw new InvalidOperationException("database unavailable");
                case nameof(ILibraryManager.UpdatePeople):
                    updatePeopleCalls++;
                    return null;
                default:
                    return null;
            }
        });

        Assert.False(await StrmMediaInfoService.SyncAudioRelationshipsStaticAsync(audio, library, CancellationToken.None));
        Assert.Equal(0, updatePeopleCalls);
    }

    [Fact]
    public async Task MediaSourceDecoratorRewritesStrmAudioAndSkipsRedundantPlaybackProbe()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-audio-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "track.strm");
            string shortcutUrl = "https://example.invalid/music/shortcut.mp3";
            string fallbackFileUrl = "https://example.invalid/music/%E8%88%9E%E5%BF%B5.mp3?sign=abc";
            File.WriteAllText(strmPath, fallbackFileUrl);

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                Container = "strm",
                IsShortcut = true,
                ShortcutPath = shortcutUrl,
                Streams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" }
                }
            };

            bool? capturedAllowProbe = null;
            var inner = Proxy<IMediaSourceManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IMediaSourceManager.GetMediaStreams):
                        return (IReadOnlyList<MediaStream>)audio.Streams;
                    case nameof(IMediaSourceManager.GetPathProtocol):
                        return ((string)args[0]).StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? MediaProtocol.Http
                            : MediaProtocol.File;
                    case nameof(IMediaSourceManager.SupportsDirectStream):
                        return (MediaProtocol)args[1] == MediaProtocol.Http;
                    case nameof(IMediaSourceManager.GetStaticMediaSources):
                        return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo>
                        {
                            new()
                            {
                                Id = audio.Id.ToString("N"),
                                Path = strmPath,
                                Protocol = MediaProtocol.File,
                                IsRemote = false,
                                Container = "strm",
                                SupportsDirectStream = false,
                                MediaStreams = audio.Streams
                            }
                        };
                    case nameof(IMediaSourceManager.GetPlaybackMediaSources):
                        capturedAllowProbe = (bool)args[2];
                        return Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new List<MediaSourceInfo>
                        {
                            new()
                            {
                                Id = audio.Id.ToString("N"),
                                Path = strmPath,
                                Protocol = MediaProtocol.File,
                                IsRemote = false,
                                Container = "strm",
                                SupportsDirectStream = false,
                                MediaStreams = audio.Streams
                            }
                        });
                    default:
                        throw new NotSupportedException(method.Name);
                }
            });

            var emptyServices = new ServiceCollection();
            new PluginServiceRegistrator().RegisterServices(emptyServices, null);
            Assert.False(PluginServiceRegistrator.IsRegistered);

            var services = new ServiceCollection();
            services.AddSingleton<ILogger<StrmMediaSourceManagerDecorator>>(NullLogger<StrmMediaSourceManagerDecorator>.Instance);
            services.AddSingleton(inner);
            new PluginServiceRegistrator().RegisterServices(services, null);
            Assert.True(PluginServiceRegistrator.IsRegistered);
            using var provider = services.BuildServiceProvider();
            var manager = provider.GetRequiredService<IMediaSourceManager>();

            // 磁盘 .strm 为权威目标来源，覆盖陈旧的 ShortcutPath 并同步内存字段；SupportsDirectStream 可从 false 升级为 true
            var staticSource = Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true));
            Assert.Equal(fallbackFileUrl, staticSource.Path);
            Assert.Equal(fallbackFileUrl, audio.ShortcutPath);
            Assert.Equal(MediaProtocol.Http, staticSource.Protocol);
            Assert.True(staticSource.IsRemote);
            Assert.True(staticSource.SupportsDirectStream);
            Assert.Equal("mp3", staticSource.Container);
            Assert.Equal(0, staticSource.DefaultAudioStreamIndex);

            // ShortcutPath 缺失时起播读取 .strm 文件并写回内存 ShortcutPath，且已有音频流时跳过起播探测
            audio.ShortcutPath = null;
            audio.IsShortcut = false;
            var playbackSource = Assert.Single(await manager.GetPlaybackMediaSources(
                audio,
                user: null,
                allowMediaProbe: true,
                enablePathSubstitution: true,
                CancellationToken.None));
            Assert.False(capturedAllowProbe);
            Assert.Equal(fallbackFileUrl, playbackSource.Path);
            Assert.Equal(fallbackFileUrl, audio.ShortcutPath);
            Assert.True(audio.IsShortcut);
            Assert.Equal(MediaProtocol.Http, playbackSource.Protocol);
            Assert.True(playbackSource.IsRemote);
            Assert.True(playbackSource.SupportsDirectStream);

            // .strm 暂时不可用（缺失）时，回退使用内存中的有效 ShortcutPath
            File.Delete(strmPath);
            audio.ShortcutPath = shortcutUrl;
            var fallbackSource = Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true));
            Assert.Equal(shortcutUrl, fallbackSource.Path);
            File.WriteAllText(strmPath, fallbackFileUrl);

            // 尚无音频流时保留 allowMediaProbe=true 兜底
            audio.Streams.Clear();
            await manager.GetPlaybackMediaSources(
                audio,
                user: null,
                allowMediaProbe: true,
                enablePathSubstitution: true,
                CancellationToken.None);
            Assert.True(capturedAllowProbe);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DecoratorRefreshesLocalTargetAfterStrmChange()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-local-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string first = Path.Combine(directory, "first.mkv");
            string second = Path.Combine(directory, "second-longer.mkv");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            File.WriteAllText(strmPath, first);

            var audio = new TestAudio { Id = Guid.NewGuid(), Path = strmPath };
            var inner = Proxy<IMediaSourceManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IMediaSourceManager.GetPathProtocol):
                        return MediaProtocol.File;
                    case nameof(IMediaSourceManager.SupportsDirectStream):
                        return false;
                    case nameof(IMediaSourceManager.GetStaticMediaSources):
                        return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo>
                        {
                            new() { Path = strmPath, Protocol = MediaProtocol.File }
                        };
                    default:
                        return null;
                }
            });
            using var manager = new StrmMediaSourceManagerDecorator(inner, NullLogger.Instance);

            Assert.Equal(first, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);

            File.WriteAllText(strmPath, second);
            Assert.Equal(second, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DecoratorRetriesStrmReadAfterTransientFailure()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-transient-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string target = Path.Combine(directory, "movie.mkv");
            File.WriteAllText(target, "target");
            File.WriteAllText(strmPath, target);

            var audio = new TestAudio { Id = Guid.NewGuid(), Path = strmPath };
            var inner = Proxy<IMediaSourceManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IMediaSourceManager.GetPathProtocol):
                        return MediaProtocol.File;
                    case nameof(IMediaSourceManager.SupportsDirectStream):
                        return false;
                    case nameof(IMediaSourceManager.GetStaticMediaSources):
                        return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo>
                        {
                            new() { Path = strmPath, Protocol = MediaProtocol.File }
                        };
                    default:
                        return null;
                }
            });
            using var manager = new StrmMediaSourceManagerDecorator(inner, NullLogger.Instance);

            var lastWriteTimeUtc = File.GetLastWriteTimeUtc(strmPath);
            long length = new FileInfo(strmPath).Length;

            // 元数据可读、内容读失败（共享冲突等瞬态错误）时解析为空，该空结果不得按 mtime+length 缓存
            using (new FileStream(strmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(strmPath, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);
            }

            // 文件恢复可读且 mtime/length 未变，仍应重新读盘得到真实目标
            Assert.Equal(lastWriteTimeUtc, File.GetLastWriteTimeUtc(strmPath));
            Assert.Equal(length, new FileInfo(strmPath).Length);
            Assert.Equal(target, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DecoratorRefreshesRemoteTargetAfterStrmChangeAndSyncsShortcut()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-remote-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "track.strm");
            string urlA = "https://old.example.invalid/music/song-a.mp3";
            string urlB = "https://new.example.invalid/music/song-b-updated.mp3";
            string urlC = "https://new.example.invalid/music/song-c-updated.mp3"; // 与 urlB 等长
            string localFile = Path.Combine(directory, "local.mp3");
            File.WriteAllText(localFile, "audio");
            File.WriteAllText(strmPath, urlA);

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                Streams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" } }
            };

            var inner = Proxy<IMediaSourceManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IMediaSourceManager.GetMediaStreams):
                        return (IReadOnlyList<MediaStream>)audio.Streams;
                    case nameof(IMediaSourceManager.GetPathProtocol):
                        return ((string)args[0]).StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? MediaProtocol.Http
                            : MediaProtocol.File;
                    case nameof(IMediaSourceManager.SupportsDirectStream):
                        return (MediaProtocol)args[1] == MediaProtocol.Http;
                    case nameof(IMediaSourceManager.GetStaticMediaSources):
                        return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo>
                        {
                            new() { Path = strmPath, Protocol = MediaProtocol.File }
                        };
                    case nameof(IMediaSourceManager.GetPlaybackMediaSources):
                        return Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new List<MediaSourceInfo>
                        {
                            new() { Path = strmPath, Protocol = MediaProtocol.File }
                        });
                    case nameof(IMediaSourceManager.GetMediaSource):
                        return Task.FromResult(new MediaSourceInfo { Path = strmPath, Protocol = MediaProtocol.File });
                    default:
                        return null;
                }
            });

            using var manager = new StrmMediaSourceManagerDecorator(inner, NullLogger.Instance);

            // 首次解析写入 ShortcutPath = urlA
            Assert.Equal(urlA, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);
            Assert.Equal(urlA, audio.ShortcutPath);
            Assert.True(audio.IsShortcut);

            // 远程链接更新后（即使 ShortcutPath 仍是旧地址），再次解析必须返回新地址并更新 ShortcutPath
            File.WriteAllText(strmPath, urlB);
            Assert.Equal(urlB, Assert.Single(manager.GetStaticMediaSources(audio, enablePathSubstitution: true)).Path);
            Assert.Equal(urlB, audio.ShortcutPath);

            // 即使同毫秒同长度替换远程链接，起播路径（GetPlaybackMediaSources / GetMediaSource）也必须读到最新地址
            File.WriteAllText(strmPath, urlC);
            var playback = Assert.Single(await manager.GetPlaybackMediaSources(audio, null, true, true, CancellationToken.None));
            Assert.Equal(urlC, playback.Path);
            Assert.Equal(urlC, audio.ShortcutPath);

            var singleSource = await manager.GetMediaSource(audio, "id", null, true, CancellationToken.None);
            Assert.Equal(urlC, singleSource.Path);

            // 目标改为本地文件时清除旧的远程 ShortcutPath
            File.WriteAllText(strmPath, localFile);
            var localSource = Assert.Single(await manager.GetPlaybackMediaSources(audio, null, true, true, CancellationToken.None));
            Assert.Equal(localFile, localSource.Path);
            Assert.Equal(MediaProtocol.File, localSource.Protocol);
            Assert.False(audio.IsShortcut);
            Assert.Null(audio.ShortcutPath);

            // .strm 清空后不得回退使用旧的 ShortcutPath
            audio.IsShortcut = true;
            audio.ShortcutPath = urlC;
            File.WriteAllText(strmPath, string.Empty);
            var emptySource = Assert.Single(await manager.GetPlaybackMediaSources(audio, null, true, true, CancellationToken.None));
            Assert.Equal(strmPath, emptySource.Path);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DecoratorRefreshesMovieStaticMediaSourceExpandedFromShortcutAndProtectsOtherSources()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-movie-static-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string oldUrl = "https://old.example.invalid/movies/a.mkv";
            string newUrl = "https://new.example.invalid/movies/b-updated.mkv";
            string otherVersionUrl = "https://other.example.invalid/movies/4k.mkv";
            string localFile = Path.Combine(directory, "local.mkv");
            File.WriteAllText(localFile, "video");
            File.WriteAllText(strmPath, newUrl);

            var movieId = Guid.NewGuid();
            var otherVersionId = Guid.NewGuid();
            var movie = new TestVideo
            {
                Id = movieId,
                Path = strmPath,
                IsShortcut = true,
                ShortcutPath = oldUrl
            };

            string returnedPrimaryPath = oldUrl;
            var inner = Proxy<IMediaSourceManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IMediaSourceManager.GetPathProtocol):
                        return ((string)args[0]).StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? MediaProtocol.Http
                            : MediaProtocol.File;
                    case nameof(IMediaSourceManager.SupportsDirectStream):
                        return (MediaProtocol)args[1] == MediaProtocol.Http;
                    case nameof(IMediaSourceManager.GetStaticMediaSources):
                        return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo>
                        {
                            new()
                            {
                                Id = movieId.ToString("N"),
                                Type = MediaSourceType.Default,
                                Path = returnedPrimaryPath,
                                Protocol = MediaProtocol.Http,
                                IsRemote = true,
                                SupportsDirectStream = true
                            },
                            new()
                            {
                                Id = otherVersionId.ToString("N"),
                                Type = MediaSourceType.Default,
                                Path = otherVersionUrl,
                                Protocol = MediaProtocol.Http,
                                IsRemote = true,
                                SupportsDirectStream = true
                            },
                            new()
                            {
                                Id = movieId.ToString("N"),
                                Type = MediaSourceType.Default,
                                LiveStreamId = "live-1",
                                Path = oldUrl,
                                Protocol = MediaProtocol.Http,
                                IsRemote = true
                            }
                        };
                    default:
                        return null;
                }
            });

            using var manager = new StrmMediaSourceManagerDecorator(inner, NullLogger.Instance);

            // 1. 电影静态源已被 Jellyfin 展开为旧 ShortcutPath，应刷新为新远程地址且不误改其他版本与直播源
            var sources = manager.GetStaticMediaSources(movie, enablePathSubstitution: true);
            Assert.Equal(newUrl, sources[0].Path);
            Assert.Equal(MediaProtocol.Http, sources[0].Protocol);
            Assert.True(sources[0].IsRemote);
            Assert.Equal(newUrl, movie.ShortcutPath);
            Assert.Equal(otherVersionUrl, sources[1].Path);
            Assert.Equal(oldUrl, sources[2].Path);

            // 2. 电影 .strm 清空后，即使 Jellyfin 返回了旧 ShortcutPath，静态源也不能返回失效旧地址
            returnedPrimaryPath = newUrl;
            movie.IsShortcut = true;
            movie.ShortcutPath = newUrl;
            File.WriteAllText(strmPath, string.Empty);
            var afterEmpty = manager.GetStaticMediaSources(movie, enablePathSubstitution: true);
            Assert.Equal(strmPath, afterEmpty[0].Path);
            Assert.Equal(MediaProtocol.File, afterEmpty[0].Protocol);
            Assert.False(afterEmpty[0].IsRemote);
            Assert.False(afterEmpty[0].SupportsDirectStream);
            Assert.False(movie.IsShortcut);
            Assert.Null(movie.ShortcutPath);
            Assert.Equal(otherVersionUrl, afterEmpty[1].Path);

            // 3. 电影 .strm 改为本地文件后，静态源切回本地协议并清除 ShortcutPath
            returnedPrimaryPath = newUrl;
            movie.IsShortcut = true;
            movie.ShortcutPath = newUrl;
            File.WriteAllText(strmPath, localFile);
            var afterLocal = manager.GetStaticMediaSources(movie, enablePathSubstitution: true);
            Assert.Equal(localFile, afterLocal[0].Path);
            Assert.Equal(MediaProtocol.File, afterLocal[0].Protocol);
            Assert.False(afterLocal[0].IsRemote);
            Assert.False(movie.IsShortcut);
            Assert.Null(movie.ShortcutPath);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ExtractionReadsLatestExternalStreamsAfterProbeBeforeSaving()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-probe-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            string subtitlePath = Path.Combine(directory, "movie.zh.srt");
            File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");
            var item = new TestVideo
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                Streams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" } }
            };
            var encoder = Proxy<IMediaEncoder>((method, args) =>
            {
                item.Streams.Add(new MediaStream
                {
                    Index = 1,
                    Type = MediaStreamType.Subtitle,
                    IsExternal = true,
                    Path = subtitlePath
                });
                return Task.FromResult(new MediaInfo
                {
                    MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" } }
                });
            });
            List<MediaStream> saved = null;
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                saved = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                item.Streams = saved;
                return null;
            });
            var library = Proxy<ILibraryManager>((method, args) => null);
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: false, ignoreCache: false);

            await task.ExtractSingleItemAsync(item, CancellationToken.None);

            Assert.True(item.StreamReads >= 2);
            Assert.Contains(saved, stream => stream.IsExternal && stream.Path == subtitlePath);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ExtractionAbortsProbeSaveWhenLatestStreamReadFails()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-probe-readfail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");
            var item = new TestVideo
            {
                Id = Guid.NewGuid(),
                Path = strmPath,
                Size = 1000,
                Container = "mkv",
                FailStreamReadAt = 2,
                Streams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" } }
            };
            var encoder = Proxy<IMediaEncoder>((method, args) => Task.FromResult(new MediaInfo
            {
                Size = 9999,
                Container = "mp4",
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" } }
            }));
            int repositorySaves = 0;
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                {
                    repositorySaves++;
                }

                return null;
            });
            var library = Proxy<ILibraryManager>((method, args) => null);
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: false, ignoreCache: false);

            await task.ExtractSingleItemAsync(item, CancellationToken.None);

            Assert.True(item.StreamReads >= 2);
            Assert.Equal(0, repositorySaves);
            Assert.Equal(0, item.Saves);
            Assert.Equal(1000L, item.Size);
            Assert.Equal("mkv", item.Container);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SavingAndProbingAbortWhenExistingMediaStreamReadFails()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-readfail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "movie.strm");
            File.WriteAllText(strmPath, "https://example.invalid/movie.mkv");

            var item = new FailingReadVideo
            {
                Id = Guid.NewGuid(),
                Name = "Movie",
                Path = strmPath,
                Size = 1000,
                Container = "mkv"
            };
            int repositorySaves = 0;
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                {
                    repositorySaves++;
                }

                return null;
            });
            var encoder = Proxy<IMediaEncoder>((method, args) => Task.FromResult(new MediaInfo
            {
                Size = 9999,
                Container = "mp4",
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" } }
            }));
            var service = new StrmMediaInfoService(null, encoder, repository, NullLogger.Instance);

            Assert.False(service.TryGetItemMediaStreams(item, out var readStreams));
            Assert.Null(readStreams);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.SaveMediaStreamsAsync(
                    item,
                    new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" } },
                    CancellationToken.None));
            Assert.Equal(0, repositorySaves);
            Assert.Equal(0, item.Saves);

            var probeResult = await service.ProbeMediaStreamsAsync(item, CancellationToken.None);
            Assert.False(probeResult.Success);
            Assert.Equal(0, repositorySaves);
            Assert.Equal(0, item.Saves);
            Assert.Equal(1000L, item.Size);
            Assert.Equal("mkv", item.Container);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DeletedOrReplacedLocalLyricsAreDetectedAndSynchronized()
    {
        string directory = Path.Combine(Path.GetTempPath(), "strmtool-lyric-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string strmPath = Path.Combine(directory, "song.strm");
            string lrcPath = Path.Combine(directory, "song.lrc");
            string elrcPath = Path.Combine(directory, "song.elrc");
            File.WriteAllText(strmPath, "https://example.invalid/music/song.mp3");
            File.WriteAllText(lrcPath, "[00:00.00]old");

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Name = "song",
                Path = strmPath,
                Album = "Album",
                Artists = new[] { "Artist" },
                AlbumArtists = new[] { "Artist" },
                HasLyrics = true,
                LyricFiles = new[] { lrcPath },
                Streams = new List<MediaStream>
                {
                    new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" },
                    new() { Index = 1, Type = MediaStreamType.Lyric, Path = lrcPath }
                }
            };

            var cache = new MediaInfoCache(NullLogger.Instance);
            Assert.True(await cache.SaveFullCacheAsync(
                strmPath,
                audio.Streams,
                new MediaInfoCacheData
                {
                    Size = 5000000,
                    RunTimeTicks = 1800000000,
                    Container = "mp3",
                    AudioTagsProbed = true,
                    Album = "Album",
                    Artists = new List<string> { "Artist" },
                    AlbumArtists = new List<string> { "Artist" }
                }));

            // 初始状态与磁盘一致，无需同步
            Assert.False(StrmMediaInfoService.HasMissingLocalLyrics(audio, audio.Streams));

            // 删除 .lrc 后，必须检测到陈旧歌词需要清理
            File.Delete(lrcPath);
            Assert.True(StrmMediaInfoService.HasMissingLocalLyrics(audio, audio.Streams));

            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                if (method.Name == nameof(IMediaStreamRepository.SaveMediaStreams))
                {
                    audio.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                }

                return null;
            });
            var library = Proxy<ILibraryManager>((method, args) => method.Name switch
            {
                nameof(ILibraryManager.GetItemList) => new List<BaseItem> { audio },
                nameof(ILibraryManager.GetItemById) => audio,
                _ => null
            });
            var encoder = Proxy<IMediaEncoder>((method, args) => throw new InvalidOperationException("Should not probe when cache is valid"));

            using var extractTask = new ExtractHarness(library, encoder, repository, cacheEnabled: true, ignoreCache: false, ignoreExisting: false);
            await extractTask.ExtractSingleItemAsync(audio, CancellationToken.None);

            Assert.DoesNotContain(audio.Streams, s => s.Type == MediaStreamType.Lyric);
            Assert.False(audio.HasLyrics);
            Assert.Empty(audio.LyricFiles);
            Assert.False(StrmMediaInfoService.HasMissingLocalLyrics(audio, audio.Streams));

            // 替换为 .elrc 后，必须检测到新歌词并同步到流与属性
            File.WriteAllText(elrcPath, "[00:00.00]new");
            Assert.True(StrmMediaInfoService.HasMissingLocalLyrics(audio, audio.Streams));

            await extractTask.ExtractSingleItemAsync(audio, CancellationToken.None);
            var syncedLyric = Assert.Single(audio.Streams, s => s.Type == MediaStreamType.Lyric);
            Assert.Equal(elrcPath, syncedLyric.Path);
            Assert.True(audio.HasLyrics);
            Assert.Equal(new[] { elrcPath }, audio.LyricFiles);
            Assert.False(StrmMediaInfoService.HasMissingLocalLyrics(audio, audio.Streams));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void LibraryQueryIncludesMusicVideos()
    {
        var video = new TestVideo { Path = "/music/clip.strm" };
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            var query = (InternalItemsQuery)args[0];
            return query.IncludeItemTypes.Contains(BaseItemKind.MusicVideo) ? new List<BaseItem> { video } : new List<BaseItem>();
        });
        var service = new StrmMediaInfoService(library, null, null, NullLogger.Instance);
        Assert.Same(video, Assert.Single(service.GetAllStrmItems(CancellationToken.None)));
    }

    [Fact]
    public async Task AudioProbeExtractsTagsSyncsParentAlbumAndUpgradesLegacyCache()
    {
        string rootDir = Path.Combine(Path.GetTempPath(), "strmtool-audio-tags-" + Guid.NewGuid().ToString("N"));
        string artistDir = Path.Combine(rootDir, "卓依婷");
        string albumDir = Path.Combine(artistDir, "皇牌影视金曲1");
        Directory.CreateDirectory(albumDir);
        try
        {
            string strmPath = Path.Combine(albumDir, "卓依婷 - 婉君.strm");
            File.WriteAllText(strmPath, "https://example.invalid/music/wanjun.mp3");

            var artistEntity = new MusicArtist { Id = Guid.NewGuid(), Name = "卓依婷", Path = artistDir };
            var albumEntity = new TestMusicAlbum
            {
                Id = Guid.NewGuid(),
                ParentId = artistEntity.Id,
                Name = "皇牌影视金曲1",
                Path = albumDir
            };
            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                ParentId = albumEntity.Id,
                Name = "卓依婷 - 婉君",
                Path = strmPath,
                Streams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" } }
            };

            // 先写入一份旧版缓存（无 audioTagsProbed 和艺术家字段）
            var cache = new MediaInfoCache(NullLogger.Instance);
            await cache.SaveFullCacheAsync(strmPath, audio.Streams, new MediaInfoCacheData { Size = 10312071, RunTimeTicks = 2549812250, Container = "mp3", TotalBitrate = 323539 });

            int probeCalls = 0;
            var mediaInfo = new MediaInfo
            {
                Name = "婉君",
                Album = "皇牌影视金曲1",
                Artists = new[] { "卓依婷" },
                AlbumArtists = new[] { "卓依婷" },
                IndexNumber = 3,
                ProductionYear = 2010,
                Genres = new[] { "Blues" },
                Size = 10312071,
                RunTimeTicks = 2549812250,
                Container = "mp3",
                Bitrate = 323539,
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" } }
            };

            var peopleByItem = new Dictionary<Guid, List<PersonInfo>>();
            var itemsById = new Dictionary<Guid, BaseItem>
            {
                [artistEntity.Id] = artistEntity,
                [albumEntity.Id] = albumEntity,
                [audio.Id] = audio
            };

            var encoder = Proxy<IMediaEncoder>((method, args) =>
            {
                probeCalls++;
                return Task.FromResult(mediaInfo);
            });
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                audio.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                return null;
            });
            var library = Proxy<ILibraryManager>((method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(ILibraryManager.GetItemById):
                        return itemsById.TryGetValue((Guid)args[0], out var found) ? found : null;
                    case nameof(ILibraryManager.GetPeople):
                        return (IReadOnlyList<PersonInfo>)new List<PersonInfo>();
                    case nameof(ILibraryManager.UpdatePeople):
                        peopleByItem[((BaseItem)args[0]).Id] = ((List<PersonInfo>)args[1]).ToList();
                        return null;
                    case nameof(ILibraryManager.GetArtist):
                        return artistEntity;
                    default:
                        return null;
                }
            });

            // 即使 ForceRefreshIgnoreExisting=false 且已有旧版缓存与音频流，因缺失艺术家且旧缓存未探测过音频标签，应自动探测并升级缓存
            using var task = new ExtractHarness(library, encoder, repository, cacheEnabled: true, ignoreCache: false, ignoreExisting: false);
            await task.ExtractSingleItemAsync(audio, CancellationToken.None);

            Assert.Equal(1, probeCalls);
            Assert.Equal("婉君", audio.Name);
            Assert.Equal("皇牌影视金曲1", audio.Album);
            Assert.Equal(new[] { "卓依婷" }, audio.Artists);
            Assert.Equal(new[] { "卓依婷" }, audio.AlbumArtists);
            Assert.Equal(3, audio.IndexNumber);
            Assert.Equal(2010, audio.ProductionYear);
            Assert.Equal(new[] { "Blues" }, audio.Genres);

            // 父级专辑应自动同步 AlbumArtists / Artists / 年份 / 流派 / People
            Assert.Equal(new[] { "卓依婷" }, albumEntity.AlbumArtists);
            Assert.Equal(new[] { "卓依婷" }, albumEntity.Artists);
            Assert.Equal(2010, albumEntity.ProductionYear);
            Assert.Equal(new[] { "Blues" }, albumEntity.Genres);
            Assert.Equal(1, albumEntity.Saves);
            Assert.True(peopleByItem.ContainsKey(audio.Id));
            Assert.True(peopleByItem.ContainsKey(albumEntity.Id));

            // 缓存已升级包含音频标签，再次调用 ExtractSingleItemAsync 应直接跳过，不重复探测
            Assert.True(cache.TryGetFullCache(strmPath, out var upgradedCache));
            Assert.True(upgradedCache.AudioTagsProbed);
            Assert.Equal("婉君", upgradedCache.Title);
            Assert.Equal("皇牌影视金曲1", upgradedCache.Album);
            Assert.Equal(new[] { "卓依婷" }, upgradedCache.Artists);
            Assert.Equal(new[] { "卓依婷" }, upgradedCache.AlbumArtists);

            await task.ExtractSingleItemAsync(audio, CancellationToken.None);
            Assert.Equal(1, probeCalls);

            // 模拟 Jellyfin 重置音频元数据回默认值，测试从缓存恢复
            audio.Name = "卓依婷 - 婉君";
            audio.Album = null;
            audio.Artists = Array.Empty<string>();
            audio.AlbumArtists = Array.Empty<string>();
            audio.IndexNumber = null;
            audio.ProductionYear = null;
            audio.Genres = Array.Empty<string>();

            Assert.True(StrmMediaInfoService.NeedsRestore(audio, upgradedCache, library));
            Assert.True(StrmMediaInfoService.TryRestoreMetadataFromCache(audio, upgradedCache, library));
            Assert.Equal("婉君", audio.Name);
            Assert.Equal("皇牌影视金曲1", audio.Album);
            Assert.Equal(new[] { "卓依婷" }, audio.Artists);
            Assert.Equal(new[] { "卓依婷" }, audio.AlbumArtists);
            Assert.Equal(3, audio.IndexNumber);
            Assert.Equal(2010, audio.ProductionYear);
            Assert.Equal(new[] { "Blues" }, audio.Genres);
            Assert.False(StrmMediaInfoService.NeedsRestore(audio, upgradedCache, library));
        }
        finally
        {
            Directory.Delete(rootDir, true);
        }
    }

    [Fact]
    public async Task AudioProbeFallsBackToFolderStructureWhenEmbeddedTagsMissing()
    {
        string rootDir = Path.Combine(Path.GetTempPath(), "strmtool-audio-fallback-" + Guid.NewGuid().ToString("N"));
        string artistDir = Path.Combine(rootDir, "卓依婷");
        string albumDir = Path.Combine(artistDir, "好春天");
        Directory.CreateDirectory(albumDir);
        try
        {
            string strmPath = Path.Combine(albumDir, "05 - 卓依婷 - 恭喜发财.strm");
            File.WriteAllText(strmPath, "https://example.invalid/music/gongxi.mp3");

            var audio = new TestAudio
            {
                Id = Guid.NewGuid(),
                Name = "05 - 卓依婷 - 恭喜发财",
                Path = strmPath
            };

            // 远程探测仅返回流信息，无任何内嵌标签
            var mediaInfo = new MediaInfo
            {
                Size = 8000000,
                RunTimeTicks = 2000000000,
                Container = "mp3",
                Bitrate = 320000,
                MediaStreams = new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Audio, Codec = "mp3" } }
            };

            var encoder = Proxy<IMediaEncoder>((method, args) => Task.FromResult(mediaInfo));
            var repository = Proxy<IMediaStreamRepository>((method, args) =>
            {
                audio.Streams = ((IReadOnlyList<MediaStream>)args[1]).ToList();
                return null;
            });
            var service = new StrmMediaInfoService(null, encoder, repository, NullLogger.Instance);

            var result = await service.ProbeMediaStreamsAsync(audio, CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("恭喜发财", audio.Name);
            Assert.Equal("好春天", audio.Album);
            Assert.Equal(new[] { "卓依婷" }, audio.Artists);
            Assert.Equal(new[] { "卓依婷" }, audio.AlbumArtists);
            Assert.Equal(5, audio.IndexNumber);
        }
        finally
        {
            Directory.Delete(rootDir, true);
        }
    }

    [Fact]
    public async Task SyncAudioRelationshipsPreservesExistingNonArtistPeopleAndReportsChangesIdempotently()
    {
        var audio = new TestAudio
        {
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Name = "婉君",
            Album = "皇牌影视金曲1",
            Artists = new[] { "卓依婷" },
            AlbumArtists = new[] { "卓依婷" }
        };

        var storedPeople = new List<PersonInfo>
        {
            new() { Name = "左宏元", Type = PersonKind.Composer },
            new() { Name = "琼瑶", Type = PersonKind.Lyricist }
        };

        int updatePeopleCalls = 0;
        int getItemByIdCalls = 0;
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ILibraryManager.GetPeople):
                    return (IReadOnlyList<PersonInfo>)storedPeople.ToList();
                case nameof(ILibraryManager.UpdatePeople):
                    updatePeopleCalls++;
                    storedPeople = ((List<PersonInfo>)args[1]).ToList();
                    return null;
                case nameof(ILibraryManager.GetItemById):
                    getItemByIdCalls++;
                    return null;
                default:
                    return null;
            }
        });

        // 轻量筛选 checkParentAlbum=false 时，若单曲自身 Album/Artists/AlbumArtists 已完整，不查询父链
        Assert.False(StrmMediaInfoService.HasMissingAudioMetadata(audio, library, checkParentAlbum: false));
        Assert.Equal(0, getItemByIdCalls);

        // 首次同步：即使无父级专辑，单曲 People 新增了 Artist/AlbumArtist 时也应返回 true，并保留原有的 Composer/Lyricist
        Assert.True(await StrmMediaInfoService.SyncAudioRelationshipsStaticAsync(audio, library, CancellationToken.None));
        Assert.Equal(1, updatePeopleCalls);
        Assert.Contains(storedPeople, p => p.Name == "左宏元" && p.Type == PersonKind.Composer);
        Assert.Contains(storedPeople, p => p.Name == "琼瑶" && p.Type == PersonKind.Lyricist);
        Assert.Contains(storedPeople, p => p.Name == "卓依婷" && p.Type == PersonKind.AlbumArtist);
        Assert.Contains(storedPeople, p => p.Name == "卓依婷" && p.Type == PersonKind.Artist);

        // 二次同步：人员已完整，不应重复调用 UpdatePeople 且返回 false
        Assert.False(await StrmMediaInfoService.SyncAudioRelationshipsStaticAsync(audio, library, CancellationToken.None));
        Assert.Equal(1, updatePeopleCalls);

        // PopulateProbeResult 在 mediaInfo == null 时不应将 AudioTagsProbed 置为 true
        var probeResult = new MediaProbeResult();
        var helperType = typeof(StrmMediaInfoService).Assembly.GetType("StrmTool.AudioMetadataHelper", throwOnError: true);
        var populateMethod = helperType.GetMethod("PopulateProbeResult", BindingFlags.Public | BindingFlags.Static);
        populateMethod.Invoke(null, new object[] { audio, null, probeResult, null, null });
        Assert.Null(probeResult.AudioTagsProbed);
    }

    private static T Proxy<T>(Func<MethodInfo, object[], object> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, TestProxy>();
        ((TestProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class TestProxy : DispatchProxy
    {
        public Func<MethodInfo, object[], object> Handler { get; set; }
        protected override object Invoke(MethodInfo method, object[] args) => Handler(method, args);
    }

    private sealed class TestVideo : Video, IHasMediaSources
    {
        public List<MediaStream> Streams { get; set; } = new();
        public int Saves { get; private set; }
        public int StreamReads { get; private set; }
        public int FailStreamReadAt { get; set; }
        IReadOnlyList<MediaStream> IHasMediaSources.GetMediaStreams()
        {
            StreamReads++;
            if (StreamReads == FailStreamReadAt)
            {
                throw new IOException("simulated DB read failure");
            }

            return Streams;
        }
        public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Saves++;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingReadVideo : Video, IHasMediaSources
    {
        public int Saves { get; private set; }
        IReadOnlyList<MediaStream> IHasMediaSources.GetMediaStreams() => throw new IOException("simulated DB read failure");
        public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
        {
            Saves++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestAudio : Audio, IHasMediaSources
    {
        public List<MediaStream> Streams { get; set; } = new();
        public int Saves { get; private set; }
        IReadOnlyList<MediaStream> IHasMediaSources.GetMediaStreams() => Streams;
        public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Saves++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestMusicAlbum : MusicAlbum
    {
        public int Saves { get; private set; }
        public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Saves++;
            return Task.CompletedTask;
        }
    }

    private sealed class ExtractHarness : ExtractTask
    {
        public ExtractHarness(
            ILibraryManager library,
            IMediaEncoder encoder,
            IMediaStreamRepository repository,
            bool cacheEnabled,
            bool ignoreCache,
            bool ignoreExisting = true)
            : base(library, encoder, repository, NullLogger<ExtractTask>.Instance)
        {
            _config = new PluginConfiguration
            {
                EnableAutoExtract = false,
                EnableMediaInfoCache = cacheEnabled,
                ForceRefreshIgnoreCache = ignoreCache,
                ForceRefreshIgnoreExisting = ignoreExisting,
                RefreshDelayMs = 0
            };
        }
    }
}

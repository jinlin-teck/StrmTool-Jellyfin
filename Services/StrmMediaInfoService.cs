using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Microsoft.Extensions.Logging;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace StrmTool
{
    /// <summary>
    /// STRM 媒体流相关共享服务：扫描、读取媒体流、探测远程媒体并写入数据库。
    /// 音频标签与歌词的具体实现分别位于 <see cref="AudioMetadataHelper"/> 与 <see cref="LocalLyricLocator"/>，
    /// 路径工具位于 <see cref="StrmPathHelper"/>；本类对外保留稳定的公共静态外观。
    /// </summary>
    public class StrmMediaInfoService
    {
        // STRM 文件扩展名常量
        public const string StrmFileExtension = ".strm";

        /// <summary>
        /// 检查路径是否是 strm 文件
        /// </summary>
        public static bool IsStrmFile(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   path.EndsWith(StrmFileExtension, StringComparison.OrdinalIgnoreCase);
        }

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IMediaEncoder _mediaEncoder;
        private readonly IMediaStreamRepository _mediaStreamRepository;
        private readonly StrmLibraryQueryService _libraryQuery;

        public StrmMediaInfoService(
            ILibraryManager libraryManager,
            IMediaEncoder mediaEncoder,
            IMediaStreamRepository mediaStreamRepository,
            ILogger logger)
        {
            _libraryManager = libraryManager;
            _mediaEncoder = mediaEncoder;
            _mediaStreamRepository = mediaStreamRepository;
            _logger = logger;
            _libraryQuery = new StrmLibraryQueryService(libraryManager, logger);
        }

        /// <summary>
        /// 获取库中所有的 strm 文件（去重）
        /// </summary>
        /// <param name="cancellationToken">取消令牌（库查询本身不支持取消，在查询前后检查）</param>
        /// <returns>所有 strm 文件对应的库条目列表，永不为 null</returns>
        public List<BaseItem> GetAllStrmItems(CancellationToken cancellationToken)
        {
            return _libraryQuery.GetAllStrmItems(cancellationToken);
        }

        /// <summary>
        /// 获取库条目的媒体流信息
        /// </summary>
        /// <param name="item">库条目对象</param>
        /// <returns>媒体流列表，若无法获取则返回空列表</returns>
        public List<MediaStream> GetItemMediaStreams(BaseItem item)
        {
            return _libraryQuery.GetItemMediaStreams(item);
        }

        /// <summary>
        /// 尝试获取库条目的媒体流信息，区分"读取成功但无流"与"读取失败"。
        /// </summary>
        public bool TryGetItemMediaStreams(BaseItem item, out List<MediaStream> streams)
        {
            return _libraryQuery.TryGetItemMediaStreams(item, out streams);
        }

        /// <summary>
        /// 检查媒体流集合是否包含该条目类型所需的核心（非外挂）音视频流，
        /// 防止仅含字幕/封面/外置音轨等异常流被误判为完整媒体信息或覆盖正常内封流。
        /// </summary>
        public static bool HasUsableMediaStreamsForItem(BaseItem item, IReadOnlyList<MediaStream> streams)
        {
            if (streams == null || streams.Count == 0)
            {
                return false;
            }

            if (item is Audio || item?.MediaType == MediaType.Audio)
            {
                return streams.Any(s => IsPrimaryMediaStream(s) && s.Type == MediaStreamType.Audio);
            }

            if (item is Video || item?.MediaType == MediaType.Video)
            {
                return streams.Any(s => IsPrimaryMediaStream(s) && s.Type == MediaStreamType.Video);
            }

            return streams.Any(s => IsPrimaryMediaStream(s) &&
                                    (s.Type == MediaStreamType.Video || s.Type == MediaStreamType.Audio));
        }

        private static bool IsPrimaryMediaStream(MediaStream stream)
        {
            return stream != null && !stream.IsExternal;
        }

        /// <summary>
        /// 保存库条目的媒体流信息
        /// </summary>
        /// <param name="item">库条目</param>
        /// <param name="mediaStreams">要保存的媒体流列表</param>
        /// <param name="cancellationToken">取消令牌</param>
        public async Task<List<MediaStream>> SaveMediaStreamsAsync(
            BaseItem item, List<MediaStream> mediaStreams, CancellationToken cancellationToken)
        {
            var (saved, _) = await MergeAndSaveMediaStreamsAsync(item, mediaStreams, existingStreams: null, cancellationToken).ConfigureAwait(false);
            return saved;
        }

        /// <summary>
        /// 保存库条目的媒体流信息，复用调用方已读取的现有媒体流快照，避免重复查询数据库导致状态不一致。
        /// </summary>
        internal async Task<List<MediaStream>> SaveMediaStreamsAsync(
            BaseItem item,
            List<MediaStream> mediaStreams,
            List<MediaStream> existingStreams,
            CancellationToken cancellationToken)
        {
            var (saved, _) = await MergeAndSaveMediaStreamsAsync(item, mediaStreams, existingStreams, cancellationToken).ConfigureAwait(false);
            return saved;
        }

        private async Task<(List<MediaStream> Saved, List<MediaStream> Unfiltered)> MergeAndSaveMediaStreamsAsync(
            BaseItem item, List<MediaStream> mediaStreams, List<MediaStream> existingStreams, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (existingStreams == null && !_libraryQuery.TryGetItemMediaStreams(item, out existingStreams))
            {
                throw new InvalidOperationException(
                    $"Failed to read existing media streams for '{item?.Name ?? item?.Path}'; aborting save to preserve external streams.");
            }

            var merged = MergeExternalStreams(mediaStreams, existingStreams);
            if (item is Audio audio)
            {
                LocalLyricLocator.PrepareAudioLyrics(audio, merged, _logger);
            }

            var streams = item is Video && IsStrmFile(item.Path) ? ApplyEmbeddedSubtitlePolicy(item, merged) : merged;
            _mediaStreamRepository.SaveMediaStreams(item.Id, streams, cancellationToken);
            if (item is Audio lyricAudio)
            {
                LocalLyricLocator.ApplyAudioLyricMetadata(lyricAudio, merged, _logger);
            }

            if (item is Video video)
            {
                video.DefaultVideoStreamIndex = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.Index;
                video.HasSubtitles = streams.Any(s => s.Type == MediaStreamType.Subtitle);
            }

            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
            if (item is Audio savedAudio)
            {
                await SyncAudioRelationshipsAsync(savedAudio, cancellationToken).ConfigureAwait(false);
            }

            return (streams, merged);
        }

        private List<MediaStream> ApplyEmbeddedSubtitlePolicy(BaseItem item, List<MediaStream> streams)
        {
            var policy = _libraryManager?.GetLibraryOptions(item)?.AllowEmbeddedSubtitles;
            if (policy is not (EmbeddedSubtitleOptions.AllowNone or EmbeddedSubtitleOptions.AllowText or EmbeddedSubtitleOptions.AllowImage))
            {
                return streams;
            }

            // Keep the merged streams and their indices available for reuse under another library policy.
            return streams.Where(stream => stream.Type != MediaStreamType.Subtitle || stream.IsExternal ||
                (policy == EmbeddedSubtitleOptions.AllowText && stream.IsTextSubtitleStream) ||
                (policy == EmbeddedSubtitleOptions.AllowImage && !stream.IsTextSubtitleStream)).ToList();
        }

        private static bool IsExternalOrLyricStream(MediaStream stream)
        {
            return stream.IsExternal ||
                   (stream.Type == MediaStreamType.Lyric && !string.IsNullOrWhiteSpace(stream.Path));
        }

        // Repository writes replace the entire stream set. Keep discovered external streams,
        // preferring the current library entry over an older cache entry for the same path.
        // Clone first: assigning external indices must not mutate shared library/cache objects.
        private static List<MediaStream> MergeExternalStreams(
            IEnumerable<MediaStream> incoming, IEnumerable<MediaStream> existing)
        {
            var incomingList = incoming.ToList();
            var external = existing.Where(IsExternalOrLyricStream)
                .Concat(incomingList.Where(IsExternalOrLyricStream));
            var selected = incomingList.Where(s => !IsExternalOrLyricStream(s)).ToList();
            var seenPaths = new HashSet<(MediaStreamType, string)>();
            foreach (var stream in external)
            {
                // Pathless streams cannot be safely deduplicated by filename.
                var pathKey = NormalizeStreamPathKey(stream.Path);
                if (pathKey == null || seenPaths.Add((stream.Type, pathKey)))
                    selected.Add(stream);
            }

            var result = JsonSerializer.Deserialize<List<MediaStream>>(JsonSerializer.Serialize(selected));
            int nextIndex = result.Where(s => !IsExternalOrLyricStream(s)).Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1;
            foreach (var stream in result.Where(IsExternalOrLyricStream))
                stream.Index = nextIndex++;
            return result;
        }

        private static string NormalizeStreamPathKey(string path)
        {
            if (path == null)
            {
                return null;
            }

            if (path.Contains("://", StringComparison.Ordinal) &&
                Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                // URL 的 scheme/host 不区分大小写，路径与查询串保持原样
                return uri.Scheme.ToLowerInvariant() + "://" + uri.Authority.ToLowerInvariant() +
                       uri.PathAndQuery + uri.Fragment;
            }

            return OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        }

        private static void ApplyProbeMetadata(BaseItem item, MediaProbeResult result)
        {
            item.Size = result.Size > 0 ? result.Size : null;
            item.RunTimeTicks = result.RunTimeTicks;
            item.Container = result.Container;
            item.Width = result.Width;
            item.Height = result.Height;
            item.TotalBitrate = result.TotalBitrate > 0 ? result.TotalBitrate : null;
            StrmRestorePolicy.TryApplyTargetShortcut(item, result.TargetPath);

            if (item is Audio audio)
            {
                AudioMetadataHelper.ApplyProbeMetadata(audio, result);
            }
        }

        /// <summary>
        /// 探测媒体流并返回完整结果（包含元数据）
        /// </summary>
        public async Task<MediaProbeResult> ProbeMediaStreamsAsync(BaseItem item, CancellationToken cancellationToken)
        {
            var fileName = Path.GetFileNameWithoutExtension(item.Path);
            var result = new MediaProbeResult();

            try
            {
                var strmContent = ReadStrmTargetPath(item.Path, _logger);
                if (string.IsNullOrWhiteSpace(strmContent))
                {
                    _logger.LogWarning("STRM file is empty or unreadable: {Path}", item.Path);
                    return result;
                }

                var isAudio = item.MediaType == MediaType.Audio;
                var mediaInfo = await _mediaEncoder.GetMediaInfo(
                    new MediaInfoRequest
                    {
                        MediaSource = new MediaSourceInfo
                        {
                            Path = strmContent,
                            Protocol = StrmPathHelper.GetProtocolFromPath(strmContent),
                        },
                        MediaType = isAudio ? DlnaProfileType.Audio : DlnaProfileType.Video,
                        ExtractChapters = false,
                    },
                    cancellationToken).ConfigureAwait(false);

                if (mediaInfo?.MediaStreams != null && HasUsableMediaStreamsForItem(item, mediaInfo.MediaStreams))
                {
                    if (!_libraryQuery.TryGetItemMediaStreams(item, out var existingStreams))
                    {
                        _logger.LogWarning("Aborting probe save for {Name}: failed to read existing media streams", fileName);
                        return new MediaProbeResult();
                    }

                    // 填充返回结果（包含需要的元数据，供缓存使用）
                    result.MediaStreams = mediaInfo.MediaStreams.ToList();
                    result.Size = mediaInfo.Size.GetValueOrDefault();
                    result.RunTimeTicks = mediaInfo.RunTimeTicks;
                    result.Container = mediaInfo.Container;
                    result.TargetPath = strmContent;
                    result.TotalBitrate = (int)Math.Min(int.MaxValue, mediaInfo.Bitrate.GetValueOrDefault());

                    var highestVideoStream = GetHighestResolutionVideoStream(result.MediaStreams);
                    if (highestVideoStream != null)
                    {
                        result.Width = highestVideoStream.Width.GetValueOrDefault();
                        result.Height = highestVideoStream.Height.GetValueOrDefault();
                    }

                    if (item is Audio audioItem)
                    {
                        AudioMetadataHelper.PopulateProbeResult(audioItem, mediaInfo, result, _libraryManager, _logger);
                    }

                    // A fresh probe is authoritative even when cache reads/writes are disabled.
                    ApplyProbeMetadata(item, result);
                    var (saved, unfiltered) = await MergeAndSaveMediaStreamsAsync(item, result.MediaStreams, existingStreams, cancellationToken).ConfigureAwait(false);
                    result.MediaStreams = unfiltered;

                    _logger.LogDebug("Successfully saved {Count} media streams and metadata for {Name}",
                        saved.Count, fileName);
                    return result;
                }

                _logger.LogDebug("No media streams found for {Name}", fileName);
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 取消不属于错误：向上传播，由调用方统一处理
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error probing STRM content for {Name}", fileName);
                return new MediaProbeResult();
            }
        }

        /// <summary>
        /// 从媒体流列表中获取最高分辨率的视频流
        /// </summary>
        public static MediaStream GetHighestResolutionVideoStream(IEnumerable<MediaStream> streams)
        {
            if (streams == null)
            {
                return null;
            }

            return streams
                .Where(s => s.Type == MediaStreamType.Video && s.Width.HasValue && s.Height.HasValue)
                .OrderByDescending(s => (long)s.Width.Value * s.Height.Value)
                .FirstOrDefault();
        }

        /// <summary>
        /// 判断缓存元数据是否需要恢复（具体规则见 <see cref="StrmRestorePolicy"/>）。
        /// </summary>
        public static bool NeedsRestore(BaseItem item, MediaInfoCacheData cacheData, ILibraryManager libraryManager = null)
        {
            return StrmRestorePolicy.NeedsRestore(item, cacheData, libraryManager);
        }

        /// <summary>
        /// 判断条目尺寸是否被重置为 strm 文件本身大小（不足缓存值的 1/10）
        /// </summary>
        public static bool IsSizeReset(BaseItem item, MediaInfoCacheData cacheData)
        {
            return StrmRestorePolicy.IsSizeReset(item, cacheData);
        }

        /// <summary>
        /// 从缓存恢复条目的元数据字段（仅恢复仍缺失的字段），返回是否有修改。
        /// 不执行写库，由调用方决定持久化方式。
        /// </summary>
        public static bool TryRestoreMetadataFromCache(BaseItem item, MediaInfoCacheData cacheData, ILibraryManager libraryManager = null)
        {
            return StrmRestorePolicy.TryRestoreMetadataFromCache(item, cacheData, libraryManager);
        }

        public static bool HasMissingAudioMetadata(
            BaseItem item, ILibraryManager libraryManager = null, bool checkParentAlbum = true)
        {
            return AudioMetadataHelper.HasMissingAudioMetadata(item, libraryManager, checkParentAlbum);
        }

        public Task<bool> SyncAudioRelationshipsAsync(BaseItem item, CancellationToken cancellationToken)
        {
            return SyncAudioRelationshipsStaticAsync(item, _libraryManager, cancellationToken, _logger);
        }

        public static Task<bool> SyncAudioRelationshipsStaticAsync(
            BaseItem item, ILibraryManager libraryManager, CancellationToken cancellationToken, ILogger logger = null)
        {
            if (item is Audio audio)
            {
                return AudioMetadataHelper.SyncAudioRelationshipsAsync(audio, libraryManager, cancellationToken, logger);
            }

            return Task.FromResult(false);
        }

        /// <summary>
        /// 从缓存恢复仍缺失的元数据并持久化，随后同步音频关联；返回是否有修改。
        /// ExtractTask、ItemUpdateListener 与 RestoreStrmInfoTask 统一走此入口。
        /// </summary>
        public static async Task<bool> RestoreMetadataFromCacheAsync(
            BaseItem item,
            MediaInfoCacheData cacheData,
            ILibraryManager libraryManager,
            CancellationToken cancellationToken,
            ILogger logger = null)
        {
            bool changed = TryRestoreMetadataFromCache(item, cacheData, libraryManager);
            if (changed)
            {
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
            }

            if (await SyncAudioRelationshipsStaticAsync(item, libraryManager, cancellationToken, logger).ConfigureAwait(false))
            {
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// 读取 strm 文件的目标地址（薄外观，实际实现见 <see cref="StrmPathHelper"/>）。
        /// </summary>
        internal static string ReadStrmTargetPath(string strmFilePath, ILogger logger = null)
        {
            return StrmPathHelper.ReadStrmTargetPath(strmFilePath, logger);
        }

        public static bool HasMissingLocalLyrics(BaseItem item, IReadOnlyList<MediaStream> currentStreams)
        {
            return LocalLyricLocator.HasMissingLocalLyrics(item, currentStreams);
        }
    }
}

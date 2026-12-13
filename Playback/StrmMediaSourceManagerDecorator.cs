using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace StrmTool
{
    /// <summary>
    /// IMediaSourceManager 装饰器：
    /// 1. 为 .strm 封装的 Audio（及其他未被替换路径的 .strm 条目）将 MediaSourceInfo.Path/Protocol/IsRemote 替换为真实目标地址；
    /// 2. 当 .strm 音频已具备提取好的音频流与有效目标地址时，跳过起播阶段重复触发的 FullRefresh 远程探测。
    /// </summary>
    public class StrmMediaSourceManagerDecorator : IMediaSourceManager, IDisposable
    {
        private const int MaxCachedTargets = 4096;

        private readonly IMediaSourceManager _inner;
        private readonly ILogger _logger;
        private readonly bool _ownsInner;
        private readonly ConcurrentDictionary<string, TargetEntry> _resolvedTargets;

        public StrmMediaSourceManagerDecorator(IMediaSourceManager inner, ILogger logger, bool ownsInner = true)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _logger = logger;
            _ownsInner = ownsInner;
            _resolvedTargets = new ConcurrentDictionary<string, TargetEntry>(StrmPathHelper.PathComparer);
        }

        private readonly record struct TargetEntry(DateTime LastWriteTimeUtc, long Length, string Target);

        private enum StrmReadStatus
        {
            Resolved,
            EmptyOrUnsafe,
            Unavailable
        }

        public void AddParts(IEnumerable<IMediaSourceProvider> providers)
        {
            _inner.AddParts(providers);
        }

        public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId)
        {
            return _inner.GetMediaStreams(itemId);
        }

        public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query)
        {
            return _inner.GetMediaStreams(query);
        }

        public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId)
        {
            return _inner.GetMediaAttachments(itemId);
        }

        public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query)
        {
            return _inner.GetMediaAttachments(query);
        }

        public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
            BaseItem item,
            User user,
            bool allowMediaProbe,
            bool enablePathSubstitution,
            CancellationToken cancellationToken)
        {
            bool effectiveAllowProbe = ShouldAllowPlaybackProbe(item, allowMediaProbe);
            var sources = await _inner.GetPlaybackMediaSources(
                item,
                user,
                effectiveAllowProbe,
                enablePathSubstitution,
                cancellationToken).ConfigureAwait(false);
            RewriteStrmMediaSources(item, sources, forceRefresh: true);
            return sources;
        }

        public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User user = null)
        {
            var sources = _inner.GetStaticMediaSources(item, enablePathSubstitution, user);
            RewriteStrmMediaSources(item, sources, forceRefresh: false);
            return sources;
        }

        public async Task<MediaSourceInfo> GetMediaSource(
            BaseItem item,
            string mediaSourceId,
            string liveStreamId,
            bool enablePathSubstitution,
            CancellationToken cancellationToken)
        {
            var source = await _inner.GetMediaSource(
                item,
                mediaSourceId,
                liveStreamId,
                enablePathSubstitution,
                cancellationToken).ConfigureAwait(false);
            if (source != null)
            {
                RewriteStrmMediaSource(item, source, forceRefresh: true);
            }

            return source;
        }

        public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken)
        {
            return _inner.OpenLiveStream(request, cancellationToken);
        }

        public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(
            LiveStreamRequest request,
            CancellationToken cancellationToken)
        {
            return _inner.OpenLiveStreamInternal(request, cancellationToken);
        }

        public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken)
        {
            return _inner.GetLiveStream(id, cancellationToken);
        }

        public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(
            string id,
            CancellationToken cancellationToken)
        {
            return _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);
        }

        public ILiveStream GetLiveStreamInfo(string id)
        {
            return _inner.GetLiveStreamInfo(id);
        }

        public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId)
        {
            return _inner.GetLiveStreamInfoByUniqueId(uniqueId);
        }

        public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(
            ActiveRecordingInfo info,
            CancellationToken cancellationToken)
        {
            return _inner.GetRecordingStreamMediaSources(info, cancellationToken);
        }

        public Task CloseLiveStream(string id)
        {
            return _inner.CloseLiveStream(id);
        }

        public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken)
        {
            return _inner.GetLiveStreamMediaInfo(id, cancellationToken);
        }

        public bool SupportsDirectStream(string path, MediaProtocol protocol)
        {
            return _inner.SupportsDirectStream(path, protocol);
        }

        public MediaProtocol GetPathProtocol(string path)
        {
            return _inner.GetPathProtocol(path);
        }

        public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
        {
            _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
        }

        public Task AddMediaInfoWithProbe(
            MediaSourceInfo mediaSource,
            bool isAudio,
            string cacheKey,
            bool addProbeDelay,
            bool isLiveStream,
            CancellationToken cancellationToken)
        {
            return _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);
        }

        internal bool ShouldAllowPlaybackProbe(BaseItem item, bool allowMediaProbe)
        {
            if (!allowMediaProbe || item == null || !StrmMediaInfoService.IsStrmFile(item.Path))
            {
                return allowMediaProbe;
            }

            if (item.MediaType != MediaType.Audio)
            {
                return allowMediaProbe;
            }

            if (string.IsNullOrWhiteSpace(ResolveStrmTargetPath(item, forceRefresh: true)))
            {
                return true;
            }

            try
            {
                var streams = _inner.GetMediaStreams(item.Id);
                if (StrmMediaInfoService.HasUsableMediaStreamsForItem(item, streams))
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to check existing media streams for {Path}", item.Path);
            }

            return true;
        }

        internal void RewriteStrmMediaSources(BaseItem item, IReadOnlyList<MediaSourceInfo> sources, bool forceRefresh = false)
        {
            if (item == null || sources == null || sources.Count == 0)
            {
                return;
            }

            foreach (var source in sources)
            {
                RewriteStrmMediaSource(item, source, forceRefresh);
            }
        }

        internal void RewriteStrmMediaSource(BaseItem item, MediaSourceInfo source, bool forceRefresh = false)
        {
            if (item == null || source == null)
            {
                return;
            }

            if (source.Type != MediaSourceType.Default || !string.IsNullOrEmpty(source.LiveStreamId))
            {
                return;
            }

            if (!StrmMediaInfoService.IsStrmFile(item.Path))
            {
                return;
            }

            if (!IsTargetableItemMediaSource(item, source, out bool matchedViaShortcut))
            {
                return;
            }

            var (status, targetPath) = ResolveStrmTargetWithStatus(item, forceRefresh);
            if (status == StrmReadStatus.EmptyOrUnsafe)
            {
                if (matchedViaShortcut)
                {
                    source.Path = item.Path;
                    source.Protocol = MediaProtocol.File;
                    source.IsRemote = false;
                    source.SupportsDirectStream = false;
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            var protocol = _inner.GetPathProtocol(targetPath);
            source.Path = targetPath;
            source.Protocol = protocol;
            source.IsRemote = protocol != MediaProtocol.File;

            if (string.IsNullOrWhiteSpace(source.Container) ||
                string.Equals(source.Container, "strm", StringComparison.OrdinalIgnoreCase))
            {
                var inferredContainer = InferContainerFromTargetPath(targetPath);
                if (!string.IsNullOrWhiteSpace(inferredContainer))
                {
                    source.Container = inferredContainer;
                }
            }

            if (!string.IsNullOrEmpty(source.Path))
            {
                source.SupportsDirectStream = _inner.SupportsDirectStream(source.Path, source.Protocol);
            }

            if (item.MediaType == MediaType.Audio &&
                !source.DefaultAudioStreamIndex.HasValue &&
                source.MediaStreams != null)
            {
                var audioStream = source.MediaStreams.FirstOrDefault(s => s != null && !s.IsExternal && s.Type == MediaStreamType.Audio);
                if (audioStream != null)
                {
                    source.DefaultAudioStreamIndex = audioStream.Index;
                }
            }
        }

        /// <summary>
        /// 仅匹配当前条目自身的原始媒体源（原始 .strm 路径、与当前条目 Id 对应的默认主源，或与 ShortcutPath 匹配的源），
        /// 防止误改多版本其他条目、直播源或第三方媒体源。
        /// </summary>
        private static bool IsTargetableItemMediaSource(BaseItem item, MediaSourceInfo source, out bool matchedViaResolvedPath)
        {
            matchedViaResolvedPath = false;

            bool hasItemId = item.Id != Guid.Empty;
            bool hasSourceId = !string.IsNullOrWhiteSpace(source.Id);
            bool idMatchesItem = hasItemId && hasSourceId &&
                                 string.Equals(source.Id, item.Id.ToString("N"), StringComparison.OrdinalIgnoreCase);

            if (hasItemId && hasSourceId && !idMatchesItem)
            {
                return false;
            }

            if (StrmMediaInfoService.IsStrmFile(source.Path))
            {
                return string.Equals(source.Path.Trim(), item.Path.Trim(), StrmPathHelper.PathComparison);
            }

            if (idMatchesItem)
            {
                matchedViaResolvedPath = true;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(item.ShortcutPath) &&
                !string.IsNullOrWhiteSpace(source.Path) &&
                string.Equals(source.Path.Trim(), item.ShortcutPath.Trim(), StrmPathHelper.PathComparison))
            {
                matchedViaResolvedPath = true;
                return true;
            }

            return false;
        }

        internal string ResolveStrmTargetPath(BaseItem item, bool forceRefresh = false)
        {
            return ResolveStrmTargetWithStatus(item, forceRefresh).Target;
        }

        private (StrmReadStatus Status, string Target) ResolveStrmTargetWithStatus(BaseItem item, bool forceRefresh)
        {
            if (item == null || !StrmMediaInfoService.IsStrmFile(item.Path))
            {
                return (StrmReadStatus.Unavailable, string.Empty);
            }

            // 以 .strm 文件为权威来源并按 mtime+length 缓存，避免 ShortcutPath 掩盖远程链接更新；
            // 起播路径传入 forceRefresh=true，避免同毫秒同长度替换命中旧缓存。
            var (status, fromFile) = ReadStrmTargetWithCache(item.Path, forceRefresh);
            if (status == StrmReadStatus.Resolved)
            {
                if (_inner.GetPathProtocol(fromFile) != MediaProtocol.File)
                {
                    item.IsShortcut = true;
                    item.ShortcutPath = fromFile;
                }
                else if (item.IsShortcut || !string.IsNullOrWhiteSpace(item.ShortcutPath))
                {
                    item.IsShortcut = false;
                    item.ShortcutPath = null;
                }

                return (StrmReadStatus.Resolved, fromFile);
            }

            if (status == StrmReadStatus.EmptyOrUnsafe)
            {
                if (item.IsShortcut || !string.IsNullOrWhiteSpace(item.ShortcutPath))
                {
                    item.IsShortcut = false;
                    item.ShortcutPath = null;
                }

                return (StrmReadStatus.EmptyOrUnsafe, string.Empty);
            }

            // 仅当 .strm 文件暂时不可用（缺失/瞬态读取异常）时，回退使用内存中的 ShortcutPath。
            if (!string.IsNullOrWhiteSpace(item.ShortcutPath))
            {
                var shortcut = item.ShortcutPath.Trim();
                if (!MediaInfoCache.ContainsPathTraversal(shortcut))
                {
                    return (StrmReadStatus.Resolved, shortcut);
                }

                _logger?.LogWarning("Potential path traversal attack detected in ShortcutPath for: {Path}", item.Path);
            }

            return (StrmReadStatus.Unavailable, string.Empty);
        }

        /// <summary>
        /// 读取 STRM 目标并按文件最后写入时间/长度缓存，避免每次取媒体源时重复读盘，
        /// 同时在 .strm 文件发生变更时自动失效。
        /// </summary>
        private (StrmReadStatus Status, string Target) ReadStrmTargetWithCache(string strmPath, bool forceRefresh)
        {
            DateTime lastWriteTimeUtc;
            long length;
            try
            {
                var info = new FileInfo(strmPath);
                if (!info.Exists)
                {
                    _resolvedTargets.TryRemove(strmPath, out _);
                    return (StrmReadStatus.Unavailable, string.Empty);
                }

                lastWriteTimeUtc = info.LastWriteTimeUtc;
                length = info.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return (StrmReadStatus.Unavailable, string.Empty);
            }

            if (length == 0)
            {
                _resolvedTargets.TryRemove(strmPath, out _);
                return (StrmReadStatus.EmptyOrUnsafe, string.Empty);
            }

            if (!forceRefresh &&
                _resolvedTargets.TryGetValue(strmPath, out var cached) &&
                cached.LastWriteTimeUtc == lastWriteTimeUtc &&
                cached.Length == length)
            {
                return (StrmReadStatus.Resolved, cached.Target);
            }

            var (status, target) = ReadStrmFileTarget(strmPath);
            if (status != StrmReadStatus.Resolved)
            {
                // 失败或空结果均不按当前 mtime+length 缓存，避免文件恢复可读后仍命中空缓存。
                _resolvedTargets.TryRemove(strmPath, out _);
                return (status, string.Empty);
            }

            if (_resolvedTargets.Count >= MaxCachedTargets)
            {
                _resolvedTargets.Clear();
            }

            _resolvedTargets[strmPath] = new TargetEntry(lastWriteTimeUtc, length, target);
            return (StrmReadStatus.Resolved, target);
        }

        private (StrmReadStatus Status, string Target) ReadStrmFileTarget(string strmPath)
        {
            try
            {
                foreach (var line in File.ReadLines(strmPath))
                {
                    var sourcePath = line.Trim();
                    if (!string.IsNullOrWhiteSpace(sourcePath))
                    {
                        if (MediaInfoCache.ContainsPathTraversal(sourcePath))
                        {
                            _logger?.LogWarning("Potential path traversal attack detected in strm file: {Path}", strmPath);
                            return (StrmReadStatus.EmptyOrUnsafe, string.Empty);
                        }

                        return (StrmReadStatus.Resolved, sourcePath);
                    }
                }

                return (StrmReadStatus.EmptyOrUnsafe, string.Empty);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                _logger?.LogWarning(ex, "Failed to read strm file: {Path}", strmPath);
                return (StrmReadStatus.Unavailable, string.Empty);
            }
        }

        internal static string InferContainerFromTargetPath(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return null;
            }

            var pathPart = targetPath.Trim();
            int queryOrHash = pathPart.IndexOfAny(new[] { '?', '#' });
            if (queryOrHash >= 0)
            {
                pathPart = pathPart.Substring(0, queryOrHash);
            }

            if (Uri.TryCreate(pathPart, UriKind.Absolute, out var uri) && uri.Scheme != Uri.UriSchemeFile)
            {
                pathPart = Uri.UnescapeDataString(uri.AbsolutePath);
            }

            var ext = Path.GetExtension(pathPart)?.TrimStart('.');
            if (string.IsNullOrWhiteSpace(ext) || string.Equals(ext, "strm", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return ext.ToLowerInvariant();
        }

        public void Dispose()
        {
            if (_ownsInner && _inner is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}

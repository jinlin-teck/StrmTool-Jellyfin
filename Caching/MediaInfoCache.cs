using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediaBrowser.Model.Entities;

namespace StrmTool
{
    public enum CacheReadStatus
    {
        Missing,
        Valid,
        Invalid,
        ReadFailed
    }

    public readonly record struct CacheReadResult(CacheReadStatus Status, MediaInfoCacheData Data)
    {
        public bool IsValid => Status == CacheReadStatus.Valid && Data != null;
    }

    public class MediaInfoCache
    {
        private readonly ILogger _logger;
        private const string CacheFileSuffix = ".strmtool.json";
        private const int MaxQuarantineBackups = 5;
        private const int MaxTrackedQuarantinedPaths = 4096;

        // 记录已隔离待重建的缓存路径，供后台监听器隔离后提取任务识别重建。
        private static readonly ConcurrentDictionary<string, byte> QuarantinedCachePaths =
            new ConcurrentDictionary<string, byte>(StrmPathHelper.PathComparer);

        // 有界分片锁：所有实例共用，覆盖读取、隔离和写入的整个事务。
        private static readonly SemaphoreSlim[] CacheLocks = Enumerable.Range(0, 64)
            .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        private static SemaphoreSlim GetCacheLock(string strmPath)
        {
            var path = GetCachePath(strmPath);
            var key = path == null ? string.Empty : Path.GetFullPath(path);
            return CacheLocks[(int)((uint)StrmPathHelper.PathComparer.GetHashCode(key) % (uint)CacheLocks.Length)];
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public MediaInfoCache(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// 获取缓存文件路径
        /// </summary>
        private static string GetCachePath(string strmPath)
        {
            if (string.IsNullOrWhiteSpace(strmPath))
                return null;

            // 确保路径是绝对路径（Jellyfin 的 item.Path 应该总是绝对路径）
            if (!Path.IsPathRooted(strmPath))
                return null;

            var directory = Path.GetDirectoryName(strmPath);
            if (string.IsNullOrWhiteSpace(directory))
                return null;

            var fileName = Path.GetFileNameWithoutExtension(strmPath) + CacheFileSuffix;
            var cachePath = Path.Combine(directory, fileName);

            return cachePath;
        }

        /// <summary>
        /// 检查路径是否包含路径遍历攻击模式
        /// 用于验证 strm 文件内容中的路径
        /// </summary>
        public static bool ContainsPathTraversal(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            // 检查空字符（注入攻击）
            if (path.Contains('\0'))
            {
                return true;
            }

            // URL 只检查原始路径，避免查询参数误报；不能使用 Uri.AbsolutePath，
            // 因为 Uri 会先消除 ../，使检查丢失原始路径段。
            var schemeEnd = path.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd > 0 && Uri.CheckSchemeName(path.Substring(0, schemeEnd)))
            {
                var suffixStart = path.IndexOfAny(new[] { '?', '#' }, schemeEnd + 3);
                if (suffixStart >= 0)
                    path = path.Substring(0, suffixStart);

                var pathStart = path.IndexOfAny(new[] { '/', '\\' }, schemeEnd + 3);
                path = pathStart >= 0 ? Uri.UnescapeDataString(path.Substring(pathStart)) : string.Empty;
            }

            return path.Contains('\0') || path.Split(new[] { '/', '\\' }).Any(segment => segment == "..");
        }

        /// <summary>
        /// 检查缓存文件是否存在
        /// </summary>
        public bool HasCacheFile(string strmPath)
        {
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                return false;
            }

            var cachePath = GetCachePath(strmPath);
            return !string.IsNullOrWhiteSpace(cachePath) && File.Exists(cachePath);
        }

        /// <summary>
        /// 检查该条目的坏缓存是否已被隔离且尚未重建（缓存缺失但存在插件隔离记录或隔离备份）。
        /// </summary>
        public bool HasPendingCacheRebuild(string strmPath)
        {
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                return false;
            }

            var cachePath = GetCachePath(strmPath);
            if (string.IsNullOrWhiteSpace(cachePath) || File.Exists(cachePath))
            {
                return false;
            }

            var fullCachePath = Path.GetFullPath(cachePath);
            if (QuarantinedCachePaths.ContainsKey(fullCachePath))
            {
                return true;
            }

            if (File.Exists(cachePath + ".bak"))
            {
                return true;
            }

            for (int i = 1; i <= MaxQuarantineBackups; i++)
            {
                if (File.Exists(cachePath + "." + i + ".bak"))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 验证缓存路径并返回（通用验证方法）
        /// </summary>
        private (bool valid, string cachePath) ValidateCachePath(string strmPath)
        {
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                _logger.LogDebug("Invalid strm path for cache lookup");
                return (false, null);
            }

            var cachePath = GetCachePath(strmPath);
            if (string.IsNullOrWhiteSpace(cachePath))
            {
                _logger.LogDebug("Failed to get cache path for: {Path}", strmPath);
                return (false, null);
            }

            if (!File.Exists(cachePath))
            {
                return (false, null);
            }

            return (true, cachePath);
        }

        /// <summary>
        /// 验证缓存数据结构有效性。
        /// 结构无效的文件视为坏缓存，隔离为 .bak 以便后续重新探测覆写。
        /// </summary>
        private bool ValidateCacheStructure(MediaInfoCacheData cache, string cachePath, bool requireMediaStreams)
        {
            if (cache?.IsValid != true)
            {
                QuarantineInvalidCacheFile(cachePath, "cache data is invalid or missing");
                return false;
            }

            if (requireMediaStreams && cache.MediaStreams == null)
            {
                QuarantineInvalidCacheFile(cachePath, "media streams missing");
                return false;
            }

            return true;
        }

        /// <summary>
        /// 将无效缓存文件重命名为 .bak（带序号防冲突），使后续探测重新生成缓存
        /// </summary>
        private void QuarantineInvalidCacheFile(string cachePath, string reason)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(cachePath) || !File.Exists(cachePath))
                {
                    return;
                }

                var backupPath = cachePath + ".bak";
                var suffix = 1;
                while (File.Exists(backupPath))
                {
                    backupPath = cachePath + "." + suffix++ + ".bak";
                }

                File.Move(cachePath, backupPath);
                MarkCacheQuarantined(cachePath);
                PruneQuarantineBackups(cachePath);
                _logger.LogWarning("Invalid media info cache ({Reason}): {Path} moved to {Backup}", reason, cachePath, backupPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not move invalid cache file {Path} to .bak", cachePath);
            }
        }

        private static void MarkCacheQuarantined(string cachePath)
        {
            var fullPath = Path.GetFullPath(cachePath);
            if (QuarantinedCachePaths.Count >= MaxTrackedQuarantinedPaths && !QuarantinedCachePaths.ContainsKey(fullPath))
            {
                QuarantinedCachePaths.Clear();
            }

            QuarantinedCachePaths[fullPath] = 0;
        }

        /// <summary>
        /// 仅匹配插件自身生成的隔离备份命名：{cacheFileName}.bak 或 {cacheFileName}.{正整数}.bak。
        /// 避免通配符误删用户手工备份（如 .manual.bak）或受文件名中 */? 字符影响。
        /// </summary>
        internal static bool IsPluginQuarantineBackup(string filePath, string cacheFileName)
        {
            if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(cacheFileName))
            {
                return false;
            }

            var candidateName = Path.GetFileName(filePath);
            if (string.Equals(candidateName, cacheFileName + ".bak", StrmPathHelper.PathComparison))
            {
                return true;
            }

            var prefix = cacheFileName + ".";
            const string suffix = ".bak";
            if (candidateName.Length <= prefix.Length + suffix.Length ||
                !candidateName.StartsWith(prefix, StrmPathHelper.PathComparison) ||
                !candidateName.EndsWith(suffix, StrmPathHelper.PathComparison))
            {
                return false;
            }

            var numberPart = candidateName.AsSpan(prefix.Length, candidateName.Length - prefix.Length - suffix.Length);
            if (numberPart.Length == 0 || numberPart[0] < '1' || numberPart[0] > '9')
            {
                return false;
            }

            for (int i = 1; i < numberPart.Length; i++)
            {
                if (numberPart[i] < '0' || numberPart[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 只保留最近若干份插件隔离备份，避免坏缓存反复生成导致 .bak 无限堆积。
        /// </summary>
        private void PruneQuarantineBackups(string cachePath)
        {
            try
            {
                var directory = Path.GetDirectoryName(cachePath);
                var cacheFileName = Path.GetFileName(cachePath);
                if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(cacheFileName))
                {
                    return;
                }

                var backups = Directory.EnumerateFiles(directory, "*.bak")
                    .Where(path => IsPluginQuarantineBackup(path, cacheFileName))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(MaxQuarantineBackups)
                    .ToArray();

                foreach (var backup in backups)
                {
                    File.Delete(backup);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to prune quarantine backups for {Path}", cachePath);
            }
        }

        /// <summary>
        /// 检查并读取缓存（同步版本，保持兼容性）
        /// </summary>
        public bool TryGetCachedMediaStreams(string strmPath, out List<MediaStream> mediaStreams)
        {
            var result = ReadMediaStreamsCache(strmPath);
            mediaStreams = result.IsValid ? result.Data.MediaStreams : null;
            return result.IsValid;
        }

        /// <summary>
        /// 同步读取媒体流缓存并返回完整状态，明确区分缺失、确认损坏与临时读取失败。
        /// </summary>
        public CacheReadResult ReadMediaStreamsCache(string strmPath)
        {
            return TryReadCacheAsync(strmPath, requireMediaStreams: true, CancellationToken.None)
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }

        /// <summary>
        /// 先写入同目录临时文件，再原子替换目标文件；失败时清理临时文件。
        /// 调用方需持有该缓存路径的分片锁。
        /// </summary>
        private async Task WriteFileAtomicallyAsync(string filePath, string content, CancellationToken cancellationToken)
        {
            string tempPath = null;
            try
            {
                tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                // 临时文件与目标位于同目录；调用方持有路径锁，隔离不会移走新版本。
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                CleanupTempFile(tempPath);
                throw;
            }
        }

        /// <summary>
        /// 清理临时文件
        /// </summary>
        private void CleanupTempFile(string tempPath)
        {
            if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(cleanupEx, "Failed to cleanup temp cache file {Path}", tempPath);
                }
            }
        }

        /// <summary>
        /// 创建独立快照。同目录本地字幕保存文件名，读取时还原；其他目录的字幕交由 Jellyfin 重新发现。
        /// </summary>
        private static List<MediaStream> CreateStreamsForCache(IEnumerable<MediaStream> streams, string strmPath)
        {
            var snapshot = JsonSerializer.Deserialize<List<MediaStream>>(
                JsonSerializer.Serialize(streams ?? Enumerable.Empty<MediaStream>(), JsonOptions), JsonOptions);
            var directory = Path.GetDirectoryName(Path.GetFullPath(strmPath));
            snapshot.RemoveAll(stream =>
            {
                if (stream == null)
                    return true;
                if (!IsLocalSubtitle(stream))
                    return false;
                if (string.IsNullOrWhiteSpace(stream.Path) || ContainsPathTraversal(stream.Path))
                    return true;

                var fullPath = Path.GetFullPath(stream.Path, directory);
                if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StrmPathHelper.PathComparison))
                    return true;

                stream.Path = Path.GetFileName(fullPath);
                return false;
            });
            return snapshot;
        }

        private static bool IsLocalSubtitle(MediaStream stream) =>
            ((stream.IsExternal && stream.Type == MediaStreamType.Subtitle) ||
             (stream.Type == MediaStreamType.Lyric && !string.IsNullOrWhiteSpace(stream.Path)))
            && stream.IsExternalUrl != true;

        private static void RestoreSubtitlePaths(List<MediaStream> streams, string strmPath)
        {
            if (streams == null)
                return;

            var directory = Path.GetDirectoryName(Path.GetFullPath(strmPath));
            streams.RemoveAll(stream =>
            {
                if (stream == null)
                    return true;
                if (!IsLocalSubtitle(stream))
                    return false;
                if (string.IsNullOrWhiteSpace(stream.Path) || ContainsPathTraversal(stream.Path))
                    return true;
                // 兼容旧缓存的绝对路径；新格式只接受单个文件名，不解析任意相对目录。
                if (!Path.IsPathRooted(stream.Path))
                {
                    if (stream.Path.IndexOfAny(new[] { '/', '\\' }) >= 0 || stream.Path == "." || stream.Path == "..")
                        return true;
                    stream.Path = Path.Combine(directory, stream.Path);
                    return false;
                }

                try
                {
                    var fullPath = Path.GetFullPath(stream.Path);
                    if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StrmPathHelper.PathComparison))
                    {
                        // 旧缓存中的目录外绝对路径不可信：丢弃，交由 Jellyfin 重新发现
                        return true;
                    }

                    stream.Path = fullPath;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    return true;
                }

                return false;
            });
        }

        /// <summary>
        /// 验证保存缓存的前置条件
        /// </summary>
        private (bool valid, string cachePath) ValidateSaveCache(string strmPath)
        {
            if (string.IsNullOrWhiteSpace(strmPath))
            {
                _logger.LogDebug("Invalid strm path for cache save");
                return (false, null);
            }

            var cachePath = GetCachePath(strmPath);
            if (string.IsNullOrWhiteSpace(cachePath))
            {
                _logger.LogDebug("Failed to get cache path for: {Path}", strmPath);
                return (false, null);
            }

            return (true, cachePath);
        }

        /// <summary>
        /// 保存完整媒体信息缓存（媒体流 + 元数据载荷）。
        /// 媒体流保持惰性枚举语义：快照序列化在分片锁内执行，调用方可传入延迟枚举而不影响并发正确性。
        /// </summary>
        /// <param name="strmPath">strm 文件路径</param>
        /// <param name="mediaStreams">要缓存的媒体流（快照脱敏在锁内进行，不修改调用方对象）</param>
        /// <param name="metadata">元数据载荷（Size/时长/容器/分辨率/码率/音频标签等），可由 <see cref="MediaInfoCacheData.FromProbeResult"/> 或 <see cref="MediaInfoCacheData.FromLibraryItem"/> 构建</param>
        /// <param name="onlyIfMissing">仅当缓存文件不存在时才写入（导出任务用，不覆盖已有缓存）</param>
        /// <param name="cancellationToken">取消令牌</param>
        public async Task<bool> SaveFullCacheAsync(
            string strmPath,
            IEnumerable<MediaStream> mediaStreams,
            MediaInfoCacheData metadata,
            bool onlyIfMissing = false,
            CancellationToken cancellationToken = default)
        {
            var gate = GetCacheLock(strmPath);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (valid, cachePath) = ValidateSaveCache(strmPath);
                if (!valid || (onlyIfMissing && File.Exists(cachePath)))
                    return false;

                var streamsToCache = CreateStreamsForCache(mediaStreams, strmPath);

                var cache = new MediaInfoCacheData
                {
                    Version = "1.0",
                    Timestamp = DateTime.UtcNow,
                    MediaStreams = streamsToCache,
                    IsValid = true,
                    Size = metadata?.Size ?? 0,
                    RunTimeTicks = metadata?.RunTimeTicks,
                    Container = metadata?.Container,
                    Width = metadata?.Width ?? 0,
                    Height = metadata?.Height ?? 0,
                    TotalBitrate = metadata?.TotalBitrate ?? 0,
                    AudioTagsProbed = metadata?.AudioTagsProbed,
                    Title = NormalizeText(metadata?.Title),
                    Album = NormalizeText(metadata?.Album),
                    Artists = NormalizeStringList(metadata?.Artists),
                    AlbumArtists = NormalizeStringList(metadata?.AlbumArtists),
                    TrackNumber = metadata?.TrackNumber,
                    DiscNumber = metadata?.DiscNumber,
                    ProductionYear = metadata?.ProductionYear,
                    Genres = NormalizeStringList(metadata?.Genres)
                };

                var json = JsonSerializer.Serialize(cache, JsonOptions);
                await WriteFileAtomicallyAsync(cachePath, json, cancellationToken).ConfigureAwait(false);
                QuarantinedCachePaths.TryRemove(Path.GetFullPath(cachePath), out _);

                _logger.LogDebug("Saved full cache (Size={Size}) to {Path}", cache.Size, cachePath);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 取消时中止写缓存：临时文件已在 WriteFileAtomicallyAsync 内清理，向上传播取消
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving full cache to {Path}", strmPath);
                return false;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// 尝试读取完整缓存数据（包含元数据）
        /// </summary>
        public bool TryGetFullCache(string strmPath, out MediaInfoCacheData cacheData)
        {
            var result = ReadFullCache(strmPath);
            cacheData = result.Data;
            return result.IsValid;
        }

        /// <summary>
        /// 同步读取完整缓存并返回完整状态，明确区分缺失、确认损坏与临时读取失败。
        /// </summary>
        public CacheReadResult ReadFullCache(string strmPath)
        {
            return TryReadCacheAsync(strmPath, requireMediaStreams: false, CancellationToken.None)
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }

        /// <summary>
        /// 异步读取完整缓存；缓存无效或不可读时返回 null。
        /// 供异步链路使用，避免在 async 方法中同步阻塞线程池线程。
        /// </summary>
        public async Task<MediaInfoCacheData> GetFullCacheAsync(
            string strmPath, CancellationToken cancellationToken = default)
        {
            var result = await ReadFullCacheAsync(strmPath, cancellationToken).ConfigureAwait(false);
            return result.IsValid ? result.Data : null;
        }

        /// <summary>
        /// 异步读取完整缓存并返回完整状态，明确区分缺失、确认损坏与临时读取失败。
        /// </summary>
        public Task<CacheReadResult> ReadFullCacheAsync(
            string strmPath, CancellationToken cancellationToken = default)
        {
            return TryReadCacheAsync(strmPath, requireMediaStreams: false, cancellationToken);
        }

        private async Task<CacheReadResult> TryReadCacheAsync(
            string strmPath, bool requireMediaStreams, CancellationToken cancellationToken)
        {
            var gate = GetCacheLock(strmPath);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            string cachePath = null;
            try
            {
                var validated = ValidateCachePath(strmPath);
                cachePath = validated.cachePath;
                if (!validated.valid)
                    return new CacheReadResult(CacheReadStatus.Missing, null);

                var json = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                var cache = JsonSerializer.Deserialize<MediaInfoCacheData>(json, JsonOptions);

                if (!ValidateCacheStructure(cache, cachePath, requireMediaStreams))
                    return new CacheReadResult(CacheReadStatus.Invalid, null);

                RestoreSubtitlePaths(cache.MediaStreams, strmPath);
                _logger.LogDebug("Loaded full cache (Size={Size}) from {Path}", cache.Size, cachePath);
                return new CacheReadResult(CacheReadStatus.Valid, cache);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException ex)
            {
                QuarantineInvalidCacheFile(cachePath, "JSON cannot be deserialized");
                _logger.LogWarning(ex, "Invalid JSON cache for {Path}", strmPath);
                return new CacheReadResult(CacheReadStatus.Invalid, null);
            }
            catch (Exception ex)
            {
                // 读取失败不等于格式损坏；权限/共享冲突等暂态错误不能触发隔离。
                _logger.LogWarning(ex, "Error reading full cache from {Path}", strmPath);
                return new CacheReadResult(CacheReadStatus.ReadFailed, null);
            }
            finally
            {
                gate.Release();
            }
        }

        internal static string NormalizeText(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        internal static List<string> NormalizeStringList(IEnumerable<string> values, char[] splitDelimiters = null)
        {
            if (values == null)
            {
                return null;
            }

            IEnumerable<string> tokens = splitDelimiters is { Length: > 0 }
                ? values
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .SelectMany(v => v.Split(splitDelimiters, StringSplitOptions.RemoveEmptyEntries))
                : values.Where(v => !string.IsNullOrWhiteSpace(v));

            var list = tokens
                .Select(v => v.Trim())
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return list.Count > 0 ? list : null;
        }
    }
}

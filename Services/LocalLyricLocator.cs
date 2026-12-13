using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace StrmTool
{
    /// <summary>
    /// 本地同目录外挂歌词定位与 Audio 歌词元数据同步辅助类。
    /// </summary>
    internal static class LocalLyricLocator
    {
        // 对齐 Jellyfin 核心 Emby.Naming.Common.NamingOptions.LyricFileExtensions，按优先级顺序排列。
        private static readonly string[] LyricFileExtensions = new[] { ".lrc", ".elrc", ".txt" };

        private static bool IsStaleLocalLyricStream(MediaStream stream)
        {
            return stream != null &&
                   stream.Type == MediaStreamType.Lyric &&
                   stream.IsExternalUrl != true &&
                   !string.IsNullOrWhiteSpace(stream.Path) &&
                   Path.IsPathRooted(stream.Path) &&
                   !File.Exists(stream.Path);
        }

        public static bool HasMissingLocalLyrics(BaseItem item, IReadOnlyList<MediaStream> currentStreams, ILogger logger = null)
        {
            if (item is not Audio audio)
            {
                return false;
            }

            var streams = currentStreams ?? Array.Empty<MediaStream>();
            var localLyrics = FindLocalLyricFiles(audio.Path, logger);
            bool strmExists = !string.IsNullOrWhiteSpace(audio.Path) && File.Exists(audio.Path);

            if (!strmExists)
            {
                if (streams.Any(s => s != null && s.Type == MediaStreamType.Lyric))
                {
                    return false;
                }

                return localLyrics.Count > 0;
            }

            // 已有本地歌词流指向的文件已被删除或替换
            if (streams.Any(IsStaleLocalLyricStream))
            {
                return true;
            }

            var activeLyricStreams = streams
                .Where(s => s != null && s.Type == MediaStreamType.Lyric)
                .ToList();

            // 尚无歌词流但同目录存在本地歌词文件
            if (activeLyricStreams.Count == 0 && localLyrics.Count > 0)
            {
                return true;
            }

            // 检查 HasLyrics 与 LyricFiles 是否与当前有效歌词流及磁盘歌词文件一致
            var expectedLyricPaths = activeLyricStreams
                .Where(s => !string.IsNullOrWhiteSpace(s.Path))
                .Select(s => s.Path)
                .Concat(localLyrics)
                .Distinct(StrmPathHelper.PathComparer)
                .ToArray();

            bool expectedHasLyrics = activeLyricStreams.Count > 0 || localLyrics.Count > 0;
            if ((audio.HasLyrics == true) != expectedHasLyrics)
            {
                return true;
            }

            var currentLyricFiles = (audio.LyricFiles ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StrmPathHelper.PathComparer)
                .ToArray();

            if (currentLyricFiles.Length != expectedLyricPaths.Length)
            {
                return true;
            }

            var expectedSet = new HashSet<string>(expectedLyricPaths, StrmPathHelper.PathComparer);
            return !currentLyricFiles.All(expectedSet.Contains);
        }

        public static void PrepareAudioLyrics(Audio audio, List<MediaStream> streams, ILogger logger = null)
        {
            if (audio == null || streams == null)
            {
                return;
            }

            // 若音频条目在本地磁盘存在，剔除已不存在的陈旧本地歌词流路径（保留远程歌词或无路径内嵌歌词）
            if (!string.IsNullOrWhiteSpace(audio.Path) && File.Exists(audio.Path))
            {
                streams.RemoveAll(IsStaleLocalLyricStream);
            }

            var localLyrics = FindLocalLyricFiles(audio.Path, logger);
            if (!streams.Any(s => s.Type == MediaStreamType.Lyric) && localLyrics.Count > 0)
            {
                int nextIndex = streams.Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1;
                streams.Add(new MediaStream
                {
                    Type = MediaStreamType.Lyric,
                    Path = localLyrics[0],
                    Index = nextIndex
                });
            }
        }

        public static void ApplyAudioLyricMetadata(Audio audio, List<MediaStream> streams, ILogger logger = null)
        {
            if (audio == null || streams == null)
            {
                return;
            }

            var localLyrics = FindLocalLyricFiles(audio.Path, logger);
            var lyricPaths = streams
                .Where(s => s.Type == MediaStreamType.Lyric && !string.IsNullOrWhiteSpace(s.Path))
                .Select(s => s.Path)
                .Concat(localLyrics)
                .Distinct(StrmPathHelper.PathComparer)
                .ToArray();

            bool hasLyricStream = streams.Any(s => s.Type == MediaStreamType.Lyric);
            if (lyricPaths.Length > 0)
            {
                audio.LyricFiles = lyricPaths;
                audio.HasLyrics = true;
            }
            else if (audio.LyricFiles != null && audio.LyricFiles.Count > 0)
            {
                // 原本记录的本地歌词文件已被移除时同步清空
                audio.LyricFiles = Array.Empty<string>();
                audio.HasLyrics = hasLyricStream;
            }
            else
            {
                // 无歌词流、无本地歌词且无历史记录时复位，避免 HasLyrics 残留 true
                audio.HasLyrics = hasLyricStream;
            }
        }

        public static bool NeedsLyricMetadataRestore(BaseItem item, MediaInfoCacheData cacheData)
        {
            if (!(item is Audio audio) || cacheData?.MediaStreams == null)
            {
                return false;
            }

            var cachedLyrics = GetExistingCachedLyricPaths(cacheData.MediaStreams);
            bool hasCachedLyricStream = cachedLyrics.Length > 0 ||
                cacheData.MediaStreams.Any(s => s != null && s.Type == MediaStreamType.Lyric && string.IsNullOrWhiteSpace(s.Path));
            if (!hasCachedLyricStream)
            {
                return false;
            }

            if (audio.HasLyrics != true)
            {
                return true;
            }

            return cachedLyrics.Length > 0 && (audio.LyricFiles == null || audio.LyricFiles.Count == 0);
        }

        public static bool TryRestoreLyricMetadataFromCache(BaseItem item, MediaInfoCacheData cacheData)
        {
            if (!NeedsLyricMetadataRestore(item, cacheData) || !(item is Audio audio))
            {
                return false;
            }

            var cachedLyrics = GetExistingCachedLyricPaths(cacheData.MediaStreams);
            bool changed = false;

            if (audio.HasLyrics != true)
            {
                audio.HasLyrics = true;
                changed = true;
            }

            if (cachedLyrics.Length > 0 && (audio.LyricFiles == null || audio.LyricFiles.Count == 0))
            {
                audio.LyricFiles = cachedLyrics;
                changed = true;
            }

            return changed;
        }

        private static string[] GetExistingCachedLyricPaths(IEnumerable<MediaStream> streams)
        {
            return streams
                .Where(s => s != null &&
                            s.Type == MediaStreamType.Lyric &&
                            !string.IsNullOrWhiteSpace(s.Path) &&
                            (s.IsExternalUrl == true || !Path.IsPathRooted(s.Path) || File.Exists(s.Path)))
                .Select(s => s.Path)
                .Distinct(StrmPathHelper.PathComparer)
                .ToArray();
        }

        internal static List<string> FindLocalLyricFiles(string strmPath, ILogger logger = null)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(strmPath) || !Path.IsPathRooted(strmPath))
            {
                return result;
            }

            try
            {
                var directory = Path.GetDirectoryName(strmPath);
                var baseName = Path.GetFileNameWithoutExtension(strmPath);
                if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(baseName) || !Directory.Exists(directory))
                {
                    return result;
                }

                foreach (var ext in LyricFileExtensions)
                {
                    var candidate = Path.Combine(directory, baseName + ext);
                    if (File.Exists(candidate))
                    {
                        result.Add(candidate);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                logger?.LogDebug(ex, "Failed to check local lyric files for: {Path}", strmPath);
            }

            return result;
        }
    }
}

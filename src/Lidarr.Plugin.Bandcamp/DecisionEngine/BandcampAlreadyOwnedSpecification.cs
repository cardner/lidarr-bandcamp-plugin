using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    /// <summary>
    /// Turns down a purchase from the RSS feed when every track of the album is already on disk.
    ///
    /// The feed offers the newest purchase on every sync. Lidarr's own checks skip an album that
    /// has tracks without files, and a library rescan removes the file records of changed tracks
    /// for minutes before adding them back, so a sync in that gap downloads the album again.
    /// This check relies on import history, files on disk and their tags, which a rescan keeps.
    /// </summary>
    public class BandcampAlreadyOwnedSpecification : IDecisionEngineSpecification
    {
        private readonly IHistoryService _historyService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IAudioTagService _audioTagService;
        private readonly IDiskProvider _diskProvider;
        private readonly ICached<List<QualityModel>> _ownedCache;
        private readonly Logger _logger;

        public BandcampAlreadyOwnedSpecification(IHistoryService historyService,
                                                 ITrackService trackService,
                                                 IMediaFileService mediaFileService,
                                                 IAudioTagService audioTagService,
                                                 IDiskProvider diskProvider,
                                                 ICacheManager cacheManager,
                                                 Logger logger)
        {
            _historyService = historyService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
            _audioTagService = audioTagService;
            _diskProvider = diskProvider;
            _ownedCache = cacheManager.GetCache<List<QualityModel>>(GetType(), "owned");
            _logger = logger;
        }

        public SpecificationPriority Priority => SpecificationPriority.Disk;

        public RejectionType Type => RejectionType.Permanent;

        public Decision IsSatisfiedBy(RemoteAlbum subject, SearchCriteriaBase searchCriteria)
        {
            // Only the automatic feed: anything searched for or pushed by hand is left alone.
            if (searchCriteria != null ||
                subject.ReleaseSource == ReleaseSourceType.ReleasePush ||
                subject.Release.DownloadProtocol != nameof(BandcampDownloadProtocol) ||
                subject.Albums.Empty())
            {
                return Decision.Accept();
            }

            // A release that also covers an album you don't have is still wanted.
            foreach (var album in subject.Albums)
            {
                if (!IsOwned(subject, album))
                {
                    return Decision.Accept();
                }
            }

            _logger.Debug("Every track of '{0}' is already on disk, not downloading it again", subject.Release.Title);
            return Decision.Reject("Already in your library");
        }

        private bool IsOwned(RemoteAlbum subject, Album album)
        {
            var profile = subject.Artist.QualityProfile.Value;

            // With complete records Lidarr can apply its own upgrade rules.
            if (profile.UpgradeAllowed &&
                _trackService.TracksWithoutFiles(album.Id).Empty() &&
                _mediaFileService.GetFilesByAlbum(album.Id).Any())
            {
                return false;
            }

            // The feed lists each album once per format, so remember the answer for the whole batch.
            var owned = _ownedCache.Get(album.Id.ToString(), () => FindOwnedQualities(subject.Artist, album), TimeSpan.FromSeconds(30));

            if (owned.Empty())
            {
                return false;
            }

            if (!profile.UpgradeAllowed)
            {
                return true;
            }

            var comparer = new QualityModelComparer(profile);
            return owned.All(quality => comparer.Compare(quality, subject.ParsedAlbumInfo.Quality) >= 0);
        }

        /// <summary>The quality of each track on disk, or nothing if any track is missing.</summary>
        private List<QualityModel> FindOwnedQualities(Artist artist, Album album)
        {
            var missing = _trackService.GetTracksByAlbum(album.Id);
            var owned = new List<QualityModel>();

            if (missing.Empty())
            {
                return owned;
            }

            // Newest first, so only the last place each track was imported to counts.
            var imports = _historyService.GetByAlbum(album.Id, EntityHistoryEventType.TrackFileImported)
                .OrderByDescending(h => h.Date)
                .GroupBy(h => h.TrackId)
                .ToDictionary(g => g.Key, g => g.First());

            var folders = new HashSet<string>(StringComparer.Ordinal);

            missing = missing.Where(track =>
            {
                if (!imports.TryGetValue(track.Id, out var import))
                {
                    return true;
                }

                var path = import.Data.GetValueOrDefault("ImportedPath");
                if (path.IsNullOrWhiteSpace())
                {
                    return true;
                }

                folders.Add(Path.GetDirectoryName(path) ?? string.Empty);
                if (!_diskProvider.FileExists(path))
                {
                    return true;
                }

                owned.Add(import.Quality);
                return false;
            }).ToList();

            if (missing.Any())
            {
                missing = MatchByTags(artist, album, missing, folders, owned);
            }

            return missing.Empty() ? owned : new List<QualityModel>();
        }

        /// <summary>
        /// Covers albums Lidarr never imported itself (added through beets, for example) and files
        /// renamed since. Reads tags only in folders that belong to the album.
        /// </summary>
        private List<Track> MatchByTags(Artist artist, Album album, List<Track> missing, HashSet<string> folders, List<QualityModel> owned)
        {
            foreach (var path in FindAlbumFiles(artist, album, folders))
            {
                ParsedTrackInfo tags;
                try
                {
                    tags = _audioTagService.ReadTags(path);
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Couldn't read tags from {0}", path);
                    continue;
                }

                if (tags == null)
                {
                    continue;
                }

                var matched = missing.Where(track => IsSameTrack(track, album, tags)).ToList();
                if (matched.Any())
                {
                    owned.Add(tags.Quality);
                    missing = missing.Except(matched).ToList();
                }

                if (missing.Empty())
                {
                    break;
                }
            }

            return missing;
        }

        private List<string> FindAlbumFiles(Artist artist, Album album, HashSet<string> folders)
        {
            if (artist.Path.IsNullOrWhiteSpace() || !_diskProvider.FolderExists(artist.Path))
            {
                return new List<string>();
            }

            var title = album.Title.CleanArtistName();

            return _diskProvider.GetFiles(artist.Path, true)
                .Where(path => MediaFileExtensions.Extensions.Contains(Path.GetExtension(path)))
                .Where(path =>
                {
                    var folder = Path.GetDirectoryName(path) ?? string.Empty;
                    return folders.Contains(folder) ||
                           (title.IsNotNullOrWhiteSpace() &&
                            Path.GetRelativePath(artist.Path, folder)
                                .Split(Path.DirectorySeparatorChar)
                                .Any(part => part.CleanArtistName().Contains(title, StringComparison.OrdinalIgnoreCase)));
                })
                .ToList();
        }

        private static bool IsSameTrack(Track track, Album album, ParsedTrackInfo tags)
        {
            if (Matches(tags.TrackMBId, track.ForeignTrackId, track.OldForeignTrackIds))
            {
                return true;
            }

            // The same recording can be on several albums, so the album has to match too.
            return Matches(tags.RecordingMBId, track.ForeignRecordingId, track.OldForeignRecordingIds) &&
                   Matches(tags.AlbumMBId, album.ForeignAlbumId, album.OldForeignAlbumIds);
        }

        private static bool Matches(string tag, string id, List<string> oldIds)
        {
            return tag.IsNotNullOrWhiteSpace() &&
                   (tag.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                    (oldIds?.Contains(tag, StringComparer.OrdinalIgnoreCase) ?? false));
        }
    }
}

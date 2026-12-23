using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DryIoc;
using Moq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Composition.Extensions;
using NzbDrone.Common.Disk;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.DecisionEngine
{
    public class BandcampAlreadyOwnedSpecificationFixture
    {
        private const string ArtistPath = "/Music/Like Roses";
        private const string AlbumPath = "/Music/Like Roses/After It Ends";

        private readonly Mock<IHistoryService> _history = new Mock<IHistoryService>();
        private readonly Mock<ITrackService> _tracks = new Mock<ITrackService>();
        private readonly Mock<IMediaFileService> _files = new Mock<IMediaFileService>();
        private readonly Mock<IAudioTagService> _tags = new Mock<IAudioTagService>();
        private readonly Mock<IDiskProvider> _disk = new Mock<IDiskProvider>();
        private readonly HashSet<string> _onDisk = new HashSet<string>();
        private readonly List<EntityHistory> _imports = new List<EntityHistory>();
        private readonly List<Track> _albumTracks;
        private readonly QualityProfile _profile;
        private readonly RemoteAlbum _release;

        public BandcampAlreadyOwnedSpecificationFixture()
        {
            _albumTracks = Enumerable.Range(1, 3).Select(i => new Track
            {
                Id = i,
                ForeignTrackId = "track-" + i,
                ForeignRecordingId = "recording-" + i
            }).ToList();

            _profile = new QualityProfile
            {
                UpgradeAllowed = false,
                Items = new[] { Quality.MP3_320, Quality.FLAC, Quality.FLAC_24 }
                    .Select(q => new QualityProfileQualityItem { Quality = q, Allowed = true }).ToList()
            };

            _release = new RemoteAlbum
            {
                Release = new ReleaseInfo { Title = "Like Roses - After It Ends [FLAC] [WEB]", DownloadProtocol = nameof(BandcampDownloadProtocol) },
                ParsedAlbumInfo = new ParsedAlbumInfo { Quality = new QualityModel(Quality.FLAC) },
                Artist = new Artist { Path = ArtistPath, QualityProfile = _profile },
                Albums = new List<Album> { new Album { Id = 6574, Title = "After It Ends", ForeignAlbumId = "album" } },
                ReleaseSource = ReleaseSourceType.Rss
            };

            _tracks.Setup(t => t.GetTracksByAlbum(6574)).Returns(() => _albumTracks.ToList());

            // Mid-rescan: Lidarr has no file records for the album.
            _tracks.Setup(t => t.TracksWithoutFiles(6574)).Returns(() => _albumTracks.ToList());
            _files.Setup(f => f.GetFilesByAlbum(6574)).Returns(new List<TrackFile>());

            _history.Setup(h => h.GetByAlbum(6574, EntityHistoryEventType.TrackFileImported)).Returns(() => _imports.ToList());
            _disk.Setup(d => d.FileExists(It.IsAny<string>())).Returns((string p) => _onDisk.Contains(p));
            _disk.Setup(d => d.FolderExists(It.IsAny<string>())).Returns(true);
            _disk.Setup(d => d.GetFiles(ArtistPath, true)).Returns(() => _onDisk.ToList());
        }

        [Fact]
        public void Rejects_WhenImportedFilesAreOnDisk_DuringRescan()
        {
            GivenImported();

            Assert.False(Accepted());
            _tags.Verify(t => t.ReadTags(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public void Accepts_WhenOneImportedFileWasDeleted()
        {
            GivenImported();
            _onDisk.Remove(AlbumPath + "/2.flac");

            Assert.True(Accepted());
        }

        [Fact]
        public void Accepts_WhenWholeAlbumWasDeleted()
        {
            GivenImported();
            _onDisk.Clear();
            _disk.Setup(d => d.FolderExists(ArtistPath)).Returns(false);

            Assert.True(Accepted());
        }

        [Fact]
        public void Accepts_WhenNothingWasEverImported()
        {
            // An earlier download that failed leaves no imports, so the feed may offer it again.
            Assert.True(Accepted());
        }

        [Fact]
        public void Accepts_WhenTracksAreUnknown()
        {
            GivenImported();
            _albumTracks.Clear();

            Assert.True(Accepted());
        }

        [Fact]
        public void UsesOnlyTheLatestImportOfEachTrack()
        {
            GivenImported();
            GivenImport(1, AlbumPath + "/moved.flac", Quality.FLAC, DateTime.UtcNow.AddDays(1), onDisk: false);

            Assert.True(Accepted());
        }

        [Fact]
        public void Rejects_WhenTagsMatch_WithoutImportHistory()
        {
            for (var i = 1; i <= 3; i++)
            {
                GivenTagged($"{AlbumPath}/CD1/song {i}.flac", new ParsedTrackInfo { AlbumMBId = "album", RecordingMBId = "recording-" + i });
            }

            Assert.False(Accepted());
        }

        [Fact]
        public void Rejects_WhenFilesWereRenamedSinceImport()
        {
            GivenImported();
            _onDisk.Clear();
            for (var i = 1; i <= 3; i++)
            {
                GivenTagged($"{AlbumPath}/renamed {i}.flac", new ParsedTrackInfo { TrackMBId = "track-" + i });
            }

            Assert.False(Accepted());
        }

        [Fact]
        public void Accepts_WhenSameRecordingsAreTaggedAsAnotherAlbum()
        {
            for (var i = 1; i <= 3; i++)
            {
                GivenTagged($"{AlbumPath} (Live)/{i}.flac", new ParsedTrackInfo { AlbumMBId = "other", RecordingMBId = "recording-" + i });
            }

            Assert.True(Accepted());
        }

        [Fact]
        public void Accepts_AndReadsNoTags_ForOtherFoldersAndFileTypes()
        {
            GivenTagged(ArtistPath + "/Closure/1.flac", new ParsedTrackInfo { TrackMBId = "track-1" });
            GivenTagged(AlbumPath + "/cover.jpg", new ParsedTrackInfo { TrackMBId = "track-2" });

            Assert.True(Accepted());
            _tags.Verify(t => t.ReadTags(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public void Accepts_WhenTagsCannotBeRead()
        {
            _onDisk.Add(AlbumPath + "/1.flac");
            _tags.Setup(t => t.ReadTags(It.IsAny<string>())).Throws(new IOException("broken"));

            Assert.True(Accepted());
        }

        [Fact]
        public void LeavesSearchesAlone()
        {
            GivenImported();

            Assert.True(Subject().IsSatisfiedBy(_release, new AlbumSearchCriteria()).Accepted);
        }

        [Fact]
        public void LeavesPushedReleasesAndOtherProtocolsAlone()
        {
            GivenImported();
            _release.ReleaseSource = ReleaseSourceType.ReleasePush;
            Assert.True(Accepted());

            _release.ReleaseSource = ReleaseSourceType.Rss;
            _release.Release.DownloadProtocol = "UsenetDownloadProtocol";
            Assert.True(Accepted());
        }

        [Fact]
        public void WithUpgradesOn_LetsLidarrDecide_WhenItsRecordsAreComplete()
        {
            GivenImported();
            _profile.UpgradeAllowed = true;
            _tracks.Setup(t => t.TracksWithoutFiles(6574)).Returns(new List<Track>());
            _files.Setup(f => f.GetFilesByAlbum(6574)).Returns(new List<TrackFile> { new TrackFile() });

            Assert.True(Accepted());
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public void WithUpgradesOn_AcceptsOnlyBetterQuality_DuringRescan(bool ownLossy, bool accepted)
        {
            GivenImported(ownLossy ? Quality.MP3_320 : Quality.FLAC);
            _profile.UpgradeAllowed = true;

            Assert.Equal(accepted, Accepted());
        }

        [Fact]
        public void Accepts_WhenReleaseAlsoCoversAnAlbumYouDoNotHave()
        {
            GivenImported();
            _release.Albums.Add(new Album { Id = 2, Title = "Closure" });
            _tracks.Setup(t => t.GetTracksByAlbum(2)).Returns(new List<Track> { new Track { Id = 99 } });
            _history.Setup(h => h.GetByAlbum(2, It.IsAny<EntityHistoryEventType?>())).Returns(new List<EntityHistory>());

            Assert.True(Accepted());
        }

        [Fact]
        public void IsRegisteredByLidarrsOwnComposition()
        {
            var container = new Container(rules => rules.WithNzbDroneRules());
            container.AutoAddServices(new List<Assembly> { typeof(BandcampAlreadyOwnedSpecification).Assembly });

            Assert.Contains(container.GetServiceRegistrations(), r =>
                r.ServiceType == typeof(IDecisionEngineSpecification) &&
                r.ImplementationType == typeof(BandcampAlreadyOwnedSpecification));
        }

        private bool Accepted() => Subject().IsSatisfiedBy(_release, null!).Accepted;

        private BandcampAlreadyOwnedSpecification Subject() => new BandcampAlreadyOwnedSpecification(
            _history.Object, _tracks.Object, _files.Object, _tags.Object, _disk.Object, new CacheManager(), LogManager.GetCurrentClassLogger());

        private void GivenImported(Quality? quality = null)
        {
            for (var i = 1; i <= 3; i++)
            {
                GivenImport(i, $"{AlbumPath}/{i}.flac", quality ?? Quality.FLAC, DateTime.UtcNow, onDisk: true);
            }
        }

        private void GivenImport(int trackId, string path, Quality quality, DateTime date, bool onDisk)
        {
            var import = new EntityHistory { TrackId = trackId, AlbumId = 6574, Date = date, Quality = new QualityModel(quality) };
            import.Data["ImportedPath"] = path;
            _imports.Add(import);
            if (onDisk)
            {
                _onDisk.Add(path);
            }
        }

        private void GivenTagged(string path, ParsedTrackInfo tags)
        {
            tags.Quality = new QualityModel(Quality.FLAC);
            _onDisk.Add(path);
            _tags.Setup(t => t.ReadTags(path)).Returns(tags);
        }
    }
}

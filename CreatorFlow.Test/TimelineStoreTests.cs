using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class TimelineStoreTests
{
    private static (TimelineStore Store, WorkspaceFiles Files, string Root) Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-timeline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new WorkspaceFiles(root);
        return (new TimelineStore(files), files, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SaveLoad_RoundtripsVideoClipsAndAudio()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var image = store.AddImage(doc, "assets/photo.png");
            var video = store.AddVideo(doc, "assets/movie.mp4", 5.25);
            store.SetImageDuration(doc, image.Id, 2.5);
            var audio = store.SetAudio(doc, "assets/music.mp3");

            await store.SaveAsync(doc);
            var loaded = await store.LoadAsync();

            Assert.True(File.Exists(Path.Combine(root, "timeline.json")));
            Assert.Equal(2, loaded.VideoClips.Count);
            var loadedImage = loaded.VideoClips.Single(c => c.Id == image.Id);
            Assert.Equal("assets/photo.png", loadedImage.AssetPath);
            Assert.Equal(2.5, loadedImage.Duration);
            Assert.Equal(0, loadedImage.Order);
            Assert.Equal(0, loadedImage.Start);
            var loadedVideo = loaded.VideoClips.Single(c => c.Id == video.Id);
            Assert.Equal("assets/movie.mp4", loadedVideo.AssetPath);
            Assert.Equal(5.25, loadedVideo.Duration);
            Assert.Equal(1, loadedVideo.Order);
            Assert.Equal(2.5, loadedVideo.Start);
            Assert.NotNull(loaded.AudioClip);
            Assert.Equal(audio.Id, loaded.AudioClip.Id);
            Assert.Equal("assets/music.mp3", loaded.AudioClip.AssetPath);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public async Task Load_MissingFile_ReturnsEmptyDocument()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = await store.LoadAsync();

            Assert.Empty(doc.VideoClips);
            Assert.Null(doc.AudioClip);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void MoveClip_DuplicateAssetInstanceToFront_RecalculatesOrderAndStarts()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var a = store.AddImage(doc, "assets/shared.png");
            var b = store.AddImage(doc, "assets/shared.png");
            Assert.NotEqual(a.Id, b.Id);

            store.MoveClip(doc, b.Id, 0);

            Assert.Equal([b.Id, a.Id], doc.VideoClips.Select(c => c.Id).ToArray());
            Assert.Equal(0, b.Order);
            Assert.Equal(0, b.Start);
            Assert.Equal(1, a.Order);
            Assert.Equal(4, a.Start);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void MoveClip_ToEnd_RecalculatesOrderAndStarts()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var a = store.AddImage(doc, "assets/a.png");
            var b = store.AddImage(doc, "assets/b.png");
            var c = store.AddImage(doc, "assets/c.png");

            store.MoveClip(doc, a.Id, 2);

            Assert.Equal([b.Id, c.Id, a.Id], doc.VideoClips.Select(c => c.Id).ToArray());
            Assert.Equal([0, 1, 2], doc.VideoClips.Select(c => c.Order).ToArray());
            Assert.Equal([0, 4, 8], doc.VideoClips.Select(c => c.Start).ToArray());
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RemoveClip_DuplicateAssetInstance_KeepsOtherInstanceAndAsset()
    {
        var (store, _, root) = Create();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "assets"));
            var asset = Path.Combine(root, "assets", "shared.png");
            File.WriteAllText(asset, "image");
            var doc = new TimelineDocument();
            var a = store.AddImage(doc, "assets/shared.png");
            var b = store.AddImage(doc, "assets/shared.png");

            store.RemoveClip(doc, a.Id);

            var remaining = Assert.Single(doc.VideoClips);
            Assert.Equal(b.Id, remaining.Id);
            Assert.Equal(0, remaining.Order);
            Assert.Equal(0, remaining.Start);
            Assert.True(File.Exists(asset));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void SetAudio_ReplacesExistingClip_AndRemoveClipClearsIt()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var first = store.SetAudio(doc, "assets/first.mp3");
            var second = store.SetAudio(doc, "assets/second.wav");

            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(second.Id, doc.AudioClip?.Id);
            Assert.Equal("assets/second.wav", doc.AudioClip?.AssetPath);
            Assert.Equal(0, doc.AudioClip?.Order);
            Assert.Equal(0, doc.AudioClip?.Start);

            store.RemoveClip(doc, second.Id);
            Assert.Null(doc.AudioClip);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.09)]
    [InlineData(-1)]
    [InlineData(60.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void SetImageDuration_OutsideRange_ThrowsAndKeepsDuration(double duration)
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var image = store.AddImage(doc, "assets/photo.png");

            Assert.Throws<ArgumentOutOfRangeException>(
                () => store.SetImageDuration(doc, image.Id, duration));
            Assert.Equal(4, image.Duration);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(60)]
    public void SetImageDuration_RangeBoundaries_RecalculatesStarts(double duration)
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var first = store.AddImage(doc, "assets/first.png");
            var second = store.AddImage(doc, "assets/second.png");

            store.SetImageDuration(doc, first.Id, duration);

            Assert.Equal(duration, first.Duration);
            Assert.Equal(duration, second.Start);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void SetImageDuration_VideoClip_Throws()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var video = store.AddVideo(doc, "assets/movie.mp4", 5);

            Assert.Throws<ArgumentException>(
                () => store.SetImageDuration(doc, video.Id, 4));
            Assert.Equal(5, video.Duration);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AddVideo_InvalidDuration_Throws(double duration)
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();

            Assert.Throws<ArgumentOutOfRangeException>(
                () => store.AddVideo(doc, "assets/movie.mp4", duration));
            Assert.Empty(doc.VideoClips);
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("assets/a.png", MediaAssetKind.Image)]
    [InlineData("assets/a.jpg", MediaAssetKind.Image)]
    [InlineData("assets/a.jpeg", MediaAssetKind.Image)]
    [InlineData("assets/a.webp", MediaAssetKind.Image)]
    [InlineData("assets/a.bmp", MediaAssetKind.Image)]
    [InlineData("assets/a.mp4", MediaAssetKind.Video)]
    [InlineData("assets/a.webm", MediaAssetKind.Video)]
    [InlineData("assets/a.mov", MediaAssetKind.Video)]
    [InlineData("assets/a.mkv", MediaAssetKind.Video)]
    [InlineData("assets/a.mp3", MediaAssetKind.Audio)]
    [InlineData("assets/a.wav", MediaAssetKind.Audio)]
    [InlineData("assets/a.ogg", MediaAssetKind.Audio)]
    [InlineData("assets/a.m4a", MediaAssetKind.Audio)]
    [InlineData("assets/a.flac", MediaAssetKind.Audio)]
    public void GetKind_SupportedExtension_ReturnsExpectedKind(string path, MediaAssetKind expected)
    {
        Assert.Equal(expected, MediaAssetTypes.GetKind(path));
    }

    [Theory]
    [InlineData("assets/a.PNG", MediaAssetKind.Image)]
    [InlineData("assets/a.Mp4", MediaAssetKind.Video)]
    [InlineData("assets/a.FLAC", MediaAssetKind.Audio)]
    public void GetKind_ExtensionComparison_IsOrdinalIgnoreCase(string path, MediaAssetKind expected)
    {
        Assert.Equal(expected, MediaAssetTypes.GetKind(path));
    }

    [Theory]
    [InlineData("assets/a.gif")]
    [InlineData("assets/a.txt")]
    [InlineData("assets/a")]
    [InlineData("")]
    public void GetKind_UnsupportedExtension_ReturnsUnknown(string path)
    {
        Assert.Equal(MediaAssetKind.Unknown, MediaAssetTypes.GetKind(path));
    }

    [Fact]
    public void StoreOperations_WrongOrUnknownMediaKind_ThrowsWithoutChangingDocument()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();

            Assert.Throws<ArgumentException>(() => store.AddImage(doc, "assets/movie.mp4"));
            Assert.Throws<ArgumentException>(() => store.AddVideo(doc, "assets/photo.png", 5));
            Assert.Throws<ArgumentException>(() => store.SetAudio(doc, "assets/photo.png"));
            Assert.Throws<ArgumentException>(() => store.AddImage(doc, "assets/unknown.gif"));
            Assert.Empty(doc.VideoClips);
            Assert.Null(doc.AudioClip);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void StoreOperations_WorkspaceEscapes_ThrowWithoutChangingDocument()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var rooted = Path.Combine(Path.GetPathRoot(root)!, "outside.mp4");

            Assert.Throws<ArgumentException>(() => store.AddVideo(doc, "../outside.mp4", 5));
            Assert.Throws<ArgumentException>(() => store.AddVideo(doc, rooted, 5));
            Assert.Throws<ArgumentException>(() => store.AddImage(doc, "../outside.png"));
            Assert.Throws<ArgumentException>(() => store.SetAudio(doc, "../outside.mp3"));
            Assert.Empty(doc.VideoClips);
            Assert.Null(doc.AudioClip);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RecalculateStarts_SortsByOrderAndAssignsContiguousStarts()
    {
        var (store, _, root) = Create();
        try
        {
            var doc = new TimelineDocument();
            var last = new TimelineClip { AssetPath = "assets/last.png", Duration = 3, Order = 2 };
            var first = new TimelineClip { AssetPath = "assets/first.png", Duration = 2, Order = 0 };
            var middle = new TimelineClip { AssetPath = "assets/middle.png", Duration = 4, Order = 1 };
            doc.VideoClips.AddRange([last, first, middle]);

            store.RecalculateStarts(doc);

            Assert.Equal([first.Id, middle.Id, last.Id], doc.VideoClips.Select(c => c.Id).ToArray());
            Assert.Equal([0, 1, 2], doc.VideoClips.Select(c => c.Order).ToArray());
            Assert.Equal([0, 2, 6], doc.VideoClips.Select(c => c.Start).ToArray());
        }
        finally { Cleanup(root); }
    }
}

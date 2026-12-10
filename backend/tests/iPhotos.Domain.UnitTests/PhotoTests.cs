using iPhotos.Domain;

namespace iPhotos.Domain.UnitTests;

public class PhotoTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Photo NewPhoto()
    {
        var photo = Photo.Create(Guid.NewGuid(), "abc123", "photo.jpg", "image/jpeg", 1024, Now);
        photo.OriginalBlobPath = "owner/photo.jpg";
        return photo;
    }

    [Fact]
    public void Create_StartsPendingProcessing()
    {
        var photo = NewPhoto();

        photo.Id.ShouldNotBe(Guid.Empty);
        photo.ContentHash.ShouldBe("abc123");
        photo.FileName.ShouldBe("photo.jpg");
        photo.MimeType.ShouldBe("image/jpeg");
        photo.SizeBytes.ShouldBe(1024);
        photo.OriginalBlobPath.ShouldBe("owner/photo.jpg");
        photo.State.ShouldBe(PhotoState.PendingProcessing);
        photo.CreatedAt.ShouldBe(Now);
        photo.UpdatedAt.ShouldBe(Now);
        photo.Width.ShouldBeNull();
        photo.TakenAt.ShouldBeNull();
    }

    [Fact]
    public void MarkProcessing_FromPending_Succeeds()
    {
        var photo = NewPhoto();

        photo.MarkProcessing(Now.AddSeconds(1));

        photo.State.ShouldBe(PhotoState.Processing);
    }

    [Fact]
    public void MarkProcessing_FromFailed_Succeeds_AllowingRetry()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);
        photo.MarkFailed("boom", Now);

        photo.MarkProcessing(Now.AddMinutes(1));

        photo.State.ShouldBe(PhotoState.Processing);
    }

    [Fact]
    public void MarkProcessing_FromReady_Throws()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);
        photo.MarkReady(new PhotoMetadata(100, 50, null, null, null, null, null), Now);

        Should.Throw<InvalidOperationException>(() => photo.MarkProcessing(Now));
    }

    [Fact]
    public void MarkProcessing_FromProcessing_Throws()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);

        Should.Throw<InvalidOperationException>(() => photo.MarkProcessing(Now));
    }

    [Fact]
    public void MarkReady_FromProcessing_SetsIndexedMetadata()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);
        var takenAt = new DateTimeOffset(2025, 12, 25, 10, 30, 0, TimeSpan.Zero);
        var metadata = new PhotoMetadata(
            Width: 4032, Height: 3024, TakenAt: takenAt,
            CameraMake: "Google", CameraModel: "Pixel 9",
            GpsLatitude: -22.9, GpsLongitude: -43.2);

        photo.MarkReady(metadata, Now.AddSeconds(5));

        photo.State.ShouldBe(PhotoState.Ready);
        photo.Width.ShouldBe(4032);
        photo.Height.ShouldBe(3024);
        photo.TakenAt.ShouldBe(takenAt);
        photo.CameraMake.ShouldBe("Google");
        photo.CameraModel.ShouldBe("Pixel 9");
        photo.GpsLatitude.ShouldBe(-22.9);
        photo.GpsLongitude.ShouldBe(-43.2);
        photo.LastError.ShouldBeNull();
    }

    [Fact]
    public void MarkReady_WithoutProcessing_Throws()
    {
        var photo = NewPhoto();

        Should.Throw<InvalidOperationException>(
            () => photo.MarkReady(new PhotoMetadata(1, 1, null, null, null, null, null), Now));
    }

    [Fact]
    public void MarkFailed_FromProcessing_RecordsError()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);

        photo.MarkFailed("corrupt image", Now.AddSeconds(5));

        photo.State.ShouldBe(PhotoState.Failed);
        photo.LastError.ShouldBe("corrupt image");
    }

    // ── Direct-upload lifecycle (PendingUpload) ─────────────────────────────

    [Fact]
    public void CreatePendingUpload_StartsInPendingUpload()
    {
        var photo = Photo.CreatePendingUpload(Guid.NewGuid(), "abc123", "photo.jpg", "image/jpeg", 2048, Now);

        photo.State.ShouldBe(PhotoState.PendingUpload);
        photo.SizeBytes.ShouldBe(2048);
        photo.OriginalBlobPath.ShouldBeEmpty();
    }

    [Fact]
    public void MarkUploadedForProcessing_FromPendingUpload_MovesToPendingProcessing()
    {
        var photo = Photo.CreatePendingUpload(Guid.NewGuid(), "abc123", "photo.jpg", "image/jpeg", 1024, Now);

        photo.MarkUploadedForProcessing(Now.AddSeconds(3));

        photo.State.ShouldBe(PhotoState.PendingProcessing);
    }

    [Fact]
    public void MarkUploadedForProcessing_FromOtherStates_Throws()
    {
        var photo = NewPhoto();

        Should.Throw<InvalidOperationException>(() => photo.MarkUploadedForProcessing(Now));

        photo.MarkProcessing(Now);
        Should.Throw<InvalidOperationException>(() => photo.MarkUploadedForProcessing(Now));
    }

    [Fact]
    public void PendingUpload_PhotoRejectsWorkerTransitions_UntilConfirmed()
    {
        var photo = Photo.CreatePendingUpload(Guid.NewGuid(), "abc123", "photo.jpg", "image/jpeg", 1024, Now);

        Should.Throw<InvalidOperationException>(() => photo.MarkProcessing(Now));
        Should.Throw<InvalidOperationException>(
            () => photo.MarkReady(new PhotoMetadata(1, 1, null, null, null, null, null), Now));
    }

    // ── Import metadata seeding (Google Takeout) ────────────────────────────

    [Fact]
    public void SeedImportMetadata_FillsCatalogFields()
    {
        var photo = NewPhoto();
        var takenAt = new DateTimeOffset(2025, 1, 25, 20, 47, 40, TimeSpan.Zero);

        photo.SeedImportMetadata(takenAt, -23.2217, -44.7309, "  IMG_3069.JPG  ", "  Beach day ");

        photo.TakenAt.ShouldBe(takenAt);
        photo.GpsLatitude.ShouldBe(-23.2217);
        photo.GpsLongitude.ShouldBe(-44.7309);
        photo.Title.ShouldBe("IMG_3069.JPG");
        photo.Description.ShouldBe("Beach day");
    }

    [Fact]
    public void SeedImportMetadata_BlankValuesBecomeNull()
    {
        var photo = NewPhoto();

        photo.SeedImportMetadata(null, null, null, "  ", null);

        photo.Title.ShouldBeNull();
        photo.Description.ShouldBeNull();
    }

    [Fact]
    public void SeedImportMetadata_FromOtherStates_Throws()
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);

        Should.Throw<InvalidOperationException>(
            () => photo.SeedImportMetadata(null, null, null, "t", null));
    }

    [Fact]
    public void MarkReady_SeededValuesWinOverExif()
    {
        var photo = NewPhoto();
        var seededTakenAt = new DateTimeOffset(2025, 1, 25, 20, 47, 40, TimeSpan.Zero);
        photo.SeedImportMetadata(seededTakenAt, -23.2217, -44.7309, "IMG_3069.JPG", "Beach day");
        photo.MarkProcessing(Now);

        photo.MarkReady(new PhotoMetadata(
            Width: 4032, Height: 3024, TakenAt: new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero),
            CameraMake: "Apple", CameraModel: "iPhone 15",
            GpsLatitude: 1.0, GpsLongitude: 2.0), Now.AddSeconds(5));

        photo.TakenAt.ShouldBe(seededTakenAt);
        photo.GpsLatitude.ShouldBe(-23.2217);
        photo.GpsLongitude.ShouldBe(-44.7309);
        photo.Title.ShouldBe("IMG_3069.JPG");
        photo.Description.ShouldBe("Beach day");
        photo.CameraMake.ShouldBe("Apple");
        photo.CameraModel.ShouldBe("iPhone 15");
    }

    [Fact]
    public void MarkReady_PartialSeed_FillsMissingFromExif()
    {
        var photo = NewPhoto();
        photo.SeedImportMetadata(null, null, null, "title only", null);
        photo.MarkProcessing(Now);
        var exifTakenAt = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);

        photo.MarkReady(new PhotoMetadata(10, 10, exifTakenAt, "Google", "Pixel 9", -22.9, -43.2), Now);

        photo.TakenAt.ShouldBe(exifTakenAt);
        photo.GpsLatitude.ShouldBe(-22.9);
        photo.Title.ShouldBe("title only");
    }

    private Photo ReadyPhoto(DateTimeOffset? exifTakenAt, double? lat = null, double? lon = null)
    {
        var photo = NewPhoto();
        photo.MarkProcessing(Now);
        photo.MarkReady(new PhotoMetadata(10, 10, exifTakenAt, null, null, lat, lon), Now);
        return photo;
    }

    [Fact]
    public void ApplyReimportMetadata_Authoritative_UpdatesExistingValues()
    {
        var photo = ReadyPhoto(new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero), 1, 2);
        var sidecarTakenAt = new DateTimeOffset(2025, 1, 1, 10, 30, 0, TimeSpan.Zero);

        var changed = photo.ApplyReimportMetadata(
            sidecarTakenAt, takenAtAuthoritative: true, -23.2, -44.7, " Title ", null,
            authoritative: true, Now.AddMinutes(1));

        changed.ShouldBeTrue();
        photo.TakenAt.ShouldBe(sidecarTakenAt);
        photo.GpsLatitude.ShouldBe(-23.2);
        photo.GpsLongitude.ShouldBe(-44.7);
        photo.Title.ShouldBe("Title");
        photo.Description.ShouldBeNull();
        photo.UpdatedAt.ShouldBe(Now.AddMinutes(1));
    }

    [Fact]
    public void ApplyReimportMetadata_NonAuthoritative_OnlyFillsGaps()
    {
        var exifTakenAt = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var photo = ReadyPhoto(exifTakenAt);

        var changed = photo.ApplyReimportMetadata(
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), takenAtAuthoritative: false,
            -23.2, -44.7, null, null, authoritative: false, Now.AddMinutes(1));

        changed.ShouldBeTrue();
        photo.TakenAt.ShouldBe(exifTakenAt);
        photo.GpsLatitude.ShouldBe(-23.2);
    }

    [Fact]
    public void ApplyReimportMetadata_SameOrAbsentValues_ReportsNoChange()
    {
        var photo = NewPhoto();
        photo.SeedImportMetadata(Now, 1, 2, "t", "d");

        photo.ApplyReimportMetadata(Now, true, 1, 2, "t", "d", true, Now.AddMinutes(1)).ShouldBeFalse();
        photo.ApplyReimportMetadata(null, true, null, null, null, null, true, Now.AddMinutes(1)).ShouldBeFalse();

        photo.Title.ShouldBe("t");
        photo.GpsLatitude.ShouldBe(1);
        photo.UpdatedAt.ShouldBe(Now);
    }
}

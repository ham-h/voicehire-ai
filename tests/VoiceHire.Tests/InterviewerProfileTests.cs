using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VoiceHire.Application.Interviewers;
using VoiceHire.Application.Interviews;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;
using VoiceHire.Infrastructure.Identity;
using VoiceHire.Infrastructure.Persistence;

namespace VoiceHire.Tests;

public sealed class InterviewerProfileTests : IAsyncLifetime
{
    private const string Admin = "admin", Reviewer = "reviewer", Candidate = "candidate", OtherAdmin = "other-admin";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Organization _org = new() { Name = "Ours" };
    private VoiceHireDbContext _db = null!;
    private InterviewerProfileService Service => new(_db, new InterviewAccess(_db), TimeProvider.System);

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new VoiceHireDbContext(new DbContextOptionsBuilder<VoiceHireDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        var other = new Organization { Name = "Other" };
        _db.Organizations.AddRange(_org, other);
        foreach (var id in new[] { Admin, Reviewer, Candidate, OtherAdmin }) _db.Users.Add(new ApplicationUser { Id = id, UserName = id });
        _db.OrganizationMembers.AddRange(
            new OrganizationMember { OrganizationId = _org.Id, UserId = Admin, Role = OrganizationRole.Admin },
            new OrganizationMember { OrganizationId = _org.Id, UserId = Reviewer, Role = OrganizationRole.Reviewer },
            new OrganizationMember { OrganizationId = _org.Id, UserId = Candidate },
            new OrganizationMember { OrganizationId = other.Id, UserId = OtherAdmin, Role = OrganizationRole.Admin });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task Without_changes_the_default_drawing_is_used() =>
        Assert.Equal(InterviewerLook.Default, await Service.GetAsync(_org.Id, default));

    [Fact]
    public async Task Admin_changes_the_drawn_look()
    {
        await Service.SaveLookAsync(Admin, _org.Id, new(" Sam ", SkinTone.Brown, HairStyle.Headscarf, HairColor.Black, ClothesColor.Teal, Glasses: true), default);

        Assert.Equal(new InterviewerLook("Sam", SkinTone.Brown, HairStyle.Headscarf, HairColor.Black, ClothesColor.Teal, Glasses: true), await Service.GetAsync(_org.Id, default));
        Assert.Equal(["Ours"], (await Service.AdminOrganizationsAsync(Admin, default)).Select(o => o.Name));
    }

    [Theory]
    [InlineData(Reviewer)]
    [InlineData(Candidate)]
    [InlineData(OtherAdmin)]
    public async Task Only_this_organizations_admins_can_change_it(string user)
    {
        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service.SaveLookAsync(user, _org.Id, new(), default));
        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service.SavePhotoAsync(user, _org.Id, Jpeg(), true, default));
        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service.RemovePhotoAsync(user, _org.Id, default));
    }

    [Fact]
    public async Task Photo_is_shown_to_members_until_it_is_deleted()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Service.SavePhotoAsync(Admin, _org.Id, Jpeg(), hasPermission: false, default));
        await Service.SavePhotoAsync(Admin, _org.Id, Jpeg(), hasPermission: true, default);

        Assert.True((await Service.GetAsync(_org.Id, default)).ShowsPhoto);
        Assert.Equal("image/jpeg", (await Service.GetPhotoAsync(Candidate, _org.Id, default))?.ContentType);
        Assert.Null(await Service.GetPhotoAsync(OtherAdmin, _org.Id, default));

        await Service.RemovePhotoAsync(Admin, _org.Id, default);

        Assert.Equal(InterviewerLook.Default, await Service.GetAsync(_org.Id, default));
        Assert.Null(await Service.GetPhotoAsync(Candidate, _org.Id, default));
        Assert.Null((await _db.InterviewerProfiles.AsNoTracking().SingleAsync()).Photo);
        await Assert.ThrowsAsync<ArgumentException>(() => Service.SaveLookAsync(Admin, _org.Id, new(UsePhoto: true), default));
    }

    [Fact]
    public void Jpeg_keeps_the_picture_but_loses_location_comments_and_trailing_data()
    {
        var photo = PhotoCleaner.Clean(Jpeg());
        var text = Encoding.Latin1.GetString(photo.Bytes);

        Assert.DoesNotContain("SECRET", text);
        Assert.Contains("PICTURE", text);
        Assert.Contains("SECOND-SCAN", text);
        Assert.Equal([0xFF, 0xD9], photo.Bytes[^2..]);
    }

    [Fact]
    public void Png_keeps_the_picture_but_loses_text_and_trailing_data()
    {
        byte[] file = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Chunk("IHDR", [0, 0, 1, 0, 0, 0, 1, 0, 8, 2, 0, 0, 0]), .. Chunk("tEXt", "SECRET"u8), .. Chunk("eXIf", "SECRET"u8),
            .. Chunk("IDAT", "PICTURE"u8), .. Chunk("IEND", []), .. "SECRET"u8];

        var photo = PhotoCleaner.Clean(file);

        Assert.Equal("image/png", photo.ContentType);
        Assert.DoesNotContain("SECRET", Encoding.Latin1.GetString(photo.Bytes));
        Assert.Contains("PICTURE", Encoding.Latin1.GetString(photo.Bytes));
    }

    [Fact]
    public void Other_files_and_bad_photos_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean("<svg onload=alert(1)>"u8));
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean([]));
        Assert.False(PhotoCleaner.LooksLikePhoto("<script>"u8));
        Assert.True(PhotoCleaner.LooksLikePhoto(Jpeg().AsSpan(0, 8)));
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean(Jpeg()[..60]));
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean(Jpeg(width: 20)));
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean(Jpeg(width: 9000)));
        Assert.Throws<ArgumentException>(() => PhotoCleaner.Clean(new byte[PhotoCleaner.MaxBytes + 1]));
    }

    /// <summary>The structure of a progressive JPEG with metadata; the picture data is only text.</summary>
    private static byte[] Jpeg(int width = 400) =>
    [
        0xFF, 0xD8,
        .. Segment(0xE1, "Exif SECRET location"u8), .. Segment(0xFE, "SECRET comment"u8),
        .. Segment(0xC2, [8, 1, 0x90, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0]),
        .. Segment(0xDA, [1, 1, 0, 0, 63, 0]), .. "PICTURE"u8, 0xFF, 0x00, 0xFF, 0xD0, .. "MORE"u8,
        .. Segment(0xDA, [1, 1, 0, 0, 63, 0]), .. "SECOND-SCAN"u8,
        0xFF, 0xD9, .. "SECRET trailing"u8
    ];

    private static byte[] Segment(byte marker, ReadOnlySpan<byte> data) => [0xFF, marker, (byte)((data.Length + 2) >> 8), (byte)(data.Length + 2), .. data];

    private static byte[] Chunk(string type, ReadOnlySpan<byte> data) => [0, 0, 0, (byte)data.Length, .. Encoding.ASCII.GetBytes(type), .. data, 0, 0, 0, 0];
}

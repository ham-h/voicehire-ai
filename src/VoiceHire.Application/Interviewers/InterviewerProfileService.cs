using Microsoft.EntityFrameworkCore;
using VoiceHire.Application.Abstractions;
using VoiceHire.Application.Interviews;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;

namespace VoiceHire.Application.Interviewers;

/// <summary>What the interview page needs to show the interviewer. The defaults are the built-in drawing.</summary>
public sealed record InterviewerLook(
    string? Name = null, SkinTone Skin = default, HairStyle Hair = default, HairColor HairColor = default,
    ClothesColor Clothes = default, bool Glasses = false, bool Beard = false, bool UsePhoto = false, string? PhotoUrl = null)
{
    public static readonly InterviewerLook Default = new();
    public bool ShowsPhoto => UsePhoto && PhotoUrl is not null;
}

/// <summary>Only admins change how their organization's interviewer looks; every member can see it.</summary>
public class InterviewerProfileService(IAppDbContext db, InterviewAccess access, TimeProvider clock)
{
    public const int MaxNameLength = 60;

    public Task<List<Organization>> AdminOrganizationsAsync(string userId, CancellationToken ct) =>
        db.Organizations.AsNoTracking().Where(o => o.Members.Any(m => m.UserId == userId && m.Role == OrganizationRole.Admin)).OrderBy(o => o.Name).ToListAsync(ct);

    public async Task<InterviewerLook> GetAsync(Guid organizationId, CancellationToken ct) =>
        // Selects the columns one by one so the photo itself isn't read each time.
        await db.InterviewerProfiles.Where(p => p.OrganizationId == organizationId)
            .Select(p => new InterviewerLook(p.Name, p.Skin, p.Hair, p.HairColor, p.Clothes, p.Glasses, p.Beard, p.UsePhoto,
                p.PhotoId == null ? null : $"api/interviewer-photo/{organizationId}?v={p.PhotoId}"))
            .FirstOrDefaultAsync(ct) ?? InterviewerLook.Default;

    /// <summary>Null when there is no photo or the user isn't in the organization.</summary>
    public async Task<CleanPhoto?> GetPhotoAsync(string userId, Guid organizationId, CancellationToken ct)
    {
        if (!await access.IsMemberAsync(userId, organizationId, ct)) return null;
        return await db.InterviewerProfiles.Where(p => p.OrganizationId == organizationId && p.Photo != null)
            .Select(p => new CleanPhoto(p.Photo!, p.PhotoContentType!)).FirstOrDefaultAsync(ct);
    }

    public async Task SaveLookAsync(string userId, Guid organizationId, InterviewerLook look, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(look.Name) ? null : look.Name.Trim();
        if (name?.Length > MaxNameLength) throw new ArgumentException($"The name is limited to {MaxNameLength} characters.");

        var profile = await EditAsync(userId, organizationId, "interviewer.updated", ct);
        if (look.UsePhoto && profile.Photo is null) throw new ArgumentException("Upload a photo first, or choose the drawn interviewer.");
        (profile.Name, profile.Skin, profile.Hair, profile.HairColor, profile.Clothes, profile.Glasses, profile.Beard, profile.UsePhoto) =
            (name, look.Skin, look.Hair, look.HairColor, look.Clothes, look.Glasses, look.Beard, look.UsePhoto);
        await db.SaveChangesAsync(ct);
    }

    public async Task SavePhotoAsync(string userId, Guid organizationId, byte[] file, bool hasPermission, CancellationToken ct)
    {
        if (!hasPermission) throw new ArgumentException("Confirm that you have this person's permission first.");
        var photo = PhotoCleaner.Clean(file);

        var profile = await EditAsync(userId, organizationId, "interviewer.photo-added", ct);
        (profile.Photo, profile.PhotoContentType, profile.PhotoId, profile.UsePhoto) = (photo.Bytes, photo.ContentType, Guid.NewGuid(), true);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes the photo and goes back to the drawing.</summary>
    public async Task RemovePhotoAsync(string userId, Guid organizationId, CancellationToken ct)
    {
        var profile = await EditAsync(userId, organizationId, "interviewer.photo-removed", ct);
        (profile.Photo, profile.PhotoContentType, profile.PhotoId, profile.UsePhoto) = (null, null, null, false);
        await db.SaveChangesAsync(ct);
    }

    private async Task<InterviewerProfile> EditAsync(string userId, Guid organizationId, string action, CancellationToken ct)
    {
        if (!await access.IsAdminAsync(userId, organizationId, ct)) throw new InterviewNotFoundException();

        var profile = await db.InterviewerProfiles.FirstOrDefaultAsync(p => p.OrganizationId == organizationId, ct);
        if (profile is null) db.InterviewerProfiles.Add(profile = new InterviewerProfile { OrganizationId = organizationId });
        profile.UpdatedBy = userId;
        profile.UpdatedAt = clock.GetUtcNow();
        db.AuditEvents.Add(new AuditEvent { OrganizationId = organizationId, ActorUserId = userId, Action = action, EntityId = organizationId.ToString() });
        return profile;
    }
}

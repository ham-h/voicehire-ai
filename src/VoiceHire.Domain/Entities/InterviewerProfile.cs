using VoiceHire.Domain.Enums;

namespace VoiceHire.Domain.Entities;

/// <summary>How an organization's AI interviewer looks. No row means the default drawing.</summary>
public class InterviewerProfile
{
    public Guid OrganizationId { get; set; }
    public string? Name { get; set; }

    public SkinTone Skin { get; set; }
    public HairStyle Hair { get; set; }
    public HairColor HairColor { get; set; }
    public ClothesColor Clothes { get; set; }
    public bool Glasses { get; set; }
    public bool Beard { get; set; }

    /// <summary>A still photo shown instead of the drawing. Uploaded by an admin who confirmed the person's permission.</summary>
    public byte[]? Photo { get; set; }
    public string? PhotoContentType { get; set; }
    /// <summary>Changes with every upload, so browsers never show an old cached photo.</summary>
    public Guid? PhotoId { get; set; }
    public bool UsePhoto { get; set; }

    public string? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.FileData;

/// <summary>A typed value a user can set on any of their files. Workflows refer to it by id, so key and label can change.</summary>
public sealed class FieldDefinition
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string Key { get; set; }
    public required string Label { get; set; }
    /// <summary>One of <see cref="FieldTypes"/>.</summary>
    public required string Type { get; set; }
    /// <summary>The choices of a choice field, JSON array.</summary>
    public string? Options { get; set; }
    public bool ShowOnShares { get; set; }
    /// <summary>Whether search matches words in this field's values. Only text-like types are indexed.</summary>
    public bool Searchable { get; set; } = true;
    /// <summary>The plugin that declared the field, when one did.</summary>
    public string? PluginId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class FileField
{
    public Guid FileId { get; init; }
    public Guid FieldId { get; init; }
    /// <summary>The value as JSON, already normalized for the field's type.</summary>
    public required string Value { get; set; }
    /// <summary>Lowercase text for filtering: the value, or each list item on its own line between newlines.</summary>
    public string? FilterText { get; set; }
    public double? NumberValue { get; set; }
    public DateTime? DateValue { get; set; }
    /// <summary><c>user</c>, <c>api</c> or <c>workflow</c>.</summary>
    public required string Source { get; set; }
    /// <summary>Details of the source as JSON: the token, or the workflow, run and step.</summary>
    public string? Provenance { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Named text stored with a file as a blob. Names are unique per file, ignoring case.</summary>
public sealed class Attachment
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid FileId { get; init; }
    public Guid OwnerId { get; init; }
    public required string Name { get; init; }
    public required string NormalizedName { get; init; }
    /// <summary><c>text</c>, <c>markdown</c> or <c>json</c>.</summary>
    public required string Kind { get; init; }
    public Guid BlobId { get; init; }
    public Blob Blob { get; init; } = null!;
    public long Size { get; init; }
    public required string Source { get; init; }
    public string? Provenance { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public static class ProvenanceSources
{
    public const string User = "user";
    public const string Api = "api";
    public const string Assistant = "assistant";
    public const string Workflow = "workflow";
    public const string Import = "import";
    public const string Processor = "processor";

    /// <summary>A file's transcript, written only from its canonical record and never edited as an attachment.</summary>
    public const string Transcript = "transcript";
}

public static class FileDataModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<FieldDefinition>(f =>
        {
            f.ToTable("FieldDefinitions");
            f.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            f.Property(x => x.Key).HasMaxLength(FieldTypes.MaxKeyLength);
            f.Property(x => x.Label).HasMaxLength(FieldTypes.MaxLabelLength);
            f.Property(x => x.Type).HasMaxLength(20);
            f.Property(x => x.PluginId).HasMaxLength(100);
            f.HasIndex(x => new { x.OwnerId, x.Key }).IsUnique();
        });
        model.Entity<FileField>(f =>
        {
            f.ToTable("FileFields");
            f.HasKey(x => new { x.FileId, x.FieldId });
            f.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            f.HasOne<FieldDefinition>().WithMany().HasForeignKey(x => x.FieldId).OnDelete(DeleteBehavior.Cascade);
            f.Property(x => x.Source).HasMaxLength(20);
            f.HasIndex(x => new { x.FieldId, x.FilterText });
            f.HasIndex(x => new { x.FieldId, x.NumberValue });
            f.HasIndex(x => new { x.FieldId, x.DateValue });
        });
        model.Entity<Attachment>(a =>
        {
            a.ToTable("Attachments");
            a.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Restrict);
            a.HasOne(x => x.Blob).WithMany().HasForeignKey(x => x.BlobId).OnDelete(DeleteBehavior.Restrict);
            a.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            a.Property(x => x.Name).HasMaxLength(Attachments.MaxNameLength);
            a.Property(x => x.NormalizedName).HasMaxLength(Attachments.MaxNameLength);
            a.Property(x => x.Kind).HasMaxLength(20);
            a.Property(x => x.Source).HasMaxLength(20);
            a.HasIndex(x => new { x.FileId, x.NormalizedName }).IsUnique();
            a.HasIndex(x => x.BlobId);
        });
    }
}

using DatasetStudio.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DatasetStudio.Infrastructure.Persistence.Configurations;

public sealed class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    public void Configure(EntityTypeBuilder<Project> b)
    {
        b.ToTable("Projects");
        b.HasKey(x => x.Id);
        b.Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Property(x => x.Description).HasMaxLength(2000);
        b.Property(x => x.Topic).HasMaxLength(500);
        b.HasIndex(x => x.OwnerId);
        b.HasIndex(x => x.UpdatedAt);
    }
}

public sealed class DatasetSchemaConfiguration : IEntityTypeConfiguration<DatasetSchema>
{
    public void Configure(EntityTypeBuilder<DatasetSchema> b)
    {
        b.ToTable("DatasetSchemas");
        b.HasKey(x => x.Id);
        b.Property(x => x.ColumnsJson).HasColumnType("jsonb").IsRequired();
        b.HasIndex(x => new { x.ProjectId, x.Version }).IsUnique();
        b.HasOne(x => x.Project).WithMany(p => p.Schemas).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ResearchJobConfiguration : IEntityTypeConfiguration<ResearchJob>
{
    public void Configure(EntityTypeBuilder<ResearchJob> b)
    {
        b.ToTable("ResearchJobs");
        b.HasKey(x => x.Id);
        b.Property(x => x.Name).HasMaxLength(250).IsRequired();
        b.Property(x => x.Topic).HasMaxLength(1000);
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.RequestedAction).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.OptionsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.StopReason).HasMaxLength(100);
        b.Property(x => x.LastError).HasMaxLength(4000);
        b.Property(x => x.OwnerInstanceId).HasMaxLength(128);
        b.Property(x => x.Version).IsRowVersion();

        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => x.CreatedById);
        b.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
        b.HasIndex(x => x.CreatedAt);

        b.HasOne(x => x.Project).WithMany(p => p.ResearchJobs).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Schema).WithMany().HasForeignKey(x => x.SchemaId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
    }
}

public sealed class JobEventConfiguration : IEntityTypeConfiguration<JobEvent>
{
    public void Configure(EntityTypeBuilder<JobEvent> b)
    {
        b.ToTable("JobEvents");
        b.HasKey(x => x.Id);
        b.Property(x => x.Level).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.Message).HasMaxLength(4000).IsRequired();
        b.Property(x => x.Url).HasMaxLength(2048);
        b.HasIndex(x => new { x.JobId, x.Timestamp });
        b.HasOne(x => x.Job).WithMany(j => j.Events).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SourceConfiguration : IEntityTypeConfiguration<Source>
{
    public void Configure(EntityTypeBuilder<Source> b)
    {
        b.ToTable("Sources");
        b.HasKey(x => x.Id);
        b.Property(x => x.Url).HasMaxLength(2048).IsRequired();
        b.Property(x => x.NormalizedUrl).HasMaxLength(2048).IsRequired();
        b.Property(x => x.Domain).HasMaxLength(255).IsRequired();
        b.Property(x => x.DiscoveryMethod).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.DocumentKind).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.ContentType).HasMaxLength(255);
        b.Property(x => x.Title).HasMaxLength(500);
        b.Property(x => x.LastError).HasMaxLength(2000);
        b.Property(x => x.LockedBy).HasMaxLength(128);
        b.Property(x => x.ProcessingStage).HasConversion<string>().HasMaxLength(32).IsRequired().HasDefaultValue(DatasetStudio.Domain.Enums.SourceProcessingStage.Discovered);
        b.Property(x => x.CollectionMode).HasConversion<string>().HasMaxLength(32).IsRequired().HasDefaultValue(DatasetStudio.Domain.Enums.CollectionMode.WebCollection);
        b.Property(x => x.DownloadMode).HasConversion<string>().HasMaxLength(32).IsRequired().HasDefaultValue(DatasetStudio.Domain.Enums.DatasetDownloadMode.FullDataset);
        b.Property(x => x.SplitHint).HasMaxLength(32);
        b.Property(x => x.MalformedRowCount).HasDefaultValue(0);
        b.Property(x => x.License).HasMaxLength(128);
        b.Property(x => x.OriginalFileName).HasMaxLength(500);
        b.Property(x => x.ColumnsJson).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'[]'::jsonb");
        b.Property(x => x.SuitabilityJson).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'{}'::jsonb");

        b.HasIndex(x => new { x.JobId, x.NormalizedUrl }).IsUnique();
        b.HasIndex(x => new { x.JobId, x.Status, x.NextAttemptAt });
        b.HasIndex(x => new { x.JobId, x.Domain });
        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => x.DatasetCandidateId);

        b.HasOne(x => x.Project).WithMany(p => p.Sources).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Job).WithMany(j => j.Sources).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.DatasetCandidate).WithMany().HasForeignKey(x => x.DatasetCandidateId).OnDelete(DeleteBehavior.SetNull);
    }
}

public sealed class SourceFetchConfiguration : IEntityTypeConfiguration<SourceFetch>
{
    public void Configure(EntityTypeBuilder<SourceFetch> b)
    {
        b.ToTable("SourceFetches");
        b.HasKey(x => x.Id);
        b.Property(x => x.ContentType).HasMaxLength(255);
        b.Property(x => x.BytesDownloaded).HasDefaultValue(0L);
        b.Property(x => x.Sha256).HasMaxLength(64);
        b.Property(x => x.ETag).HasMaxLength(255);
        b.Property(x => x.IsPartial).HasDefaultValue(false);
        b.Property(x => x.ReusedCachedFile).HasDefaultValue(false);
        b.Property(x => x.StoragePath).HasMaxLength(500);
        b.Property(x => x.FetchMethod).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.Error).HasMaxLength(2000);
        b.HasIndex(x => new { x.SourceId, x.FetchedAt });
        b.HasIndex(x => x.Sha256);
        b.HasOne(x => x.Source).WithMany(s => s.Fetches).HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DatasetCandidateConfiguration : IEntityTypeConfiguration<DatasetCandidate>
{
    public void Configure(EntityTypeBuilder<DatasetCandidate> b)
    {
        b.ToTable("DatasetCandidates");
        b.HasKey(x => x.Id);
        b.Property(x => x.SearchTopic).HasMaxLength(500).IsRequired();
        b.Property(x => x.RequestedColumnsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.CanonicalKey).HasMaxLength(512).IsRequired();
        b.Property(x => x.Platform).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.ExternalId).HasMaxLength(512).IsRequired();
        b.Property(x => x.Title).HasMaxLength(500).IsRequired();
        b.Property(x => x.DatasetPageUrl).HasMaxLength(2048).IsRequired();
        b.Property(x => x.PrimaryDownloadUrl).HasMaxLength(2048);
        b.Property(x => x.Description).HasMaxLength(8000);
        b.Property(x => x.Relevance).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.RelevanceReason).HasMaxLength(1000);
        b.Property(x => x.Modality).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.PrimaryFormat).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.ColumnsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.FilesJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.TagsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.SampleRowsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.License).HasMaxLength(128);
        b.Property(x => x.ReviewStatus).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.ProcessingStage).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.LastError).HasMaxLength(2000);

        b.HasIndex(x => new { x.OwnerId, x.CanonicalKey }).IsUnique();
        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => new { x.OwnerId, x.UpdatedAt });
    }
}

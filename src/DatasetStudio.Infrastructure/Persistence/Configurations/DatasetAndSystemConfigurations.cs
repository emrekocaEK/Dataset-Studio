using DatasetStudio.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DatasetStudio.Infrastructure.Persistence.Configurations;

public sealed class RawRecordConfiguration : IEntityTypeConfiguration<RawRecord>
{
    public void Configure(EntityTypeBuilder<RawRecord> b)
    {
        b.ToTable("RawRecords");
        b.HasKey(x => x.Id);
        b.Property(x => x.DataJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.ExtractorKind).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => x.SourceId);
        b.HasIndex(x => new { x.ProjectId, x.ContentHash });
        b.HasOne(x => x.Project).WithMany(p => p.RawRecords).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Source).WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.SourceFetch).WithMany().HasForeignKey(x => x.SourceFetchId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DatasetRecordConfiguration : IEntityTypeConfiguration<DatasetRecord>
{
    public void Configure(EntityTypeBuilder<DatasetRecord> b)
    {
        b.ToTable("DatasetRecords");
        b.HasKey(x => x.Id);
        b.Property(x => x.DataJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.Split).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => new { x.ProjectId, x.SourceId });
        b.HasIndex(x => new { x.ProjectId, x.ContentHash });
        b.HasIndex(x => new { x.ProjectId, x.Split });
        b.HasIndex(x => new { x.ProjectId, x.IsDuplicate });
        b.HasIndex(x => x.CreatedAt);
        b.HasOne(x => x.Project).WithMany(p => p.DatasetRecords).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Source).WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.SetNull);
        b.HasOne(x => x.RawRecord).WithMany().HasForeignKey(x => x.RawRecordId).OnDelete(DeleteBehavior.SetNull);
    }
}

public sealed class FilterRunConfiguration : IEntityTypeConfiguration<FilterRun>
{
    public void Configure(EntityTypeBuilder<FilterRun> b)
    {
        b.ToTable("FilterRuns");
        b.HasKey(x => x.Id);
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.PipelineJson).HasColumnType("jsonb").IsRequired();
        b.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        b.HasOne(x => x.Project).WithMany(p => p.FilterRuns).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class QualityReportConfiguration : IEntityTypeConfiguration<QualityReport>
{
    public void Configure(EntityTypeBuilder<QualityReport> b)
    {
        b.ToTable("QualityReports");
        b.HasKey(x => x.Id);
        b.Property(x => x.ReportJson).HasColumnType("jsonb").IsRequired();
        b.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        b.HasOne(x => x.Project).WithMany(p => p.QualityReports).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DatasetVersionConfiguration : IEntityTypeConfiguration<DatasetVersion>
{
    public void Configure(EntityTypeBuilder<DatasetVersion> b)
    {
        b.ToTable("DatasetVersions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Note).HasMaxLength(500);
        b.Property(x => x.SchemaSnapshotJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.SnapshotPath).HasMaxLength(500).IsRequired();
        b.HasIndex(x => new { x.ProjectId, x.Number }).IsUnique();
        b.HasOne(x => x.Project).WithMany(p => p.Versions).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DatasetExportConfiguration : IEntityTypeConfiguration<DatasetExport>
{
    public void Configure(EntityTypeBuilder<DatasetExport> b)
    {
        b.ToTable("DatasetExports");
        b.HasKey(x => x.Id);
        b.Property(x => x.Format).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.SplitMode).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.FilePath).HasMaxLength(500).IsRequired();
        b.Property(x => x.OptionsJson).HasColumnType("jsonb").IsRequired();
        b.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        b.HasOne(x => x.Project).WithMany(p => p.Exports).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Version).WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.SetNull);
    }
}

public sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> b)
    {
        b.ToTable("AuditLogs");
        b.HasKey(x => x.Id);
        b.Property(x => x.UserName).HasMaxLength(200).IsRequired();
        b.Property(x => x.Action).HasMaxLength(120).IsRequired();
        b.Property(x => x.EntityType).HasMaxLength(100).IsRequired();
        b.Property(x => x.EntityId).HasMaxLength(128);
        b.Property(x => x.DetailsJson).HasColumnType("jsonb");
        b.Property(x => x.IpAddress).HasMaxLength(64);
        b.HasIndex(x => x.Timestamp);
        b.HasIndex(x => x.UserId);
        b.HasIndex(x => x.ProjectId);
        b.HasIndex(x => x.Action);
    }
}

public sealed class ApiUsageConfiguration : IEntityTypeConfiguration<ApiUsage>
{
    public void Configure(EntityTypeBuilder<ApiUsage> b)
    {
        b.ToTable("ApiUsages");
        b.HasKey(x => x.Id);
        b.Property(x => x.Provider).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.Operation).HasMaxLength(120).IsRequired();
        b.Property(x => x.Error).HasMaxLength(2000);
        b.Property(x => x.Credits).HasPrecision(18, 6);
        b.HasIndex(x => x.Timestamp);
        b.HasIndex(x => new { x.UserId, x.Provider });
        b.HasIndex(x => x.ProjectId);
    }
}

public sealed class ProviderCredentialConfiguration : IEntityTypeConfiguration<ProviderCredential>
{
    public void Configure(EntityTypeBuilder<ProviderCredential> b)
    {
        b.ToTable("ProviderCredentials");
        b.HasKey(x => x.Id);
        b.Property(x => x.Provider).HasConversion<string>().HasMaxLength(32).IsRequired();
        b.Property(x => x.EncryptedKey).HasMaxLength(2000).IsRequired();
        b.HasIndex(x => new { x.UserId, x.Provider }).IsUnique();
    }
}

public sealed class AppSettingConfiguration : IEntityTypeConfiguration<AppSetting>
{
    public void Configure(EntityTypeBuilder<AppSetting> b)
    {
        b.ToTable("AppSettings");
        b.HasKey(x => x.Id);
        b.Property(x => x.Key).HasMaxLength(150).IsRequired();
        b.Property(x => x.Value).HasMaxLength(4000).IsRequired();
        b.HasIndex(x => new { x.UserId, x.Key }).IsUnique().AreNullsDistinct(false);
    }
}

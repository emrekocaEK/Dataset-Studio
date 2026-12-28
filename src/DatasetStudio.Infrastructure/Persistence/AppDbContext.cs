using DatasetStudio.Domain.Entities;
using DatasetStudio.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence;

public class AppDbContext : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<DatasetSchema> DatasetSchemas => Set<DatasetSchema>();
    public DbSet<ResearchJob> ResearchJobs => Set<ResearchJob>();
    public DbSet<JobEvent> JobEvents => Set<JobEvent>();
    public DbSet<Source> Sources => Set<Source>();
    public DbSet<SourceFetch> SourceFetches => Set<SourceFetch>();
    public DbSet<DatasetCandidate> DatasetCandidates => Set<DatasetCandidate>();
    public DbSet<RawRecord> RawRecords => Set<RawRecord>();
    public DbSet<DatasetRecord> DatasetRecords => Set<DatasetRecord>();
    public DbSet<FilterRun> FilterRuns => Set<FilterRun>();
    public DbSet<QualityReport> QualityReports => Set<QualityReport>();
    public DbSet<DatasetVersion> DatasetVersions => Set<DatasetVersion>();
    public DbSet<DatasetExport> DatasetExports => Set<DatasetExport>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<ApiUsage> ApiUsages => Set<ApiUsage>();
    public DbSet<ProviderCredential> ProviderCredentials => Set<ProviderCredential>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AppUser>(b =>
        {
            b.ToTable("Users");
            b.Property(u => u.DisplayName).HasMaxLength(150).IsRequired();
            b.Property(u => u.PreferredCulture).HasMaxLength(10).HasDefaultValue("tr");
        });
        builder.Entity<IdentityRole<Guid>>().ToTable("Roles");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("UserRoles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("RoleClaims");

        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}

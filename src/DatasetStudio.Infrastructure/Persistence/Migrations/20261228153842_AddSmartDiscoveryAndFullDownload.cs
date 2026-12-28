using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DatasetStudio.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSmartDiscoveryAndFullDownload : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CollectionMode",
                table: "Sources",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "WebCollection");

            migrationBuilder.AddColumn<Guid>(
                name: "DatasetCandidateId",
                table: "Sources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DownloadMode",
                table: "Sources",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "FullDataset");

            migrationBuilder.AddColumn<long>(
                name: "ExpectedRowCount",
                table: "Sources",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ExpectedSizeBytes",
                table: "Sources",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "License",
                table: "Sources",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MalformedRowCount",
                table: "Sources",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "OriginalFileName",
                table: "Sources",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcessingStage",
                table: "Sources",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Discovered");

            migrationBuilder.AddColumn<string>(
                name: "SplitHint",
                table: "Sources",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifiedRowCount",
                table: "Sources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "BytesDownloaded",
                table: "SourceFetches",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "ETag",
                table: "SourceFetches",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPartial",
                table: "SourceFetches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ReusedCachedFile",
                table: "SourceFetches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TotalBytes",
                table: "SourceFetches",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DatasetCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    SearchTopic = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    RequestedColumnsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CanonicalKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    DatasetPageUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    PrimaryDownloadUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    Description = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    Relevance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RelevanceScore = table.Column<double>(type: "double precision", nullable: false),
                    RelevanceReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Modality = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrimaryFormat = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TotalSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    EstimatedRowCount = table.Column<long>(type: "bigint", nullable: true),
                    ColumnCount = table.Column<int>(type: "integer", nullable: false),
                    ColumnsJson = table.Column<string>(type: "jsonb", nullable: false),
                    FilesJson = table.Column<string>(type: "jsonb", nullable: false),
                    TagsJson = table.Column<string>(type: "jsonb", nullable: false),
                    SampleRowsJson = table.Column<string>(type: "jsonb", nullable: false),
                    License = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RequiresAuth = table.Column<bool>(type: "boolean", nullable: false),
                    ReviewStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProcessingStage = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ImportedRecordCount = table.Column<int>(type: "integer", nullable: false),
                    VerifiedRowCount = table.Column<int>(type: "integer", nullable: true),
                    LastError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DatasetCandidates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Sources_DatasetCandidateId",
                table: "Sources",
                column: "DatasetCandidateId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceFetches_Sha256",
                table: "SourceFetches",
                column: "Sha256");

            migrationBuilder.CreateIndex(
                name: "IX_DatasetCandidates_OwnerId_CanonicalKey",
                table: "DatasetCandidates",
                columns: new[] { "OwnerId", "CanonicalKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DatasetCandidates_OwnerId_UpdatedAt",
                table: "DatasetCandidates",
                columns: new[] { "OwnerId", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DatasetCandidates_ProjectId",
                table: "DatasetCandidates",
                column: "ProjectId");

            migrationBuilder.AddForeignKey(
                name: "FK_Sources_DatasetCandidates_DatasetCandidateId",
                table: "Sources",
                column: "DatasetCandidateId",
                principalTable: "DatasetCandidates",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Sources_DatasetCandidates_DatasetCandidateId",
                table: "Sources");

            migrationBuilder.DropTable(
                name: "DatasetCandidates");

            migrationBuilder.DropIndex(
                name: "IX_Sources_DatasetCandidateId",
                table: "Sources");

            migrationBuilder.DropIndex(
                name: "IX_SourceFetches_Sha256",
                table: "SourceFetches");

            migrationBuilder.DropColumn(
                name: "CollectionMode",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "DatasetCandidateId",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "DownloadMode",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "ExpectedRowCount",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "ExpectedSizeBytes",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "License",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "MalformedRowCount",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "OriginalFileName",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "ProcessingStage",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "SplitHint",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "VerifiedRowCount",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "BytesDownloaded",
                table: "SourceFetches");

            migrationBuilder.DropColumn(
                name: "ETag",
                table: "SourceFetches");

            migrationBuilder.DropColumn(
                name: "IsPartial",
                table: "SourceFetches");

            migrationBuilder.DropColumn(
                name: "ReusedCachedFile",
                table: "SourceFetches");

            migrationBuilder.DropColumn(
                name: "TotalBytes",
                table: "SourceFetches");
        }
    }
}

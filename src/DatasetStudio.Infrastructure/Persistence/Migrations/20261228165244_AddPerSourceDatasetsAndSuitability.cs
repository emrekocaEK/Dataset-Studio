using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DatasetStudio.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPerSourceDatasetsAndSuitability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ColumnsJson",
                table: "Sources",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "SuitabilityJson",
                table: "Sources",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'{}'::jsonb");

            migrationBuilder.AddColumn<Guid>(
                name: "SourceId",
                table: "DatasetRecords",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DatasetRecords_ProjectId_SourceId",
                table: "DatasetRecords",
                columns: new[] { "ProjectId", "SourceId" });

            migrationBuilder.CreateIndex(
                name: "IX_DatasetRecords_SourceId",
                table: "DatasetRecords",
                column: "SourceId");

            migrationBuilder.AddForeignKey(
                name: "FK_DatasetRecords_Sources_SourceId",
                table: "DatasetRecords",
                column: "SourceId",
                principalTable: "Sources",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.Sql("""
                UPDATE "DatasetRecords" d
                SET "SourceId" = r."SourceId"
                FROM "RawRecords" r
                WHERE d."RawRecordId" = r."Id" AND d."SourceId" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DatasetRecords_Sources_SourceId",
                table: "DatasetRecords");

            migrationBuilder.DropIndex(
                name: "IX_DatasetRecords_ProjectId_SourceId",
                table: "DatasetRecords");

            migrationBuilder.DropIndex(
                name: "IX_DatasetRecords_SourceId",
                table: "DatasetRecords");

            migrationBuilder.DropColumn(
                name: "ColumnsJson",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "SuitabilityJson",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "SourceId",
                table: "DatasetRecords");
        }
    }
}

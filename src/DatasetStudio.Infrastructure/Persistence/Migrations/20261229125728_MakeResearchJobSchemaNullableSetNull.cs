using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DatasetStudio.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MakeResearchJobSchemaNullableSetNull : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ResearchJobs_DatasetSchemas_SchemaId",
                table: "ResearchJobs");

            migrationBuilder.AlterColumn<Guid>(
                name: "SchemaId",
                table: "ResearchJobs",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.Sql("""
                UPDATE "ResearchJobs" j
                SET "SchemaId" = NULL
                WHERE j."SchemaId" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM "DatasetSchemas" s WHERE s."Id" = j."SchemaId");
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_ResearchJobs_DatasetSchemas_SchemaId",
                table: "ResearchJobs",
                column: "SchemaId",
                principalTable: "DatasetSchemas",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ResearchJobs_DatasetSchemas_SchemaId",
                table: "ResearchJobs");

            migrationBuilder.AlterColumn<Guid>(
                name: "SchemaId",
                table: "ResearchJobs",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ResearchJobs_DatasetSchemas_SchemaId",
                table: "ResearchJobs",
                column: "SchemaId",
                principalTable: "DatasetSchemas",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}

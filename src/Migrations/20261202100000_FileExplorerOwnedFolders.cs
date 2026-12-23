using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Audorix.Platform.Api.Storage.Migrations;

[DbContext(typeof(FileExplorerDbContext))]
[Migration("20261202100000_FileExplorerOwnedFolders")]
public sealed class FileExplorerOwnedFolders : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "FileExplorerFolders",
            columns: table => new
            {
                TenantId = table.Column<Guid>(nullable: false),
                ProviderId = table.Column<string>(maxLength: 80, nullable: false),
                Path = table.Column<string>(maxLength: 1000, nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_FileExplorerFolders", row => new { row.TenantId, row.ProviderId, row.Path }));

        migrationBuilder.CreateIndex(name: "IX_FileExplorerFolders_TenantId_ProviderId_Path",
            table: "FileExplorerFolders", columns: new[] { "TenantId", "ProviderId", "Path" }, unique: true);

        migrationBuilder.Sql("""
            INSERT INTO "FileExplorerFolders" ("TenantId", "ProviderId", "Path", "CreatedUtc")
            SELECT source."TenantId", source."ProviderId", source."Path", source."CreatedUtc"
            FROM "PlatformFileFolders" AS source
            WHERE NOT EXISTS (
                SELECT 1 FROM "FileExplorerFolders" AS target
                WHERE target."TenantId" = source."TenantId"
                  AND target."ProviderId" = source."ProviderId"
                  AND target."Path" = source."Path");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Folder rows can be created, renamed, moved or deleted after adoption. Rebuild the legacy
        // table from the module's current view before removing the module-owned table.
        migrationBuilder.Sql("DELETE FROM \"PlatformFileFolders\";");
        migrationBuilder.Sql("""
            INSERT INTO "PlatformFileFolders" ("TenantId", "ProviderId", "Path", "CreatedUtc")
            SELECT "TenantId", "ProviderId", "Path", "CreatedUtc" FROM "FileExplorerFolders";
            """);
        migrationBuilder.DropTable(name: "FileExplorerFolders");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileExplorerFolderEntity>(entity =>
        {
            entity.ToTable("FileExplorerFolders");
            entity.HasKey(folder => new { folder.TenantId, folder.ProviderId, folder.Path });
            entity.Property(folder => folder.ProviderId).HasMaxLength(80).IsRequired();
            entity.Property(folder => folder.Path).HasMaxLength(1000).IsRequired();
            entity.HasIndex(folder => new { folder.TenantId, folder.ProviderId, folder.Path }).IsUnique();
        });
    }
}

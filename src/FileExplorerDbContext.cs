using Microsoft.EntityFrameworkCore;

namespace Audorix.Platform.Api.Storage;

public sealed class FileExplorerFolderEntity
{
    public Guid TenantId { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class FileExplorerDbContext(DbContextOptions<FileExplorerDbContext> options) : DbContext(options)
{
    public DbSet<FileExplorerFolderEntity> Folders => Set<FileExplorerFolderEntity>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<FileExplorerFolderEntity>(entity =>
        {
            entity.ToTable("FileExplorerFolders");
            entity.HasKey(folder => new { folder.TenantId, folder.ProviderId, folder.Path });
            entity.Property(folder => folder.ProviderId).HasMaxLength(80).IsRequired();
            entity.Property(folder => folder.Path).HasMaxLength(1000).IsRequired();
            entity.HasIndex(folder => new { folder.TenantId, folder.ProviderId, folder.Path }).IsUnique();
        });
    }
}

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Audorix.Platform.Api.Authorization;
using Audorix.Platform.Api.Features;
using Audorix.Platform.Api.Modules;
using Audorix.Platform.Api.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Audorix.Platform.Api.Storage;

public sealed record PlatformFileExplorerItem(string Id, string Name, string Kind, string? ContentType,
    long? Length, DateTimeOffset? ModifiedUtc, string? FolderId, bool CanRead = false, bool CanMove = false,
    bool CanRename = false, bool CanDelete = false, bool CanUpload = false, bool CanPreview = false, bool CanCopy = false);
public sealed record PlatformFileExplorerPage(string ProviderId, string FolderId, string FolderName, int Page, int PageSize,
    int Total, bool CanUpload, bool CanMove, bool CanCreateFolder, IReadOnlyList<PlatformFileExplorerItem> Items);
public sealed record PlatformFileExplorerSource(string Id, string Name, string RootFolderId, bool IsConnector = false);
public sealed record PlatformFileExplorerAccess(bool CanView, IReadOnlyList<PlatformFileExplorerSource> Sources);
public sealed record PlatformFileMoveRequest(string DestinationProviderId, string DestinationFolderId);
public sealed record PlatformFileCopyRequest(string DestinationProviderId, string DestinationFolderId, string? NewName = null);
public sealed record PlatformFileRenameRequest(string Name);
public sealed record PlatformFileCreateFolderRequest(string ProviderId, string ParentFolderId, string Name);
public sealed record PlatformFileFolderMoveRequest(string ProviderId, string DestinationProviderId, string DestinationFolderId);

/// <summary>Permission-aware file operations over the platform's managed object index.</summary>
public sealed class PlatformFileExplorerService(
    PlatformDbContext db,
    FileExplorerDbContext explorerDb,
    PlatformObjectStorageProviderRegistry providers,
    PlatformObjectStorageService objectStorage,
    PlatformTenantRequestScope tenantScope,
    FeaturePolicyResolver featurePolicy,
    IAccessControlSnapshotStore snapshots,
    AccessControlEvaluator evaluator,
    IHttpContextAccessor httpContextAccessor,
    IPlatformAuditWriter auditWriter)
{
    private const int MaximumPageSize = 100;
    public const long MaximumTextPreviewBytes = 2 * 1024 * 1024;
    private const string ProviderResource = "files-provider";
    private const string FolderResource = "files-folder";
    private const string FileResource = "files-file";
    private AccessControlSnapshot? _requestSnapshot;
    private string? _requestSnapshotUserId;

    public string RootFolderId(Guid tenantId, string providerId) => FolderId(tenantId, providerId, string.Empty);

    public async Task<PlatformFileExplorerPage?> ListAsync(string providerId, string? requestedFolderId, string? search, int page,
        int pageSize, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!providers.TryResolve(providerId, out var provider))
        {
            await AuditAsync(tenantId, providerId, "files.list", requestedFolderId ?? "root", false, cancellationToken);
            return null;
        }
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return null;
        var folderId = string.IsNullOrWhiteSpace(requestedFolderId) ? RootFolderId(tenantId, providerId) : requestedFolderId;
        var rows = await ManagedObjects(tenantId, providerId).OrderBy(item => item.FolderPath).ThenBy(item => item.FileName)
            .Select(item => new { item.Id, item.FileName, item.FolderPath, item.ContentType, item.Length, item.CreatedUtc })
            .ToArrayAsync(cancellationToken);
        var explicitFolderPaths = await explorerDb.Folders.AsNoTracking()
            .Where(folder => folder.TenantId == tenantId && folder.ProviderId == providerId)
            .Select(folder => folder.Path).ToArrayAsync(cancellationToken);
        var paths = EnumerateFolders(rows.Select(row => row.FolderPath).Concat(explicitFolderPaths));
        var currentPath = paths.FirstOrDefault(path => FolderId(tenantId, providerId, path) == folderId);
        if (currentPath is null) return null;

        var canListContents = await HasPermissionAsync("tenant.files.view", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        if (!canListContents &&
            !await HasVisibleDescendantAsync(tenantId, providerId, currentPath, paths, cancellationToken))
        {
            await AuditAsync(tenantId, providerId, "files.list", folderId, false, cancellationToken);
            return null;
        }

        var prefix = currentPath.Length == 0 ? string.Empty : currentPath + "/";
        var folders = paths
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length)
            .Select(path => path[prefix.Length..].Split('/')[0])
            .Where(name => string.IsNullOrWhiteSpace(search) || name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name =>
            {
                var path = currentPath.Length == 0 ? name : $"{currentPath}/{name}";
                var id = FolderId(tenantId, providerId, path);
                return (Path: path, Item: new PlatformFileExplorerItem(id, name, "folder", null, null, null, id));
            }).ToArray();

        var fileRows = new List<PlatformFileExplorerItem>();
        if (canListContents)
        {
            foreach (var row in rows.Where(row => string.Equals(row.FolderPath, currentPath, StringComparison.Ordinal) &&
                                                  (string.IsNullOrWhiteSpace(search) ||
                                                   (row.FileName ?? row.Id.ToString("N")).Contains(search, StringComparison.OrdinalIgnoreCase))))
            {
                var itemId = row.Id.ToString("N");
                if (!await HasPermissionAsync("tenant.files.view", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, folderId), (FileResource, itemId)], cancellationToken))
                    continue;
                fileRows.Add(new PlatformFileExplorerItem(itemId, row.FileName ?? itemId,
                    "file", row.ContentType, row.Length, row.CreatedUtc, folderId));
            }
        }
        var orderedFolders = new List<PlatformFileExplorerItem>();
        foreach (var folder in folders)
            if (await HasVisibleDescendantAsync(tenantId, providerId, folder.Path, paths, cancellationToken)) orderedFolders.Add(folder.Item);
        var ordered = orderedFolders.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Concat(fileRows.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        var safePage = Math.Clamp(page, 1, 1_000_000);
        var safePageSize = Math.Clamp(pageSize, 1, MaximumPageSize);
        var authorized = ordered;

        await AuditAsync(tenantId, providerId, "files.list", folderId, true, cancellationToken);
        var folderName = currentPath.Length == 0 ? "Files" : currentPath.Split('/')[^1];
        var canUpload = await HasPermissionAsync("tenant.files.upload", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        var canMove = await HasPermissionAsync("tenant.files.move", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        var canCreateFolder = await HasPermissionAsync("tenant.files.create-folder", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        var pageItems = authorized.Skip((safePage - 1) * safePageSize).Take(safePageSize).ToArray();
        for (var index = 0; index < pageItems.Length; index++)
        {
            var item = pageItems[index];
            if (item.Kind == "folder")
            {
                var folderPath = currentPath.Length == 0 ? item.Name : $"{currentPath}/{item.Name}";
                var folderPrefix = folderPath + "/";
                var isEmpty = !rows.Any(row => row.FolderPath == folderPath || row.FolderPath.StartsWith(folderPrefix, StringComparison.Ordinal)) &&
                    !explicitFolderPaths.Any(path => path.StartsWith(folderPrefix, StringComparison.Ordinal));
                pageItems[index] = item with
                {
                    CanUpload = await HasPermissionAsync("tenant.files.upload", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, item.Id)], cancellationToken),
                    CanMove = await HasPermissionAsync("tenant.files.move", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, item.Id)], cancellationToken),
                    CanRename = await HasPermissionAsync("tenant.files.rename-folder", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, item.Id)], cancellationToken) &&
                        await HasPermissionAsync("tenant.files.rename-folder", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken),
                    CanDelete = isEmpty && await HasPermissionAsync("tenant.files.delete-folder", tenantId,
                        [(ProviderResource, provider.ProviderId), (FolderResource, item.Id)], cancellationToken)
                };
                continue;
            }
            var resourceScope = new[] { (ProviderResource, provider.ProviderId), (FolderResource, folderId), (FileResource, item.Id) };
            pageItems[index] = item with
            {
                CanRead = await HasPermissionAsync("tenant.files.read", tenantId, resourceScope, cancellationToken),
                CanPreview = CanPreview(item.ContentType, item.Length) && await HasPermissionAsync("tenant.files.read", tenantId, resourceScope, cancellationToken),
                CanMove = await HasPermissionAsync("tenant.files.move", tenantId, resourceScope, cancellationToken),
                CanRename = await HasPermissionAsync("tenant.files.rename", tenantId, resourceScope, cancellationToken),
                CanDelete = await HasPermissionAsync("tenant.files.delete", tenantId, resourceScope, cancellationToken),
                CanCopy = canUpload && await HasPermissionAsync("tenant.files.copy", tenantId, resourceScope, cancellationToken)
            };
        }
        return new(providerId, folderId, folderName, safePage, safePageSize, authorized.Length, canUpload, canMove, canCreateFolder, pageItems);
    }

    public async Task<PlatformFileExplorerAccess> GetAccessAsync(CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled)
            return new(false, []);
        var sources = new List<PlatformFileExplorerSource>();
        foreach (var provider in providers.Providers)
        {
            var root = RootFolderId(tenantId, provider.ProviderId);
            var canView = await HasPermissionAsync("tenant.files.view", tenantId,
                [(ProviderResource, provider.ProviderId), (FolderResource, root)], cancellationToken);
            if (!canView)
            {
                var folderPaths = await ManagedObjects(tenantId, provider.ProviderId).Select(item => item.FolderPath).Distinct().ToArrayAsync(cancellationToken);
                var explicitPaths = await explorerDb.Folders.AsNoTracking()
                    .Where(folder => folder.TenantId == tenantId && folder.ProviderId == provider.ProviderId)
                    .Select(folder => folder.Path).ToArrayAsync(cancellationToken);
                foreach (var path in EnumerateFolders(folderPaths.Concat(explicitPaths)).Where(path => path.Length > 0))
                {
                    var folder = FolderId(tenantId, provider.ProviderId, path);
                    if (await HasPermissionAsync("tenant.files.view", tenantId,
                            [(ProviderResource, provider.ProviderId), (FolderResource, folder)], cancellationToken))
                    {
                        canView = true;
                        break;
                    }
                }
            }
            await AuditAsync(tenantId, provider.ProviderId, "files.sources.list", "sources", canView, cancellationToken);
            if (canView) sources.Add(new(provider.ProviderId, provider.ProviderId, root));
        }
        return new(sources.Count > 0, sources);
    }

    public async Task<(StoredObjectEntity? Item, bool Allowed)> GetReadableAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return (null, false);
        var item = await ManagedObjects(tenantId).SingleOrDefaultAsync(row => row.Id == itemId, cancellationToken);
        if (item is null)
        {
            await AuditAsync(tenantId, "unknown", "files.read", itemId.ToString("N"), false, cancellationToken);
            return (null, false);
        }
        if (!providers.TryResolve(item.ProviderId, out _))
        {
            await AuditAsync(tenantId, item.ProviderId, "files.read", itemId.ToString("N"), false, cancellationToken);
            return (null, false);
        }
        var folderId = FolderId(tenantId, item.ProviderId, item.FolderPath);
        var allowed = await HasPermissionAsync("tenant.files.read", tenantId,
            [(ProviderResource, item.ProviderId), (FolderResource, folderId), (FileResource, item.Id.ToString("N"))], cancellationToken);
        await AuditAsync(tenantId, item.ProviderId, "files.read", item.Id.ToString("N"), allowed, cancellationToken);
        return (allowed ? item : null, allowed);
    }

    public async Task<bool> CreateFolderAsync(string providerId, string parentFolderId, string name, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return false;
        if (!providers.TryResolve(providerId, out var provider) || !IsValidFolderName(name))
        {
            await AuditAsync(tenantId, providerId, "files.folder.create", parentFolderId, false, cancellationToken);
            return false;
        }
        var parentPath = await ResolveFolderAsync(tenantId, providerId, parentFolderId, cancellationToken);
        var allowed = parentPath is not null && await HasPermissionAsync("tenant.files.create-folder", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, parentFolderId)], cancellationToken);
        if (!allowed)
        {
            await AuditAsync(tenantId, providerId, "files.folder.create", parentFolderId, false, cancellationToken);
            return false;
        }
        var path = parentPath!.Length == 0 ? name : $"{parentPath}/{name}";
        if (path.Length > 1000 || await FolderPathExistsAsync(tenantId, providerId, path, cancellationToken))
        {
            await AuditAsync(tenantId, providerId, "files.folder.create", parentFolderId, false, cancellationToken);
            return false;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await explorerDb.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
        explorerDb.Folders.Add(new FileExplorerFolderEntity
        {
            TenantId = tenantId, ProviderId = provider.ProviderId, Path = path, CreatedUtc = DateTimeOffset.UtcNow
        });
        await explorerDb.SaveChangesAsync(cancellationToken);
        await AuditAsync(tenantId, providerId, "files.folder.create", FolderId(tenantId, providerId, path), true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RenameFolderAsync(string providerId, string folderId, string name, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled || !IsValidFolderName(name)) return false;
        var path = await ResolveFolderAsync(tenantId, providerId, folderId, cancellationToken);
        if (path is null || path.Length == 0 || !providers.TryResolve(providerId, out var provider)) return false;
        var parentPath = path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty;
        var parentId = FolderId(tenantId, providerId, parentPath);
        var allowed = await HasPermissionAsync("tenant.files.rename-folder", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken) &&
            await HasPermissionAsync("tenant.files.rename-folder", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, parentId)], cancellationToken);
        var newPath = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
        if (!allowed || newPath.Length > 1000 || !string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase) &&
            await FolderPathExistsAsync(tenantId, providerId, newPath, cancellationToken))
        {
            await AuditAsync(tenantId, providerId, "files.folder.rename", folderId, false, cancellationToken);
            return false;
        }
        await RewriteFolderPrefixAsync(tenantId, providerId, path, newPath, cancellationToken);
        await AuditAsync(tenantId, providerId, "files.folder.rename", folderId, true, cancellationToken,
            new { destinationFolderId = parentId, newFolderId = FolderId(tenantId, providerId, newPath) });
        return true;
    }

    public async Task<bool> MoveFolderAsync(string providerId, string folderId, string destinationFolderId, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled || !providers.TryResolve(providerId, out var provider)) return false;
        var sourcePath = await ResolveFolderAsync(tenantId, providerId, folderId, cancellationToken);
        var destinationPath = await ResolveFolderAsync(tenantId, providerId, destinationFolderId, cancellationToken);
        if (sourcePath is null || sourcePath.Length == 0 || destinationPath is null)
        {
            await AuditAsync(tenantId, providerId, "files.folder.move", folderId, false, cancellationToken);
            return false;
        }
        var sourcePrefix = sourcePath + "/";
        if (destinationPath == sourcePath || destinationPath.StartsWith(sourcePrefix, StringComparison.Ordinal))
        {
            await AuditAsync(tenantId, providerId, "files.folder.move", folderId, false, cancellationToken);
            return false;
        }
        var sourceAllowed = await HasPermissionAsync("tenant.files.move", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        var destinationAllowed = await HasPermissionAsync("tenant.files.move", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, destinationFolderId)], cancellationToken);
        var leaf = sourcePath.Split('/')[^1];
        var newPath = destinationPath.Length == 0 ? leaf : $"{destinationPath}/{leaf}";
        if (!sourceAllowed || !destinationAllowed || await FolderPathExistsAsync(tenantId, providerId, newPath, cancellationToken))
        {
            await AuditAsync(tenantId, providerId, "files.folder.move", folderId, false, cancellationToken);
            return false;
        }
        await RewriteFolderPrefixAsync(tenantId, providerId, sourcePath, newPath, cancellationToken);
        await AuditAsync(tenantId, providerId, "files.folder.move", folderId, true, cancellationToken,
            new { destinationFolderId, newFolderId = FolderId(tenantId, providerId, newPath) });
        return true;
    }

    public async Task<bool> DeleteFolderAsync(string providerId, string folderId, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled || !providers.TryResolve(providerId, out var provider)) return false;
        var path = await ResolveFolderAsync(tenantId, providerId, folderId, cancellationToken);
        if (path is null || path.Length == 0) return false;
        var prefix = path + "/";
        var hasFiles = await ManagedObjects(tenantId, providerId).AnyAsync(file => file.FolderPath == path || file.FolderPath.StartsWith(prefix), cancellationToken);
        var hasChildFolders = await explorerDb.Folders.AsNoTracking().AnyAsync(folder => folder.TenantId == tenantId &&
            folder.ProviderId == providerId && folder.Path.StartsWith(prefix), cancellationToken);
        var allowed = await HasPermissionAsync("tenant.files.delete-folder", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        if (hasFiles || hasChildFolders || !allowed)
        {
            await AuditAsync(tenantId, providerId, "files.folder.delete", folderId, false, cancellationToken);
            return false;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await explorerDb.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
        await explorerDb.Folders.Where(folder => folder.TenantId == tenantId && folder.ProviderId == providerId && folder.Path == path)
            .ExecuteDeleteAsync(cancellationToken);
        await AuditAsync(tenantId, providerId, "files.folder.delete", folderId, true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task RewriteFolderPrefixAsync(Guid tenantId, string providerId, string oldPath, string newPath,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await explorerDb.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
        var prefix = oldPath + "/";
        var files = await ManagedObjectsTracked(tenantId).Where(file => file.ProviderId == providerId &&
            (file.FolderPath == oldPath || file.FolderPath.StartsWith(prefix))).ToArrayAsync(cancellationToken);
        foreach (var file in files)
            file.FolderPath = file.FolderPath == oldPath ? newPath : newPath + file.FolderPath[oldPath.Length..];
        var folders = await explorerDb.Folders.AsNoTracking().Where(folder => folder.TenantId == tenantId && folder.ProviderId == providerId &&
            (folder.Path == oldPath || folder.Path.StartsWith(prefix))).ToArrayAsync(cancellationToken);
        await explorerDb.Folders.Where(folder => folder.TenantId == tenantId && folder.ProviderId == providerId &&
            (folder.Path == oldPath || folder.Path.StartsWith(prefix))).ExecuteDeleteAsync(cancellationToken);
        var relocated = folders.Select(folder => new FileExplorerFolderEntity
        {
            TenantId = tenantId, ProviderId = providerId,
            Path = folder.Path == oldPath ? newPath : newPath + folder.Path[oldPath.Length..],
            CreatedUtc = folder.CreatedUtc
        }).ToArray();
        if (relocated.Length == 0) relocated = [new FileExplorerFolderEntity { TenantId = tenantId, ProviderId = providerId, Path = newPath }];
        explorerDb.Folders.AddRange(relocated);
        await db.SaveChangesAsync(cancellationToken);
        await explorerDb.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<bool> FolderPathExistsAsync(Guid tenantId, string providerId, string path, CancellationToken cancellationToken)
    {
        var prefix = path + "/";
        return await explorerDb.Folders.AsNoTracking().AnyAsync(folder => folder.TenantId == tenantId && folder.ProviderId == providerId &&
                (folder.Path == path || folder.Path.StartsWith(prefix)), cancellationToken) ||
            await ManagedObjects(tenantId, providerId).AnyAsync(file => file.FolderPath == path || file.FolderPath.StartsWith(prefix), cancellationToken);
    }

    private static bool IsValidFolderName(string name) => name is { Length: > 0 and <= 180 } && name is not "." and not ".." &&
        !name.Any(character => char.IsControl(character) || character is '/' or '\\');

    public static bool IsTextPreviewable(string? contentType) => NormalizeMediaType(contentType) is
        "text/plain" or "text/csv" or "application/csv" or "application/json" or "text/json" or
        "application/xml" or "text/xml" or "text/markdown" or "text/x-markdown" or "text/yaml" or "application/yaml";

    public static bool IsOfficePreviewable(string? contentType) => PlatformOfficePreviewService.IsSupported(contentType);

    public static bool IsPreviewable(string? contentType) => IsTextPreviewable(contentType) || IsOfficePreviewable(contentType) || NormalizeMediaType(contentType) is
        "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "application/pdf";

    public static bool CanPreview(string? contentType, long? length) => IsPreviewable(contentType) &&
        (!IsTextPreviewable(contentType) || length is >= 0 and <= MaximumTextPreviewBytes) &&
        (!IsOfficePreviewable(contentType) || length is >= 0 and <= PlatformOfficePreviewService.MaximumCompressedBytes);

    private static string? NormalizeMediaType(string? contentType) =>
        string.IsNullOrWhiteSpace(contentType) ? null : contentType.Split(';', 2)[0].Trim().ToLowerInvariant();

    public static async Task<byte[]?> ReadBoundedTextPreviewAsync(Stream content, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await content.ReadAsync(buffer, cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > MaximumTextPreviewBytes) return null;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    public async Task<bool> UploadAsync(string providerId, string folderId, string fileName, string contentType, Stream content,
        CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return false;
        if (!providers.TryResolve(providerId, out var provider))
        {
            await AuditAsync(tenantId, providerId, "files.upload", folderId, false, cancellationToken);
            return false;
        }
        var path = await ResolveFolderAsync(tenantId, providerId, folderId, cancellationToken);
        if (path is null)
        {
            await AuditAsync(tenantId, providerId, "files.upload", folderId, false, cancellationToken);
            return false;
        }
        var allowed = await HasPermissionAsync("tenant.files.upload", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, folderId)], cancellationToken);
        if (!allowed)
        {
            await AuditAsync(tenantId, providerId, "files.upload", folderId, false, cancellationToken);
            return false;
        }

        var id = Guid.NewGuid();
        await objectStorage.StoreAsync(tenantId, id, contentType, content, cancellationToken, fileName, path, providerId);
        await AuditAsync(tenantId, providerId, "files.upload", id.ToString("N"), true, cancellationToken);
        return true;
    }

    public async Task<bool> MoveAsync(Guid fileId, string destinationProviderId, string destinationFolderId, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return false;
        var file = await ManagedObjectsTracked(tenantId).SingleOrDefaultAsync(row => row.Id == fileId, cancellationToken);
        var destinationPath = await ResolveFolderAsync(tenantId, destinationProviderId, destinationFolderId, cancellationToken);
        if (file is null || destinationPath is null)
        {
            await AuditAsync(tenantId, destinationProviderId, "files.move", fileId.ToString("N"), false, cancellationToken);
            return false;
        }
        var sourceFolderId = FolderId(tenantId, file.ProviderId, file.FolderPath);
        if (!string.Equals(file.ProviderId, destinationProviderId, StringComparison.OrdinalIgnoreCase))
        {
            await AuditAsync(tenantId, file.ProviderId, "files.move", file.Id.ToString("N"), false, cancellationToken);
            return false;
        }
        if (!providers.TryResolve(file.ProviderId, out var provider)) return false;
        var sourceAllowed = await HasPermissionAsync("tenant.files.move", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, sourceFolderId), (FileResource, file.Id.ToString("N"))], cancellationToken);
        var destinationAllowed = await HasPermissionAsync("tenant.files.move", tenantId,
            [(ProviderResource, provider.ProviderId), (FolderResource, destinationFolderId)], cancellationToken);
        if (!sourceAllowed || !destinationAllowed)
        {
            await AuditAsync(tenantId, provider.ProviderId, "files.move", file.Id.ToString("N"), false, cancellationToken);
            return false;
        }

        file.FolderPath = destinationPath;
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(tenantId, provider.ProviderId, "files.move", file.Id.ToString("N"), true, cancellationToken,
            new { sourceFolderId, destinationFolderId });
        return true;
    }

    /// <summary>Copies a managed file after independently authorizing source copy and destination upload.</summary>
    public async Task<Guid?> CopyAsync(Guid fileId, string destinationProviderId, string destinationFolderId,
        string? newName, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return null;
        var file = await ManagedObjects(tenantId).SingleOrDefaultAsync(row => row.Id == fileId, cancellationToken);
        var destinationPath = await ResolveFolderAsync(tenantId, destinationProviderId, destinationFolderId, cancellationToken);
        var targetName = string.IsNullOrWhiteSpace(newName) ? file?.FileName : newName.Trim();
        if (file is null || destinationPath is null || !IsValidManagedFileName(targetName) ||
            !providers.TryResolve(file.ProviderId, out _) || !providers.TryResolve(destinationProviderId, out _))
        {
            await AuditAsync(tenantId, destinationProviderId, "files.copy", fileId.ToString("N"), false, cancellationToken);
            return null;
        }

        var sourceFolderId = FolderId(tenantId, file.ProviderId, file.FolderPath);
        var sourceAllowed = await HasPermissionAsync("tenant.files.copy", tenantId,
            [(ProviderResource, file.ProviderId), (FolderResource, sourceFolderId), (FileResource, file.Id.ToString("N"))], cancellationToken);
        var destinationAllowed = await HasPermissionAsync("tenant.files.upload", tenantId,
            [(ProviderResource, destinationProviderId), (FolderResource, destinationFolderId)], cancellationToken);
        if (!sourceAllowed || !destinationAllowed)
        {
            await AuditAsync(tenantId, file.ProviderId, "files.copy", file.Id.ToString("N"), false, cancellationToken,
                new { destinationProviderId, destinationFolderId });
            return null;
        }

        await using var content = await objectStorage.OpenReadAsync(tenantId, file.Id, cancellationToken);
        if (content is null)
        {
            await AuditAsync(tenantId, file.ProviderId, "files.copy", file.Id.ToString("N"), false, cancellationToken);
            return null;
        }
        var copyId = Guid.NewGuid();
        await objectStorage.StoreAsync(tenantId, copyId, file.ContentType, content, cancellationToken,
            targetName, destinationPath, destinationProviderId);
        await AuditAsync(tenantId, destinationProviderId, "files.copy", copyId.ToString("N"), true, cancellationToken,
            new { sourceFileId = file.Id, destinationFolderId, fileName = targetName });
        return copyId;
    }

    public async Task<bool> RenameAsync(Guid fileId, string name, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return false;
        var file = await ManagedObjectsTracked(tenantId).SingleOrDefaultAsync(row => row.Id == fileId, cancellationToken);
        if (file is null)
        {
            await AuditAsync(tenantId, "unknown", "files.rename", fileId.ToString("N"), false, cancellationToken);
            return false;
        }
        if (!providers.TryResolve(file.ProviderId, out _))
        {
            await AuditAsync(tenantId, file.ProviderId, "files.rename", fileId.ToString("N"), false, cancellationToken);
            return false;
        }
        var allowed = await HasPermissionAsync("tenant.files.rename", tenantId,
            [(ProviderResource, file.ProviderId), (FolderResource, FolderId(tenantId, file.ProviderId, file.FolderPath)),
             (FileResource, file.Id.ToString("N"))], cancellationToken);
        if (!allowed)
        {
            await AuditAsync(tenantId, file.ProviderId, "files.rename", file.Id.ToString("N"), false, cancellationToken);
            return false;
        }
        file.FileName = name;
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(tenantId, file.ProviderId, "files.rename", file.Id.ToString("N"), true, cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid fileId, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled) return false;
        var file = await ManagedObjectsTracked(tenantId).SingleOrDefaultAsync(row => row.Id == fileId, cancellationToken);
        if (file is null)
        {
            await AuditAsync(tenantId, "unknown", "files.delete", fileId.ToString("N"), false, cancellationToken);
            return false;
        }
        if (!providers.TryResolve(file.ProviderId, out _))
        {
            await AuditAsync(tenantId, file.ProviderId, "files.delete", fileId.ToString("N"), false, cancellationToken);
            return false;
        }
        var allowed = await HasPermissionAsync("tenant.files.delete", tenantId,
            [(ProviderResource, file.ProviderId), (FolderResource, FolderId(tenantId, file.ProviderId, file.FolderPath)),
             (FileResource, file.Id.ToString("N"))], cancellationToken);
        if (!allowed)
        {
            await AuditAsync(tenantId, file.ProviderId, "files.delete", file.Id.ToString("N"), false, cancellationToken);
            return false;
        }
        await objectStorage.DeleteAsync(tenantId, file.Id, cancellationToken);
        await AuditAsync(tenantId, file.ProviderId, "files.delete", file.Id.ToString("N"), true, cancellationToken);
        return true;
    }

    public async Task<Guid> RequireTenantIdAsync(CancellationToken cancellationToken) =>
        await tenantScope.RequireTenantIdAsync(cancellationToken);

    public async Task<bool> CanExecuteHostCommandAsync(FileExplorerHostCommandDescriptor descriptor,
        FileExplorerHostCommandRequest request, CancellationToken cancellationToken)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(cancellationToken);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, cancellationToken)).Enabled ||
            descriptor.RequiredFeatureId is { } featureId &&
            !(await featurePolicy.ResolveAsync(featureId, tenantId, cancellationToken)).Enabled ||
            !providers.TryResolve(request.ProviderId, out var provider))
            return false;

        var currentPath = await ResolveFolderAsync(tenantId, provider.ProviderId, request.FolderId, cancellationToken);
        if (currentPath is null) return false;
        var resources = new List<(string Type, string Id)>
        {
            (ProviderResource, provider.ProviderId),
            (FolderResource, request.FolderId)
        };

        if (request.ItemId is not null && request.ItemKind == "file")
        {
            if (!Guid.TryParseExact(request.ItemId, "N", out var fileId)) return false;
            var file = await ManagedObjects(tenantId, provider.ProviderId)
                .SingleOrDefaultAsync(item => item.Id == fileId, cancellationToken);
            if (file is null || !string.Equals(file.FolderPath, currentPath, StringComparison.Ordinal)) return false;
            resources.Add((FileResource, file.Id.ToString("N")));
        }
        else if (request.ItemId is not null && request.ItemKind == "folder")
        {
            var itemPath = await ResolveFolderAsync(tenantId, provider.ProviderId, request.ItemId, cancellationToken);
            if (itemPath is null || itemPath.Length == 0) return false;
            var parentPath = itemPath.Contains('/') ? itemPath[..itemPath.LastIndexOf('/')] : string.Empty;
            if (!string.Equals(parentPath, currentPath, StringComparison.Ordinal)) return false;
            resources.Add((FolderResource, request.ItemId));
        }
        else if (request.ItemId is not null)
        {
            return false;
        }

        return await HasPermissionAsync(descriptor.RequiredPermissionKey, tenantId, resources, cancellationToken);
    }

    private IQueryable<StoredObjectEntity> ManagedObjects(Guid tenantId, string? providerId = null) => db.StoredObjects.AsNoTracking()
        .Where(item => item.TenantId == tenantId && (providerId == null || item.ProviderId == providerId) && !item.IsDeleting &&
                       !db.SupportAttachments.Any(attachment => attachment.StoredObjectId == item.Id));

    private IQueryable<StoredObjectEntity> ManagedObjectsTracked(Guid tenantId) => db.StoredObjects
        .Where(item => item.TenantId == tenantId && !item.IsDeleting &&
                       !db.SupportAttachments.Any(attachment => attachment.StoredObjectId == item.Id));

    private async Task<string?> ResolveFolderAsync(Guid tenantId, string providerId, string folderId, CancellationToken cancellationToken)
    {
        if (!providers.Providers.Any(provider => string.Equals(provider.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))) return null;
        var filePaths = await ManagedObjects(tenantId, providerId).Select(item => item.FolderPath).Distinct().ToArrayAsync(cancellationToken);
        var explicitPaths = await explorerDb.Folders.AsNoTracking()
            .Where(folder => folder.TenantId == tenantId && folder.ProviderId == providerId)
            .Select(folder => folder.Path).ToArrayAsync(cancellationToken);
        var paths = filePaths.Concat(explicitPaths);
        return EnumerateFolders(paths).FirstOrDefault(path => FolderId(tenantId, providerId, path) == folderId);
    }

    private async Task<bool> HasVisibleDescendantAsync(Guid tenantId, string providerId, string folderPath, IEnumerable<string> paths,
        CancellationToken cancellationToken)
    {
        var folderId = FolderId(tenantId, providerId, folderPath);
        if (await HasPermissionAsync("tenant.files.view", tenantId,
                [(ProviderResource, providerId), (FolderResource, folderId)], cancellationToken)) return true;
        var prefix = folderPath.Length == 0 ? string.Empty : folderPath + "/";
        foreach (var descendant in paths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length))
        {
            var descendantId = FolderId(tenantId, providerId, descendant);
            if (await HasPermissionAsync("tenant.files.view", tenantId,
                    [(ProviderResource, providerId), (FolderResource, descendantId)], cancellationToken)) return true;
        }
        return false;
    }

    private static IEnumerable<string> EnumerateFolders(IEnumerable<string> paths)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal) { string.Empty };
        foreach (var path in paths)
        {
            var current = string.Empty;
            foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.Length == 0 ? segment : $"{current}/{segment}";
                folders.Add(current);
            }
        }
        return folders;
    }

    private static string FolderId(Guid tenantId, string providerId, string path)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId:N}\n{providerId}\n{path}"));
        return Convert.ToHexString(digest.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static bool IsValidManagedFileName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 180 &&
        name is not "." and not ".." && !name.Any(character => char.IsControl(character) || character is '/' or '\\');

    private async Task<bool> HasPermissionAsync(string permission, Guid tenantId,
        IReadOnlyCollection<(string Type, string Id)> resources, CancellationToken cancellationToken)
    {
        var context = httpContextAccessor.HttpContext;
        var rawUserId = context?.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context?.User.FindFirstValue("sub");
        if (!Guid.TryParse(rawUserId, out var userId)) return false;
        if (!string.Equals(_requestSnapshotUserId, userId.ToString(), StringComparison.Ordinal) || _requestSnapshot is null)
        {
            _requestSnapshotUserId = userId.ToString();
            _requestSnapshot = await snapshots.ReadForUserAsync(_requestSnapshotUserId, cancellationToken);
        }
        var snapshot = _requestSnapshot;
        var decisions = new List<AccessDecision>
        {
            evaluator.Evaluate(snapshot, new AccessRequest(userId.ToString(), permission, tenantId.ToString()))
        };
        decisions.AddRange(resources.Distinct().Select(resource => evaluator.Evaluate(snapshot,
            new AccessRequest(userId.ToString(), permission, tenantId.ToString(), resource.Type, resource.Id))));
        return !decisions.Any(decision => decision.Reason == "explicit-deny") && decisions.Any(decision => decision.Allowed);
    }

    private async Task AuditAsync(Guid tenantId, string providerId, string action, string targetId, bool allowed,
        CancellationToken cancellationToken, object? extra = null)
    {
        var context = httpContextAccessor.HttpContext;
        var actorId = context?.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context?.User.FindFirstValue("sub");
        Guid? actor = Guid.TryParse(actorId, out var parsed) ? parsed : null;
        object details = extra is null ? new { providerId, allowed } :
            new { providerId, allowed, extra };
        await auditWriter.WriteAsync(actor, tenantId, action,
            action.StartsWith("files.list", StringComparison.Ordinal) || action.StartsWith("files.folder", StringComparison.Ordinal)
                ? "file-folder" : "file",
            targetId, details, cancellationToken);
    }
}

public static class PlatformFileExplorerEndpoints
{
    public static IEndpointRouteBuilder MapPlatformFileExplorerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/files").RequireAuthorization().WithTags("Files");
        api.MapFileExplorerHostCommandEndpoints();
        api.MapGet("/access", async (PlatformFileExplorerService files, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            var access = await files.GetAccessAsync(ct);
            var sources = access.Sources.Concat(await external.GetSourcesAsync(ct)).ToArray();
            return Results.Ok(new PlatformFileExplorerAccess(sources.Length > 0, sources));
        });
        api.MapGet("", async (string? providerId, string? folderId, string? search, int? page, int? pageSize,
            PlatformFileExplorerService files, PlatformFileExplorerConnectorRegistry connectors,
            PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 80) return Results.BadRequest(new { error = "provider-required" });
            if (search?.Length > 100) return Results.BadRequest(new { error = "search-too-long" });
            var result = connectors.TryResolve(providerId, out _)
                ? await external.ListAsync(providerId, folderId ?? string.Empty, search?.Trim(), page ?? 1, pageSize ?? 50, ct)
                : await files.ListAsync(providerId, folderId, search?.Trim(), page ?? 1, pageSize ?? 50, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });

        api.MapPost("/folders", async (PlatformFileCreateFolderRequest request, HttpContext context,
            IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var folderName = request.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(request.ProviderId) || request.ProviderId.Length > 80 ||
                string.IsNullOrWhiteSpace(request.ParentFolderId) || request.ParentFolderId.Length > 64 || !IsValidName(folderName))
                return Results.BadRequest(new { error = "invalid-folder" });
            return await files.CreateFolderAsync(request.ProviderId, request.ParentFolderId, folderName, ct)
                ? Results.Created("/api/files", new { name = folderName }) : Results.NotFound();
        });

        api.MapPut("/folders/{folderId}/name", async (string folderId, string? providerId, PlatformFileRenameRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var name = request.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 80 || folderId.Length != 32 || !IsValidName(name))
                return Results.BadRequest(new { error = "invalid-folder" });
            return await files.RenameFolderAsync(providerId, folderId, name, ct) ? Results.NoContent() : Results.NotFound();
        });

        api.MapPost("/folders/{folderId}/move", async (string folderId, PlatformFileFolderMoveRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (folderId.Length != 32 || string.IsNullOrWhiteSpace(request.ProviderId) || request.ProviderId.Length > 80 ||
                !string.Equals(request.ProviderId, request.DestinationProviderId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(request.DestinationFolderId) || request.DestinationFolderId.Length != 32)
                return Results.BadRequest(new { error = "invalid-destination" });
            return await files.MoveFolderAsync(request.ProviderId, folderId, request.DestinationFolderId, ct) ? Results.NoContent() : Results.NotFound();
        });

        api.MapDelete("/folders/{folderId}", async (string folderId, string? providerId, HttpContext context,
            IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (folderId.Length != 32 || string.IsNullOrWhiteSpace(providerId) || providerId.Length > 80)
                return Results.BadRequest(new { error = "invalid-folder" });
            return await files.DeleteFolderAsync(providerId, folderId, ct) ? Results.NoContent() : Results.NotFound();
        });

        api.MapGet("/items/{id:guid}/content", async (Guid id, PlatformFileExplorerService files,
            PlatformObjectStorageService objectStorage, HttpContext context, CancellationToken ct) =>
        {
            var (item, allowed) = await files.GetReadableAsync(id, ct);
            if (!allowed || item is null) return Results.NotFound();
            var content = await objectStorage.OpenReadAsync(item.TenantId, item.Id, ct);
            if (content is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(content, "application/octet-stream", item.FileName ?? item.Id.ToString("N"), enableRangeProcessing: true);
        });

        api.MapGet("/items/{id:guid}/preview", async (Guid id, PlatformFileExplorerService files,
            PlatformObjectStorageService objectStorage, HttpContext context, CancellationToken ct) =>
        {
            var (item, allowed) = await files.GetReadableAsync(id, ct);
            if (!allowed || item is null || !PlatformFileExplorerService.IsPreviewable(item.ContentType)) return Results.NotFound();
            if (!PlatformFileExplorerService.CanPreview(item.ContentType, item.Length)) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var content = await objectStorage.OpenReadAsync(item.TenantId, item.Id, ct);
            if (content is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            if (PlatformFileExplorerService.IsOfficePreviewable(item.ContentType))
            {
                await using (content)
                {
                    var office = await PlatformOfficePreviewService.ExtractTextAsync(content, item.ContentType, ct);
                    if (office.TooLarge) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    return office.Text is null ? Results.StatusCode(StatusCodes.Status415UnsupportedMediaType) : Results.Text(office.Text, "text/plain; charset=utf-8");
                }
            }
            if (PlatformFileExplorerService.IsTextPreviewable(item.ContentType))
            {
                await using (content)
                {
                    var bytes = await PlatformFileExplorerService.ReadBoundedTextPreviewAsync(content, ct);
                    return bytes is null ? Results.StatusCode(StatusCodes.Status413PayloadTooLarge) : Results.Bytes(bytes, item.ContentType);
                }
            }
            return Results.File(content, item.ContentType, enableRangeProcessing: true);
        });

        api.MapPost("/upload", async (HttpContext context, IAntiforgery antiforgery,
            PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "multipart-form-required" });
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            var folderId = form["folderId"].ToString();
            var providerId = form["providerId"].ToString();
            if (file is null || file.Length is <= 0 or > 104_857_600 || string.IsNullOrWhiteSpace(folderId) || string.IsNullOrWhiteSpace(providerId))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["Choose a file up to 100 MiB and a valid destination folder."] });
            var fileName = Path.GetFileName(file.FileName).Trim();
            if (!IsValidName(fileName)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["The file name is invalid."] });
            var contentType = string.IsNullOrWhiteSpace(file.ContentType) || file.ContentType.Length > 200
                ? "application/octet-stream" : file.ContentType;
            await using var stream = file.OpenReadStream();
            var uploaded = await files.UploadAsync(providerId, folderId, fileName, contentType, stream, ct);
            return uploaded ? Results.Created("/api/files", new { fileName }) : Results.NotFound();
        }).DisableAntiforgery();

        api.MapPost("/items/{id:guid}/move", async (Guid id, PlatformFileMoveRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (string.IsNullOrWhiteSpace(request.DestinationProviderId) || request.DestinationProviderId.Length > 80 ||
                string.IsNullOrWhiteSpace(request.DestinationFolderId) || request.DestinationFolderId.Length > 64)
                return Results.BadRequest(new { error = "invalid-destination" });
            return await files.MoveAsync(id, request.DestinationProviderId, request.DestinationFolderId, ct) ? Results.NoContent() : Results.NotFound();
        });

        api.MapPost("/items/{id:guid}/copy", async (Guid id, PlatformFileCopyRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (string.IsNullOrWhiteSpace(request.DestinationProviderId) || request.DestinationProviderId.Length > 80 ||
                string.IsNullOrWhiteSpace(request.DestinationFolderId) || request.DestinationFolderId.Length > 64 ||
                (request.NewName is not null && !IsValidName(request.NewName.Trim())))
                return Results.BadRequest(new { error = "invalid-copy-request" });
            var newId = await files.CopyAsync(id, request.DestinationProviderId, request.DestinationFolderId,
                request.NewName, ct);
            return newId is null ? Results.NotFound() : Results.Created($"/api/files/items/{newId:D}", new { fileId = newId });
        });

        api.MapPut("/items/{id:guid}/name", async (Guid id, PlatformFileRenameRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var name = request.Name?.Trim() ?? string.Empty;
            if (!IsValidName(name)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Enter a valid file name up to 180 characters."] });
            return await files.RenameAsync(id, name, ct) ? Results.NoContent() : Results.NotFound();
        });

        api.MapDelete("/items/{id:guid}", async (Guid id, HttpContext context,
            IAntiforgery antiforgery, PlatformFileExplorerService files, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            return await files.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        });

        var connectorApi = api.MapGroup("/connectors/{providerId}");
        connectorApi.MapGet("/items/{id}/content", async (string providerId, string id,
            PlatformExternalFileExplorerService external, HttpContext context, CancellationToken ct) =>
        {
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(id)) return Results.BadRequest();
            var (item, content, allowed) = await external.OpenReadAsync(providerId, id, ct);
            if (!allowed || item is null || content is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(content, "application/octet-stream", item.Name, enableRangeProcessing: true);
        });
        connectorApi.MapGet("/items/{id}/preview", async (string providerId, string id,
            PlatformExternalFileExplorerService external, HttpContext context, CancellationToken ct) =>
        {
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(id)) return Results.BadRequest();
            var (item, content, allowed) = await external.OpenReadAsync(providerId, id, ct);
            if (!allowed || item is null || content is null) return Results.NotFound();
            if (!PlatformFileExplorerService.IsPreviewable(item.ContentType))
            {
                await content.DisposeAsync();
                return Results.NotFound();
            }
            if (!PlatformFileExplorerService.CanPreview(item.ContentType, item.Length))
            {
                await content.DisposeAsync();
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            if (PlatformFileExplorerService.IsOfficePreviewable(item.ContentType))
            {
                await using (content)
                {
                    var office = await PlatformOfficePreviewService.ExtractTextAsync(content, item.ContentType, ct);
                    if (office.TooLarge) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    return office.Text is null ? Results.StatusCode(StatusCodes.Status415UnsupportedMediaType) : Results.Text(office.Text, "text/plain; charset=utf-8");
                }
            }
            if (PlatformFileExplorerService.IsTextPreviewable(item.ContentType))
            {
                await using (content)
                {
                    var bytes = await PlatformFileExplorerService.ReadBoundedTextPreviewAsync(content, ct);
                    return bytes is null ? Results.StatusCode(StatusCodes.Status413PayloadTooLarge) : Results.Bytes(bytes, item.ContentType);
                }
            }
            return Results.File(content, item.ContentType, enableRangeProcessing: true);
        });
        connectorApi.MapPost("/upload", async (string providerId, HttpContext context,
            IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!IsValidConnectorId(providerId) || !context.Request.HasFormContentType) return Results.BadRequest();
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            var folderId = form["folderId"].ToString();
            if (file is null || file.Length is <= 0 or > 104_857_600 || !IsValidConnectorId(folderId)) return Results.BadRequest();
            var name = Path.GetFileName(file.FileName).Trim();
            if (!IsValidName(name)) return Results.BadRequest();
            await using var stream = file.OpenReadStream();
            var type = string.IsNullOrWhiteSpace(file.ContentType) || file.ContentType.Length > 200 ? "application/octet-stream" : file.ContentType;
            return await external.UploadAsync(providerId, folderId, name, type, stream, ct)
                ? Results.Created("/api/files", new { name }) : Results.NotFound();
        }).DisableAntiforgery();
        connectorApi.MapPost("/folders", async (string providerId, PlatformFileCreateFolderRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var name = request.Name?.Trim() ?? string.Empty;
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(request.ParentFolderId) || !IsValidName(name)) return Results.BadRequest();
            return await external.CreateFolderAsync(providerId, request.ParentFolderId, name, ct) ? Results.Created("/api/files", new { name }) : Results.NotFound();
        });
        connectorApi.MapPut("/folders/{folderId}/name", async (string providerId, string folderId, PlatformFileRenameRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var name = request.Name?.Trim() ?? string.Empty;
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(folderId) || !IsValidName(name)) return Results.BadRequest();
            return await external.RenameFolderAsync(providerId, folderId, name, ct) ? Results.NoContent() : Results.NotFound();
        });
        connectorApi.MapPost("/folders/{folderId}/move", async (string providerId, string folderId, PlatformFileFolderMoveRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(folderId) || request.ProviderId != providerId || request.DestinationProviderId != providerId ||
                !IsValidConnectorId(request.DestinationFolderId)) return Results.BadRequest();
            return await external.MoveFolderAsync(providerId, folderId, request.DestinationFolderId, ct) ? Results.NoContent() : Results.NotFound();
        });
        connectorApi.MapDelete("/folders/{folderId}", async (string providerId, string folderId, HttpContext context,
            IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(folderId)) return Results.BadRequest();
            return await external.DeleteFolderAsync(providerId, folderId, ct) ? Results.NoContent() : Results.NotFound();
        });
        connectorApi.MapPost("/items/{id}/move", async (string providerId, string id, PlatformFileMoveRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(id) || request.DestinationProviderId != providerId || !IsValidConnectorId(request.DestinationFolderId)) return Results.BadRequest();
            return await external.MoveAsync(providerId, id, request.DestinationFolderId, ct) ? Results.NoContent() : Results.NotFound();
        });
        connectorApi.MapPut("/items/{id}/name", async (string providerId, string id, PlatformFileRenameRequest request,
            HttpContext context, IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            var name = request.Name?.Trim() ?? string.Empty;
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(id) || !IsValidName(name)) return Results.BadRequest();
            return await external.RenameAsync(providerId, id, name, ct) ? Results.NoContent() : Results.NotFound();
        });
        connectorApi.MapDelete("/items/{id}", async (string providerId, string id, HttpContext context,
            IAntiforgery antiforgery, PlatformExternalFileExplorerService external, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (!IsValidConnectorId(providerId) || !IsValidConnectorId(id)) return Results.BadRequest();
            return await external.DeleteAsync(providerId, id, ct) ? Results.NoContent() : Results.NotFound();
        });
        return endpoints;
    }

    private static bool IsValidConnectorId(string value) => value.Length is > 0 and <= 200 &&
        !value.Any(character => char.IsControl(character) || character is '/' or '\\' or '?' or '#');

    private static bool IsValidName(string name) => name.Length is > 0 and <= 180 && name is not "." and not ".." &&
        !name.Any(character => char.IsControl(character) || character is '/' or '\\');
}

internal sealed class FilePermissionDefinitionSource : IPlatformPermissionDefinitionSource
{
    public IEnumerable<PermissionDefinition> GetPermissions() => new[]
    {
        Define("tenant.files.view", "View files", "List file sources, folders, and metadata.", "Ver archivos", "Listar orígenes, carpetas y metadatos de archivos.", "Vizualizare fișiere", "Listează surse, foldere și metadate."),
        Define("tenant.files.read", "Read files", "Open, download, or preview file content.", "Leer archivos", "Abrir, descargar o previsualizar archivos.", "Citire fișiere", "Deschide, descarcă sau previzualizează conținutul."),
        Define("tenant.files.upload", "Upload files", "Upload files to authorized folders.", "Subir archivos", "Subir archivos a carpetas autorizadas.", "Încărcare fișiere", "Încarcă fișiere în foldere autorizate."),
        Define("tenant.files.create-folder", "Create folders", "Create folders in authorized locations.", "Crear carpetas", "Crear carpetas en ubicaciones autorizadas.", "Creare foldere", "Creeaza foldere in locatii autorizate."),
        Define("tenant.files.rename-folder", "Rename folders", "Rename authorized folders.", "Renombrar carpetas", "Cambiar el nombre de carpetas autorizadas.", "Redenumire foldere", "Redenumeste foldere autorizate."),
        Define("tenant.files.delete-folder", "Delete folders", "Delete empty authorized folders.", "Eliminar carpetas", "Eliminar carpetas autorizadas vacias.", "Stergere foldere", "Sterge foldere autorizate goale."),
        Define("tenant.files.move", "Move files", "Move files between authorized folders.", "Mover archivos", "Mover archivos entre carpetas autorizadas.", "Mutare fișiere", "Mută fișiere între foldere autorizate."),
        Define("tenant.files.rename", "Rename files", "Rename authorized files.", "Renombrar archivos", "Cambiar el nombre de archivos autorizados.", "Redenumire fișiere", "Redenumește fișiere autorizate."),
        Define("tenant.files.delete", "Delete files", "Delete authorized files.", "Eliminar archivos", "Eliminar archivos autorizados.", "Ștergere fișiere", "Șterge fișiere autorizate.")
    };

    private static PermissionDefinition Define(string key, string name, string description,
        string esName, string esDescription, string roName, string roDescription) => new(key, key, key, false,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = name, ["es"] = esName, ["ro"] = roName },
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = description, ["es"] = esDescription, ["ro"] = roDescription });
}

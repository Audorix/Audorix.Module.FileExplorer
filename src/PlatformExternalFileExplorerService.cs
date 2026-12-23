using System.Security.Claims;
using Audorix.Platform.Api.Authorization;
using Audorix.Platform.Api.Features;
using Audorix.Platform.Api.Modules;
using Audorix.Platform.Api.Persistence;

namespace Audorix.Platform.Api.Storage;

/// <summary>Permission and audit boundary for application-provided external repository connectors.</summary>
public sealed class PlatformExternalFileExplorerService(
    PlatformFileExplorerConnectorRegistry connectors,
    PlatformTenantRequestScope tenantScope,
    FeaturePolicyResolver featurePolicy,
    IAccessControlSnapshotStore snapshots,
    AccessControlEvaluator evaluator,
    IHttpContextAccessor httpContextAccessor,
    IPlatformAuditWriter auditWriter)
{
    private const string ProviderResource = "files-provider";
    private const string FolderResource = "files-folder";
    private const string FileResource = "files-file";
    private AccessControlSnapshot? _snapshot;
    private string? _snapshotUser;

    public async Task<IReadOnlyList<PlatformFileExplorerSource>> GetSourcesAsync(CancellationToken ct)
    {
        var tenantId = await tenantScope.RequireTenantIdAsync(ct);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, ct)).Enabled) return [];
        var result = new List<PlatformFileExplorerSource>();
        foreach (var connector in connectors.Connectors)
        {
            var root = connector.GetRootFolderId(tenantId);
            if (!await connector.IsSourceVisibleAsync(tenantId, ct))
            {
                await AuditAsync(tenantId, connector.ProviderId, "files.connector.sources", root, false, ct);
                continue;
            }
            if (string.IsNullOrWhiteSpace(root) || root.Length > 200) continue;
            var allowed = await PermitAsync("tenant.files.view", tenantId,
                [(ProviderResource, connector.ProviderId), (FolderResource, root)], ct);
            await AuditAsync(tenantId, connector.ProviderId, "files.connector.sources", root, allowed, ct);
            if (allowed) result.Add(new(connector.ProviderId, connector.DisplayName, root, IsConnector: true));
        }
        return result;
    }

    public async Task<PlatformFileExplorerPage?> ListAsync(string providerId, string folderId, string? search,
        int page, int pageSize, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return null;
        var tenantId = await tenantScope.RequireTenantIdAsync(ct);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, ct)).Enabled) return null;
        var folder = await connector.GetFolderAsync(tenantId, folderId, ct);
        if (folder is null)
        {
            await AuditAsync(tenantId, providerId, "files.connector.list", folderId, false, ct);
            return null;
        }
        if (!await PermitAsync("tenant.files.view", tenantId,
                [(ProviderResource, providerId), (FolderResource, folderId)], ct))
        {
            await AuditAsync(tenantId, providerId, "files.connector.list", folderId, false, ct);
            return null;
        }

        var result = await connector.ListAsync(tenantId, folderId, search, Math.Clamp(page, 1, 1_000_000), Math.Clamp(pageSize, 1, 100), ct);
        if (result is null || result.FolderId != folderId || result.Items.Count > 100) return null;
        var items = new List<PlatformFileExplorerItem>(result.Items.Count);
        foreach (var item in result.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 200 || string.IsNullOrWhiteSpace(item.Name) ||
                item.Name.Length > 512 || item.Kind is not ("file" or "folder") || item.FolderId != folderId) continue;
            var itemResource = item.Kind == "folder" ? FolderResource : FileResource;
            var visible = await PermitAsync("tenant.files.view", tenantId,
                [(ProviderResource, providerId), (FolderResource, item.Kind == "folder" ? item.Id : folderId), (itemResource, item.Id)], ct);
            if (!visible) continue;
            if (item.Kind == "folder")
            {
                var canMove = connector.Capabilities.MoveFolder && await PermitAsync("tenant.files.move", tenantId, [(ProviderResource, providerId), (FolderResource, item.Id)], ct);
                var canRename = connector.Capabilities.RenameFolder && await PermitAsync("tenant.files.rename-folder", tenantId, [(ProviderResource, providerId), (FolderResource, item.Id)], ct);
                var canDelete = connector.Capabilities.DeleteFolder && await PermitAsync("tenant.files.delete-folder", tenantId, [(ProviderResource, providerId), (FolderResource, item.Id)], ct);
                var canUpload = connector.Capabilities.Upload && await PermitAsync("tenant.files.upload", tenantId, [(ProviderResource, providerId), (FolderResource, item.Id)], ct);
                items.Add(new(item.Id, item.Name, item.Kind, null, null, item.ModifiedUtc, item.Id,
                    CanMove: canMove, CanRename: canRename, CanDelete: canDelete, CanUpload: canUpload));
            }
            else
            {
                var scope = new[] { (ProviderResource, providerId), (FolderResource, folderId), (FileResource, item.Id) };
                var canRead = await PermitAsync("tenant.files.read", tenantId, scope, ct);
                var canMove = connector.Capabilities.MoveFile && await PermitAsync("tenant.files.move", tenantId, scope, ct);
                var canRename = connector.Capabilities.RenameFile && await PermitAsync("tenant.files.rename", tenantId, scope, ct);
                var canDelete = connector.Capabilities.DeleteFile && await PermitAsync("tenant.files.delete", tenantId, scope, ct);
                items.Add(new(item.Id, item.Name, item.Kind, item.ContentType, item.Length, item.ModifiedUtc, folderId,
                    CanRead: canRead, CanMove: canMove, CanRename: canRename, CanDelete: canDelete,
                    CanPreview: canRead && PlatformFileExplorerService.CanPreview(item.ContentType, item.Length)));
            }
        }

        var canUploadCurrent = connector.Capabilities.Upload && await PermitAsync("tenant.files.upload", tenantId,
            [(ProviderResource, providerId), (FolderResource, folderId)], ct);
        var canMoveCurrent = (connector.Capabilities.MoveFile || connector.Capabilities.MoveFolder) && await PermitAsync("tenant.files.move", tenantId,
            [(ProviderResource, providerId), (FolderResource, folderId)], ct);
        var canCreate = connector.Capabilities.CreateFolder && await PermitAsync("tenant.files.create-folder", tenantId,
            [(ProviderResource, providerId), (FolderResource, folderId)], ct);
        await AuditAsync(tenantId, providerId, "files.connector.list", folderId, true, ct);
        return new(providerId, folderId, result.FolderName, result.Page, result.PageSize, result.Total,
            canUploadCurrent, canMoveCurrent, canCreate, items);
    }

    public async Task<(PlatformExternalFileItem? Item, Stream? Content, bool Allowed)> OpenReadAsync(
        string providerId, string itemId, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return (null, null, false);
        var tenantId = await tenantScope.RequireTenantIdAsync(ct);
        if (!(await featurePolicy.ResolveAsync("platform.files", tenantId, ct)).Enabled) return (null, null, false);
        var item = await connector.GetItemAsync(tenantId, itemId, ct);
        if (item is null || item.Kind != "file" || item.FolderId is null)
        {
            await AuditAsync(tenantId, providerId, "files.connector.read", itemId, false, ct);
            return (null, null, false);
        }
        var allowed = await PermitAsync("tenant.files.read", tenantId,
            [(ProviderResource, providerId), (FolderResource, item.FolderId), (FileResource, itemId)], ct);
        await AuditAsync(tenantId, providerId, "files.connector.read", itemId, allowed, ct);
        if (!allowed) return (null, null, false);
        return (item, await connector.OpenReadAsync(tenantId, itemId, ct), true);
    }

    public async Task<bool> UploadAsync(string providerId, string folderId, string name, string contentType, Stream content, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenantId = await tenantScope.RequireTenantIdAsync(ct);
        var allowed = connector.Capabilities.Upload && await IsEnabledAsync(tenantId, ct) && await connector.GetFolderAsync(tenantId, folderId, ct) is not null &&
            await PermitAsync("tenant.files.upload", tenantId, [(ProviderResource, providerId), (FolderResource, folderId)], ct);
        var success = allowed && await connector.UploadAsync(tenantId, folderId, name, contentType, content, ct);
        await AuditAsync(tenantId, providerId, "files.connector.upload", folderId, success, ct);
        return success;
    }

    public Task<bool> CreateFolderAsync(string providerId, string folderId, string name, CancellationToken ct) =>
        MutateFolderAsync(providerId, folderId, "tenant.files.create-folder", "files.connector.folder.create",
            (connector, tenant) => connector.CreateFolderAsync(tenant, folderId, name, ct), ct);

    public async Task<bool> RenameFolderAsync(string providerId, string folderId, string name, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenant = await tenantScope.RequireTenantIdAsync(ct);
        var folder = await connector.GetFolderAsync(tenant, folderId, ct);
        var parent = folder?.ParentFolderId;
        var allowed = connector.Capabilities.RenameFolder && await IsEnabledAsync(tenant, ct) && folder is not null && parent is not null &&
            await PermitAsync("tenant.files.rename-folder", tenant, [(ProviderResource, providerId), (FolderResource, folderId)], ct) &&
            await PermitAsync("tenant.files.rename-folder", tenant, [(ProviderResource, providerId), (FolderResource, parent)], ct);
        var success = allowed && await connector.RenameFolderAsync(tenant, folderId, name, ct);
        await AuditAsync(tenant, providerId, "files.connector.folder.rename", folderId, success, ct);
        return success;
    }

    public async Task<bool> MoveFolderAsync(string providerId, string folderId, string destinationFolderId, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenant = await tenantScope.RequireTenantIdAsync(ct);
        var allowed = connector.Capabilities.MoveFolder && await IsEnabledAsync(tenant, ct) && await connector.GetFolderAsync(tenant, folderId, ct) is not null &&
            await connector.GetFolderAsync(tenant, destinationFolderId, ct) is not null &&
            await PermitAsync("tenant.files.move", tenant, [(ProviderResource, providerId), (FolderResource, folderId)], ct) &&
            await PermitAsync("tenant.files.move", tenant, [(ProviderResource, providerId), (FolderResource, destinationFolderId)], ct);
        var success = allowed && await connector.MoveFolderAsync(tenant, folderId, destinationFolderId, ct);
        await AuditAsync(tenant, providerId, "files.connector.folder.move", folderId, success, ct, new { destinationFolderId });
        return success;
    }

    public Task<bool> DeleteFolderAsync(string providerId, string folderId, CancellationToken ct) =>
        MutateFolderAsync(providerId, folderId, "tenant.files.delete-folder", "files.connector.folder.delete",
            (connector, tenant) => connector.DeleteFolderAsync(tenant, folderId, ct), ct);

    public async Task<bool> MoveAsync(string providerId, string itemId, string destinationFolderId, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenant = await tenantScope.RequireTenantIdAsync(ct);
        var item = await connector.GetItemAsync(tenant, itemId, ct);
        var allowed = connector.Capabilities.MoveFile && await IsEnabledAsync(tenant, ct) && item?.FolderId is { } source &&
            await connector.GetFolderAsync(tenant, destinationFolderId, ct) is not null &&
            await PermitAsync("tenant.files.move", tenant, [(ProviderResource, providerId), (FolderResource, source), (FileResource, itemId)], ct) &&
            await PermitAsync("tenant.files.move", tenant, [(ProviderResource, providerId), (FolderResource, destinationFolderId)], ct);
        var success = allowed && await connector.MoveAsync(tenant, itemId, destinationFolderId, ct);
        await AuditAsync(tenant, providerId, "files.connector.move", itemId, success, ct, new { destinationFolderId });
        return success;
    }

    public async Task<bool> RenameAsync(string providerId, string itemId, string name, CancellationToken ct) =>
        await MutateItemAsync(providerId, itemId, "tenant.files.rename", "files.connector.rename", connector => connector.Capabilities.RenameFile,
            (connector, tenant) => connector.RenameAsync(tenant, itemId, name, ct), ct);

    public async Task<bool> DeleteAsync(string providerId, string itemId, CancellationToken ct) =>
        await MutateItemAsync(providerId, itemId, "tenant.files.delete", "files.connector.delete", connector => connector.Capabilities.DeleteFile,
            (connector, tenant) => connector.DeleteAsync(tenant, itemId, ct), ct);

    private async Task<bool> MutateFolderAsync(string providerId, string folderId, string permission, string action,
        Func<IPlatformFileExplorerConnector, Guid, Task<bool>> operation, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenant = await tenantScope.RequireTenantIdAsync(ct);
        var supported = permission == "tenant.files.create-folder" ? connector.Capabilities.CreateFolder : connector.Capabilities.DeleteFolder;
        var allowed = supported && await IsEnabledAsync(tenant, ct) && await connector.GetFolderAsync(tenant, folderId, ct) is not null &&
            await PermitAsync(permission, tenant, [(ProviderResource, providerId), (FolderResource, folderId)], ct);
        var success = allowed && await operation(connector, tenant);
        await AuditAsync(tenant, providerId, action, folderId, success, ct);
        return success;
    }

    private async Task<bool> MutateItemAsync(string providerId, string itemId, string permission, string action,
        Func<IPlatformFileExplorerConnector, bool> capability,
        Func<IPlatformFileExplorerConnector, Guid, Task<bool>> operation, CancellationToken ct)
    {
        if (!connectors.TryResolve(providerId, out var connector)) return false;
        var tenant = await tenantScope.RequireTenantIdAsync(ct);
        var item = await connector.GetItemAsync(tenant, itemId, ct);
        var allowed = capability(connector) && await IsEnabledAsync(tenant, ct) && item?.FolderId is { } folder &&
            await PermitAsync(permission, tenant, [(ProviderResource, providerId), (FolderResource, folder), (FileResource, itemId)], ct);
        var success = allowed && await operation(connector, tenant);
        await AuditAsync(tenant, providerId, action, itemId, success, ct);
        return success;
    }

    private async Task<bool> IsEnabledAsync(Guid tenantId, CancellationToken ct) =>
        (await featurePolicy.ResolveAsync("platform.files", tenantId, ct)).Enabled;

    private async Task<bool> PermitAsync(string permission, Guid tenantId,
        IReadOnlyCollection<(string Type, string Id)> resources, CancellationToken ct)
    {
        var context = httpContextAccessor.HttpContext;
        var rawUser = context?.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context?.User.FindFirstValue("sub");
        if (!Guid.TryParse(rawUser, out var userId)) return false;
        if (_snapshot is null || _snapshotUser != rawUser)
        {
            _snapshotUser = rawUser;
            _snapshot = await snapshots.ReadForUserAsync(rawUser!, ct);
        }
        var decisions = new List<AccessDecision> { evaluator.Evaluate(_snapshot, new AccessRequest(rawUser!, permission, tenantId.ToString())) };
        decisions.AddRange(resources.Distinct().Select(resource => evaluator.Evaluate(_snapshot,
            new AccessRequest(rawUser!, permission, tenantId.ToString(), resource.Type, resource.Id))));
        return !decisions.Any(decision => decision.Reason == "explicit-deny") && decisions.Any(decision => decision.Allowed);
    }

    private async Task AuditAsync(Guid tenantId, string providerId, string action, string targetId, bool allowed,
        CancellationToken ct, object? extra = null)
    {
        var context = httpContextAccessor.HttpContext;
        var actorValue = context?.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context?.User.FindFirstValue("sub");
        await auditWriter.WriteAsync(Guid.TryParse(actorValue, out var actor) ? actor : null, tenantId, action,
            action.Contains("folder", StringComparison.Ordinal) ? "file-folder" : "file", targetId,
            new { providerId, allowed, extra }, ct);
    }
}

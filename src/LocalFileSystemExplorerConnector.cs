using System.Text;

namespace Audorix.Platform.Api.Storage;

/// <summary>
/// Browses a host-configured directory using one physical subdirectory per tenant. The configured root must
/// be writable only by trusted application administrators and the application service account.
/// </summary>
public sealed class LocalFileSystemExplorerConnector : IPlatformFileExplorerConnector
{
    private const string RootId = "root";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string _rootPath;

    public LocalFileSystemExplorerConnector(IConfiguration configuration)
    {
        var configuredPath = configuration["Platform:FileExplorer:LocalFilesystem:RootPath"];
        if (string.IsNullOrWhiteSpace(configuredPath))
            throw new InvalidOperationException("Platform:FileExplorer:LocalFilesystem:RootPath is required when the local filesystem explorer is enabled.");
        _rootPath = Path.GetFullPath(configuredPath);
    }

    public string ProviderId => "local-filesystem";
    public string DisplayName => "Local filesystem";
    public PlatformFileExplorerCapabilities Capabilities { get; } = new(
        Upload: true, CreateFolder: true, MoveFile: true, MoveFolder: true,
        RenameFile: true, RenameFolder: true, DeleteFile: true, DeleteFolder: true);

    public Task<bool> IsSourceVisibleAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult(true);
    public string GetRootFolderId(Guid tenantId) => RootId;

    public Task<PlatformExternalFolder?> GetFolderAsync(Guid tenantId, string folderId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryResolveFolder(tenantId, folderId, out var path, out var relative)) return Task.FromResult<PlatformExternalFolder?>(null);
        if (relative.Length == 0) return Task.FromResult<PlatformExternalFolder?>(new(RootId, "Files", null));
        if (!Directory.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult<PlatformExternalFolder?>(null);
        var parent = Parent(relative);
        return Task.FromResult<PlatformExternalFolder?>(new(folderId, Leaf(relative), parent.Length == 0 ? RootId : Encode(parent)));
    }

    public Task<PlatformExternalFileItem?> GetItemAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryDecode(itemId, out var relative) || relative.Length == 0) return Task.FromResult<PlatformExternalFileItem?>(null);
        var path = ResolveRelative(tenantId, relative);
        if (path is null || !File.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult<PlatformExternalFileItem?>(null);
        var info = new FileInfo(path);
        return Task.FromResult<PlatformExternalFileItem?>(new(itemId, info.Name, "file", GetContentType(info.Extension),
            info.Length, info.LastWriteTimeUtc, Encode(Parent(relative))));
    }

    public Task<PlatformExternalFilePage?> ListAsync(Guid tenantId, string folderId, string? search, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryResolveFolder(tenantId, folderId, out var path, out var relative)) return Task.FromResult<PlatformExternalFilePage?>(null);
        if (relative.Length > 0 && (!Directory.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) ||
            relative.Length == 0 && Directory.Exists(path) && !HasSafeAncestors(TenantRoot(tenantId), relative))
            return Task.FromResult<PlatformExternalFilePage?>(null);
        var items = new List<PlatformExternalFileItem>();
        if (Directory.Exists(path))
        {
            foreach (var child in Directory.EnumerateDirectories(path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryGetSafeAttributes(child, out var attributes) || (attributes & FileAttributes.Directory) == 0) continue;
                var name = Path.GetFileName(child);
                if (!Matches(name, search)) continue;
                var childRelative = JoinRelative(relative, name);
                if (!IsSafeRelative(childRelative)) continue;
                var info = new DirectoryInfo(child);
                items.Add(new(Encode(childRelative), name, "folder", null, null, info.LastWriteTimeUtc, folderId));
            }
            foreach (var child in Directory.EnumerateFiles(path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryGetSafeAttributes(child, out var attributes) || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                var name = Path.GetFileName(child);
                if (!Matches(name, search)) continue;
                var childRelative = JoinRelative(relative, name);
                if (!IsSafeRelative(childRelative)) continue;
                var info = new FileInfo(child);
                items.Add(new(Encode(childRelative), name, "file", GetContentType(info.Extension), info.Length,
                    info.LastWriteTimeUtc, folderId));
            }
        }
        var ordered = items.OrderBy(item => item.Kind == "folder" ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var safePage = Math.Clamp(page, 1, 1_000_000);
        var safePageSize = Math.Clamp(pageSize, 1, 100);
        IReadOnlyList<PlatformExternalFileItem> pageItems = ordered.Skip((safePage - 1) * safePageSize).Take(safePageSize).ToArray();
        var folderName = relative.Length == 0 ? "Files" : Leaf(relative);
        return Task.FromResult<PlatformExternalFilePage?>(new(folderId, folderName, safePage, safePageSize, ordered.Length, pageItems));
    }

    public Task<Stream?> OpenReadAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        if (!TryDecode(itemId, out var relative) || relative.Length == 0) return Task.FromResult<Stream?>(null);
        var path = ResolveRelative(tenantId, relative);
        if (path is null || !File.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult<Stream?>(null);
        try
        {
            return Task.FromResult<Stream?>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan));
        }
        catch (FileNotFoundException) { return Task.FromResult<Stream?>(null); }
        catch (DirectoryNotFoundException) { return Task.FromResult<Stream?>(null); }
    }

    public async Task<bool> UploadAsync(Guid tenantId, string folderId, string name, string contentType, Stream content,
        CancellationToken cancellationToken)
    {
        if (!IsValidName(name) || !TryResolveFolder(tenantId, folderId, out var directory, out var relative) ||
            !IsSafeRelative(JoinRelative(relative, name))) return false;
        if (!EnsureTenantRoot(tenantId) || (relative.Length > 0 && !HasSafeAncestors(TenantRoot(tenantId), relative))) return false;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        try
        {
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await content.CopyToAsync(target, cancellationToken);
            return true;
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    public Task<bool> CreateFolderAsync(Guid tenantId, string parentFolderId, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidName(name) || !TryResolveFolder(tenantId, parentFolderId, out var parent, out var relative) ||
            !IsSafeRelative(JoinRelative(relative, name)) ||
            (relative.Length > 0 && !HasSafeAncestors(TenantRoot(tenantId), relative)) || !EnsureTenantRoot(tenantId)) return Task.FromResult(false);
        var destination = Path.Combine(parent, name);
        if (Directory.Exists(destination) || File.Exists(destination)) return Task.FromResult(false);
        Directory.CreateDirectory(destination);
        return Task.FromResult(true);
    }

    public Task<bool> RenameFolderAsync(Guid tenantId, string folderId, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidName(name) || !TryResolveFolder(tenantId, folderId, out var path, out var relative) || relative.Length == 0 ||
            !Directory.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult(false);
        var parentRelative = Parent(relative);
        if (!IsSafeRelative(JoinRelative(parentRelative, name))) return Task.FromResult(false);
        var destination = Path.Combine(Path.GetDirectoryName(path)!, name);
        if (Directory.Exists(destination) || File.Exists(destination)) return Task.FromResult(false);
        Directory.Move(path, destination);
        return Task.FromResult(true);
    }

    public Task<bool> MoveFolderAsync(Guid tenantId, string folderId, string destinationFolderId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryResolveFolder(tenantId, folderId, out var source, out var sourceRelative) || sourceRelative.Length == 0 ||
            !TryResolveFolder(tenantId, destinationFolderId, out var destinationFolder, out var destinationRelative) ||
            !Directory.Exists(source) || !Directory.Exists(destinationFolder) ||
            !HasSafeAncestors(TenantRoot(tenantId), sourceRelative) ||
            (destinationRelative.Length > 0 && !HasSafeAncestors(TenantRoot(tenantId), destinationRelative))) return Task.FromResult(false);
        if (destinationRelative == sourceRelative || destinationRelative.StartsWith(sourceRelative + "/", PathComparison)) return Task.FromResult(false);
        if (!IsSafeRelative(JoinRelative(destinationRelative, Leaf(sourceRelative)))) return Task.FromResult(false);
        var destination = Path.Combine(destinationFolder, Leaf(sourceRelative));
        if (Directory.Exists(destination) || File.Exists(destination)) return Task.FromResult(false);
        Directory.Move(source, destination);
        return Task.FromResult(true);
    }

    public Task<bool> DeleteFolderAsync(Guid tenantId, string folderId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryResolveFolder(tenantId, folderId, out var path, out var relative) || relative.Length == 0 ||
            !Directory.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult(false);
        Directory.Delete(path, recursive: false);
        return Task.FromResult(true);
    }

    public Task<bool> MoveAsync(Guid tenantId, string itemId, string destinationFolderId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryDecode(itemId, out var relative) || relative.Length == 0 ||
            !TryResolveFolder(tenantId, destinationFolderId, out var destinationFolder, out var destinationRelative)) return Task.FromResult(false);
        var source = ResolveRelative(tenantId, relative);
        if (source is null || !File.Exists(source) || !HasSafeAncestors(TenantRoot(tenantId), relative) ||
            (destinationRelative.Length > 0 && !HasSafeAncestors(TenantRoot(tenantId), destinationRelative))) return Task.FromResult(false);
        var destination = Path.Combine(destinationFolder, Leaf(relative));
        if (!IsSafeRelative(JoinRelative(destinationRelative, Leaf(relative)))) return Task.FromResult(false);
        if (!Directory.Exists(destinationFolder) || File.Exists(destination) || Directory.Exists(destination)) return Task.FromResult(false);
        File.Move(source, destination);
        return Task.FromResult(true);
    }

    public Task<bool> RenameAsync(Guid tenantId, string itemId, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidName(name) || !TryDecode(itemId, out var relative) || relative.Length == 0) return Task.FromResult(false);
        var source = ResolveRelative(tenantId, relative);
        if (source is null || !File.Exists(source) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult(false);
        var destination = Path.Combine(Path.GetDirectoryName(source)!, name);
        if (!IsSafeRelative(JoinRelative(Parent(relative), name))) return Task.FromResult(false);
        if (File.Exists(destination) || Directory.Exists(destination)) return Task.FromResult(false);
        File.Move(source, destination);
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryDecode(itemId, out var relative) || relative.Length == 0) return Task.FromResult(false);
        var path = ResolveRelative(tenantId, relative);
        if (path is null || !File.Exists(path) || !HasSafeAncestors(TenantRoot(tenantId), relative)) return Task.FromResult(false);
        File.Delete(path);
        return Task.FromResult(true);
    }

    private string TenantRoot(Guid tenantId) => Path.Combine(_rootPath, tenantId.ToString("N"));

    private bool EnsureTenantRoot(Guid tenantId)
    {
        Directory.CreateDirectory(_rootPath);
        if (!TryGetSafeAttributes(_rootPath, out var rootAttributes) || (rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & FileAttributes.ReparsePoint) != 0) return false;
        var tenant = TenantRoot(tenantId);
        Directory.CreateDirectory(tenant);
        return TryGetSafeAttributes(tenant, out var tenantAttributes) && (tenantAttributes & FileAttributes.Directory) != 0 &&
            (tenantAttributes & FileAttributes.ReparsePoint) == 0;
    }

    private string? ResolveRelative(Guid tenantId, string relative)
    {
        if (!IsSafeRelative(relative)) return null;
        var tenantRoot = TenantRoot(tenantId);
        var combined = Path.GetFullPath(Path.Combine(tenantRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tenantRoot)) + Path.DirectorySeparatorChar;
        return combined.StartsWith(prefix, PathComparison) ? combined : null;
    }

    private bool TryResolveFolder(Guid tenantId, string id, out string path, out string relative)
    {
        path = string.Empty;
        relative = string.Empty;
        if (id == RootId) { path = TenantRoot(tenantId); return true; }
        if (!TryDecode(id, out relative) || relative.Length == 0) return false;
        var resolved = ResolveRelative(tenantId, relative);
        if (resolved is null) return false;
        path = resolved;
        return true;
    }

    private static bool HasSafeAncestors(string root, string relative)
    {
        if (!TryGetSafeAttributes(root, out var rootAttributes) || (rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & FileAttributes.ReparsePoint) != 0) return false;
        var current = root;
        foreach (var segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!TryGetSafeAttributes(current, out var attributes) || (attributes & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static bool TryGetSafeAttributes(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return (attributes & FileAttributes.ReparsePoint) == 0; }
        catch (FileNotFoundException) { attributes = default; return false; }
        catch (DirectoryNotFoundException) { attributes = default; return false; }
        catch (UnauthorizedAccessException) { attributes = default; return false; }
        catch (IOException) { attributes = default; return false; }
    }

    private static bool TryDecode(string id, out string relative)
    {
        relative = string.Empty;
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || id == RootId) return false;
        try
        {
            var base64 = id.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            relative = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(base64));
            return IsSafeRelative(relative) && relative.Length > 0;
        }
        catch (FormatException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }

    private static string Encode(string relative) => relative.Length == 0 ? RootId :
        Convert.ToBase64String(Encoding.UTF8.GetBytes(relative)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsSafeRelative(string relative) => relative.Length <= 140 && Encoding.UTF8.GetByteCount(relative) <= 150 && !Path.IsPathRooted(relative) &&
        !relative.Contains('\\') && relative.Split('/').All(segment => segment.Length is > 0 and <= 180 && segment is not "." and not ".." &&
            !segment.Any(character => char.IsControl(character) || character is ':' or '\\'));

    private static string Parent(string relative) => relative.Contains('/') ? relative[..relative.LastIndexOf('/') ] : string.Empty;
    private static string Leaf(string relative) => relative[(relative.LastIndexOf('/') + 1)..];
    private static string JoinRelative(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;
    private static bool IsValidName(string name) => name.Length is > 0 and <= 180 && name is not "." and not ".." &&
        !name.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' || Path.GetInvalidFileNameChars().Contains(character));
    private static bool Matches(string name, string? search) => string.IsNullOrWhiteSpace(search) || name.Contains(search, StringComparison.OrdinalIgnoreCase);
    private static void TryDeleteFile(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private static string GetContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp",
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".csv" => "text/csv", ".json" => "application/json",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        _ => "application/octet-stream"
    };
}

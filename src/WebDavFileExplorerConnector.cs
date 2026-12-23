using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.StaticFiles;

namespace Audorix.Platform.Api.Storage;

/// <summary>WebDAV repository connector with a separate configured root per tenant.</summary>
public sealed class WebDavFileExplorerConnector : IPlatformFileExplorerConnector
{
    private const string RootId = "root";
    private const string DavNamespace = "DAV:";
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private const int MaximumListedItems = 5_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private const string PropFindBody = """
        <?xml version="1.0" encoding="utf-8"?>
        <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/><d:getcontenttype/></d:prop></d:propfind>
        """;

    private readonly IHttpClientFactory _clientFactory;
    private readonly Uri _baseUri;
    private readonly string? _username;
    private readonly string? _password;
    private readonly string _displayName;

    public WebDavFileExplorerConnector(IHttpClientFactory clientFactory, IConfiguration configuration)
    {
        _clientFactory = clientFactory;
        var section = configuration.GetSection("Platform:FileExplorer:WebDav");
        var rawUri = section["BaseUri"];
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new InvalidOperationException("Platform:FileExplorer:WebDav:BaseUri must be an absolute HTTPS URI without embedded credentials, query, or fragment.");
        _baseUri = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        _username = section["Username"];
        _password = section["Password"];
        if (string.IsNullOrWhiteSpace(_username) != string.IsNullOrWhiteSpace(_password))
            throw new InvalidOperationException("WebDAV username and password must either both be configured or both be empty.");
        _displayName = string.IsNullOrWhiteSpace(section["DisplayName"]) ? "WebDAV" : section["DisplayName"]!.Trim();
        if (_displayName.Length > 120) throw new InvalidOperationException("The WebDAV display name cannot exceed 120 characters.");
    }

    public string ProviderId => "webdav-readonly";
    public string DisplayName => _displayName;
    public PlatformFileExplorerCapabilities Capabilities { get; } = new(
        Upload: true, CreateFolder: true, MoveFile: true, MoveFolder: true,
        RenameFile: true, RenameFolder: true, DeleteFile: true);
    public string GetRootFolderId(Guid tenantId) => RootId;

    public async Task<bool> IsSourceVisibleAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await ReadPropertiesAsync(tenantId, string.Empty, depth: 0, cancellationToken) is { Count: > 0 };

    public async Task<PlatformExternalFolder?> GetFolderAsync(Guid tenantId, string folderId, CancellationToken cancellationToken)
    {
        if (!TryDecode(folderId, allowRoot: true, out var relative)) return null;
        var entries = await ReadPropertiesAsync(tenantId, relative, depth: 0, cancellationToken);
        var entry = entries?.FirstOrDefault(item => item.RelativePath == relative && item.IsCollection);
        if (entry is null) return null;
        var parent = Parent(relative);
        return new(folderId, relative.Length == 0 ? _displayName : Leaf(relative), parent.Length == 0 ? RootId : Encode(parent));
    }

    public async Task<PlatformExternalFileItem?> GetItemAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        if (!TryDecode(itemId, allowRoot: false, out var relative)) return null;
        var entries = await ReadPropertiesAsync(tenantId, relative, depth: 0, cancellationToken);
        var entry = entries?.FirstOrDefault(item => item.RelativePath == relative && !item.IsCollection);
        return entry is null ? null : ToItem(entry);
    }

    public async Task<PlatformExternalFilePage?> ListAsync(Guid tenantId, string folderId, string? search, int page,
        int pageSize, CancellationToken cancellationToken)
    {
        if (!TryDecode(folderId, allowRoot: true, out var relative)) return null;
        var entries = await ReadPropertiesAsync(tenantId, relative, depth: 1, cancellationToken);
        if (entries is null || !entries.Any(item => item.RelativePath == relative && item.IsCollection)) return null;
        var children = entries.Where(item => item.RelativePath != relative && Parent(item.RelativePath) == relative &&
            (string.IsNullOrWhiteSpace(search) || Leaf(item.RelativePath).Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(item => item.IsCollection ? 0 : 1).ThenBy(item => Leaf(item.RelativePath), StringComparer.OrdinalIgnoreCase)
            .Take(MaximumListedItems).ToArray();
        var safePage = Math.Clamp(page, 1, 1_000_000);
        var safePageSize = Math.Clamp(pageSize, 1, 100);
        var items = children.Skip((safePage - 1) * safePageSize).Take(safePageSize)
            .Select(item => item.IsCollection
                ? new PlatformExternalFileItem(Encode(item.RelativePath), Leaf(item.RelativePath), "folder", null, null, item.ModifiedUtc, folderId)
                : ToItem(item)).ToArray();
        return new(folderId, relative.Length == 0 ? _displayName : Leaf(relative), safePage, safePageSize, children.Length, items);
    }

    public async Task<Stream?> OpenReadAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        if (!TryDecode(itemId, allowRoot: false, out var relative)) return null;
        var uri = TenantUri(tenantId, relative, collection: false);
        using var request = CreateRequest(HttpMethod.Get, uri);
        var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response is null || response.StatusCode != HttpStatusCode.OK)
        {
            response?.Dispose();
            return null;
        }
        try
        {
            return new ResponseOwnedStream(await response.Content.ReadAsStreamAsync(cancellationToken), response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<bool> UploadAsync(Guid tenantId, string folderId, string name, string contentType, Stream content, CancellationToken cancellationToken)
    {
        if (!IsValidName(name) || await GetFolderAsync(tenantId, folderId, cancellationToken) is null ||
            !TryDecode(folderId, allowRoot: true, out var parent)) return false;
        var uri = TenantUri(tenantId, Join(parent, name), collection: false);
        using var request = CreateRequest(HttpMethod.Put, uri);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("*"));
        request.Content = new StreamContent(content);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            ? mediaType : new MediaTypeHeaderValue("application/octet-stream");
        return await SendMutationAsync(request, cancellationToken, HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent);
    }

    public async Task<bool> CreateFolderAsync(Guid tenantId, string parentFolderId, string name, CancellationToken cancellationToken)
    {
        if (!IsValidName(name) || await GetFolderAsync(tenantId, parentFolderId, cancellationToken) is null ||
            !TryDecode(parentFolderId, allowRoot: true, out var parent)) return false;
        using var request = CreateRequest(new HttpMethod("MKCOL"), TenantUri(tenantId, Join(parent, name), collection: true));
        return await SendMutationAsync(request, cancellationToken, HttpStatusCode.Created);
    }

    public async Task<bool> RenameFolderAsync(Guid tenantId, string folderId, string name, CancellationToken cancellationToken)
    {
        if (!IsValidName(name) || !TryDecode(folderId, allowRoot: false, out var source) ||
            await GetFolderAsync(tenantId, folderId, cancellationToken) is null) return false;
        var parent = Parent(source);
        return await MovePathAsync(tenantId, source, Join(parent, name), isCollection: true, cancellationToken);
    }

    public async Task<bool> MoveFolderAsync(Guid tenantId, string folderId, string destinationFolderId, CancellationToken cancellationToken)
    {
        if (!TryDecode(folderId, allowRoot: false, out var source) || !TryDecode(destinationFolderId, allowRoot: true, out var destination) ||
            await GetFolderAsync(tenantId, folderId, cancellationToken) is null ||
            await GetFolderAsync(tenantId, destinationFolderId, cancellationToken) is null) return false;
        return await MovePathAsync(tenantId, source, Join(destination, Leaf(source)), isCollection: true, cancellationToken);
    }

    public Task<bool> DeleteFolderAsync(Guid tenantId, string folderId, CancellationToken cancellationToken) => Task.FromResult(false);

    public async Task<bool> MoveAsync(Guid tenantId, string itemId, string destinationFolderId, CancellationToken cancellationToken)
    {
        var item = await GetItemAsync(tenantId, itemId, cancellationToken);
        if (item is null || !TryDecode(itemId, allowRoot: false, out var source) ||
            !TryDecode(destinationFolderId, allowRoot: true, out var destination) ||
            await GetFolderAsync(tenantId, destinationFolderId, cancellationToken) is null) return false;
        return await MovePathAsync(tenantId, source, Join(destination, Leaf(source)), isCollection: false, cancellationToken);
    }

    public async Task<bool> RenameAsync(Guid tenantId, string itemId, string name, CancellationToken cancellationToken)
    {
        if (!IsValidName(name) || await GetItemAsync(tenantId, itemId, cancellationToken) is null ||
            !TryDecode(itemId, allowRoot: false, out var source)) return false;
        return await MovePathAsync(tenantId, source, Join(Parent(source), name), isCollection: false, cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid tenantId, string itemId, CancellationToken cancellationToken)
    {
        if (await GetItemAsync(tenantId, itemId, cancellationToken) is null || !TryDecode(itemId, allowRoot: false, out var relative)) return false;
        using var request = CreateRequest(HttpMethod.Delete, TenantUri(tenantId, relative, collection: false));
        return await SendMutationAsync(request, cancellationToken, HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
    }

    private async Task<bool> MovePathAsync(Guid tenantId, string source, string destination, bool isCollection, CancellationToken cancellationToken)
    {
        if (source.Length == 0 || destination.Length == 0 || destination == source ||
            isCollection && destination.StartsWith(source + "/", StringComparison.Ordinal)) return false;
        var requestUri = TenantUri(tenantId, source, collection: isCollection);
        var destinationUri = TenantUri(tenantId, destination, collection: isCollection);
        using var request = CreateRequest(new HttpMethod("MOVE"), requestUri);
        request.Headers.TryAddWithoutValidation("Destination", destinationUri.AbsoluteUri);
        request.Headers.TryAddWithoutValidation("Overwrite", "F");
        return await SendMutationAsync(request, cancellationToken, HttpStatusCode.Created, HttpStatusCode.NoContent);
    }

    private async Task<bool> SendMutationAsync(HttpRequestMessage request, CancellationToken cancellationToken,
        params HttpStatusCode[] acceptedStatuses)
    {
        var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response is null) return false;
        using (response) return acceptedStatuses.Contains(response.StatusCode);
    }

    private async Task<IReadOnlyList<DavEntry>?> ReadPropertiesAsync(Guid tenantId, string relative, int depth, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(new HttpMethod("PROPFIND"), TenantUri(tenantId, relative, collection: true));
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString(CultureInfo.InvariantCulture));
        request.Content = new StringContent(PropFindBody, Encoding.UTF8, "application/xml");
        var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response is null) return null;
        using (response)
        {
            if (response.StatusCode is not (HttpStatusCode.MultiStatus or HttpStatusCode.OK) ||
                response.Content.Headers.ContentLength is > MaximumResponseBytes) return null;
            var bytes = await ReadBoundedAsync(response.Content, MaximumResponseBytes, cancellationToken);
            if (bytes is null) return null;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaximumResponseBytes,
                    MaxCharactersFromEntities = 0
                });
                var document = XDocument.Load(reader, LoadOptions.None);
                XNamespace dav = DavNamespace;
                var results = new List<DavEntry>();
                foreach (var responseNode in document.Descendants(dav + "response").Take(MaximumListedItems + 1))
                {
                    var href = responseNode.Element(dav + "href")?.Value;
                    if (string.IsNullOrWhiteSpace(href) || !TryGetRelativePath(tenantId, href, out var childPath)) continue;
                    var prop = responseNode.Elements(dav + "propstat")
                        .Where(propstat => propstat.Element(dav + "status")?.Value.Contains(" 200 ", StringComparison.Ordinal) == true)
                        .Select(propstat => propstat.Element(dav + "prop")).FirstOrDefault(element => element is not null);
                    if (prop is null) continue;
                    var isCollection = prop.Element(dav + "resourcetype")?.Element(dav + "collection") is not null;
                    long? length = long.TryParse(prop.Element(dav + "getcontentlength")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLength) && parsedLength >= 0 ? parsedLength : null;
                    var modified = DateTimeOffset.TryParse(prop.Element(dav + "getlastmodified")?.Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedModified) ? parsedModified : (DateTimeOffset?)null;
                    var contentType = prop.Element(dav + "getcontenttype")?.Value;
                    results.Add(new(childPath, isCollection, length, modified, contentType));
                }
                if (results.Count > MaximumListedItems) return null;
                return results;
            }
            catch (XmlException) { return null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrWhiteSpace(_username))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_username}:{_password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
        return request;
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpRequestMessage request, HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _clientFactory.CreateClient("platform-file-explorer-webdav")
                .SendAsync(request, completion, cancellationToken);
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private async Task<byte[]?> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximumBytes) return null;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private Uri TenantUri(Guid tenantId, string relative, bool collection)
    {
        var path = string.Join('/', new[] { tenantId.ToString("N") }.Concat(relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
            .Select(Uri.EscapeDataString));
        return new Uri(_baseUri, path + (collection ? "/" : string.Empty));
    }

    private bool TryGetRelativePath(Guid tenantId, string href, out string relative)
    {
        relative = string.Empty;
        if (!Uri.TryCreate(TenantUri(tenantId, string.Empty, collection: true), href, out var uri) ||
            uri.Scheme != _baseUri.Scheme || uri.Host != _baseUri.Host || uri.Port != _baseUri.Port ||
            !uri.AbsolutePath.StartsWith(TenantUri(tenantId, string.Empty, collection: true).AbsolutePath, StringComparison.Ordinal)) return false;
        var rootPath = TenantUri(tenantId, string.Empty, collection: true).AbsolutePath;
        var tail = uri.AbsolutePath[rootPath.Length..].TrimEnd('/');
        if (tail.Length == 0) return true;
        try
        {
            var segments = tail.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
            if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." ||
                segment.Any(character => char.IsControl(character) || character is '/' or '\\'))) return false;
            relative = string.Join('/', segments);
            return Encode(relative).Length <= 200;
        }
        catch (UriFormatException) { return false; }
    }

    private PlatformExternalFileItem ToItem(DavEntry entry)
    {
        var name = Leaf(entry.RelativePath);
        var contentType = string.IsNullOrWhiteSpace(entry.ContentType) || entry.ContentType.Length > 200
            ? ContentTypes.TryGetContentType(name, out var inferred) ? inferred : "application/octet-stream"
            : entry.ContentType.Split(';', 2)[0].Trim();
        return new(Encode(entry.RelativePath), name, "file", contentType, entry.Length, entry.ModifiedUtc, Encode(Parent(entry.RelativePath)));
    }

    private static string Encode(string relative)
    {
        if (relative.Length == 0) return RootId;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(relative)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static bool TryDecode(string id, bool allowRoot, out string relative)
    {
        relative = string.Empty;
        if (id == RootId) return allowRoot;
        if (id.Length is 0 or > 200 || id.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) return false;
        try
        {
            var base64 = id.Replace('-', '+').Replace('_', '/') + new string('=', (4 - id.Length % 4) % 4);
            relative = StrictUtf8.GetString(Convert.FromBase64String(base64));
            var segments = relative.Split('/');
            return relative.Length > 0 && segments.All(segment => segment.Length > 0 && segment is not ("." or "..") &&
                !segment.Any(character => char.IsControl(character) || character is '/' or '\\'));
        }
        catch (FormatException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }

    private static string Parent(string relative)
    {
        var index = relative.LastIndexOf('/');
        return index < 0 ? string.Empty : relative[..index];
    }

    private static string Leaf(string relative)
    {
        var index = relative.LastIndexOf('/');
        return index < 0 ? relative : relative[(index + 1)..];
    }

    private static string Join(string parent, string name) => parent.Length == 0 ? name : $"{parent}/{name}";

    private static bool IsValidName(string name) => name.Length is > 0 and <= 180 && name is not ("." or "..") &&
        !name.Any(character => char.IsControl(character) || character is '/' or '\\');

    private sealed record DavEntry(string RelativePath, bool IsCollection, long? Length, DateTimeOffset? ModifiedUtc, string? ContentType);

    private sealed class ResponseOwnedStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}

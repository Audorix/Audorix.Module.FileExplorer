using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Claims;
using Audorix.Platform.Api.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;

namespace Audorix.Platform.Api.Storage;

public sealed record FileExplorerHostCommandDescriptor(string Id, string RequiredPermissionKey,
    string? RequiredFeatureId = null);

public sealed record FileExplorerHostCommandRequest(string ProviderId, string FolderId,
    string? ItemId = null, string? ItemKind = null, JsonElement? Arguments = null);

public sealed record FileExplorerHostCommandContext(Guid TenantId, Guid ActorUserId,
    string ProviderId, string FolderId, string? ItemId, string? ItemKind, JsonElement? Arguments);

public sealed record FileExplorerHostCommandResult(bool RefreshExplorer = false, string? Message = null);

/// <summary>Server-side handler for an application-contributed File Explorer command.</summary>
public interface IFileExplorerHostCommandHandler
{
    FileExplorerHostCommandDescriptor Descriptor { get; }
    Task<FileExplorerHostCommandResult> ExecuteAsync(FileExplorerHostCommandContext context,
        CancellationToken cancellationToken);
}

public static class FileExplorerHostCommandRegistration
{
    public static IServiceCollection AddFileExplorerHostCommand<THandler>(this IServiceCollection services)
        where THandler : class, IFileExplorerHostCommandHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IFileExplorerHostCommandHandler, THandler>();
        return services;
    }
}

internal sealed class FileExplorerHostCommandRegistry(IEnumerable<IFileExplorerHostCommandHandler> handlers)
{
    private static readonly Regex StableId = new("^[a-z][a-z0-9]*(?:[.-][a-z0-9]+)+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PermissionKey = new("^[a-z][a-z0-9]*(?:[.-][a-z0-9]+)*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly IReadOnlyDictionary<string, IFileExplorerHostCommandHandler> _handlers = Build(handlers);

    public IReadOnlyCollection<IFileExplorerHostCommandHandler> Handlers => _handlers.Values.ToArray();

    public bool TryResolve(string commandId, out IFileExplorerHostCommandHandler handler) =>
        _handlers.TryGetValue(commandId, out handler!);

    private static IReadOnlyDictionary<string, IFileExplorerHostCommandHandler> Build(
        IEnumerable<IFileExplorerHostCommandHandler> handlers)
    {
        var result = new Dictionary<string, IFileExplorerHostCommandHandler>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            var descriptor = handler.Descriptor ?? throw new InvalidOperationException("A File Explorer command descriptor is required.");
            if (string.IsNullOrWhiteSpace(descriptor.Id) || descriptor.Id.Length is < 4 or > 120 || !StableId.IsMatch(descriptor.Id))
                throw new InvalidOperationException($"File Explorer command ID '{descriptor.Id}' must be a stable lowercase, namespaced identifier.");
            if (string.IsNullOrWhiteSpace(descriptor.RequiredPermissionKey) || descriptor.RequiredPermissionKey.Length > 160 || !PermissionKey.IsMatch(descriptor.RequiredPermissionKey))
                throw new InvalidOperationException($"File Explorer command '{descriptor.Id}' requires a valid permission key.");
            if (descriptor.RequiredFeatureId is { } featureId &&
                (string.IsNullOrWhiteSpace(featureId) || featureId.Length > 120 || !PermissionKey.IsMatch(featureId)))
                throw new InvalidOperationException($"File Explorer command '{descriptor.Id}' has an invalid feature ID.");
            if (!result.TryAdd(descriptor.Id, handler))
                throw new InvalidOperationException($"File Explorer command ID '{descriptor.Id}' is registered more than once.");
        }
        return result;
    }
}

internal static class FileExplorerHostCommandEndpoints
{
    public static RouteGroupBuilder MapFileExplorerHostCommandEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/commands/{commandId}/invoke", async (string commandId,
            FileExplorerHostCommandRequest request, HttpContext httpContext, IAntiforgery antiforgery,
            FileExplorerHostCommandRegistry registry, PlatformFileExplorerService files,
            IPlatformAuditWriter auditWriter, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(httpContext))
                return Results.BadRequest(new { error = "csrf-validation-failed" });
            if (commandId.Length is < 4 or > 120 || request is null ||
                string.IsNullOrWhiteSpace(request.ProviderId) || request.ProviderId.Length > 80 ||
                string.IsNullOrWhiteSpace(request.FolderId) || request.FolderId.Length > 200 ||
                request.ItemId is { Length: > 200 } || request.ItemKind is not (null or "file" or "folder") ||
                (request.ItemId is null) != (request.ItemKind is null) ||
                request.Arguments is { } arguments && arguments.GetRawText().Length > 32_768)
                return Results.BadRequest(new { error = "invalid-file-explorer-command-context" });
            if (!registry.TryResolve(commandId, out var handler)) return Results.NotFound();
            if (!Guid.TryParse(httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                               httpContext.User.FindFirstValue("sub"), out var actorUserId))
                return Results.Unauthorized();
            var tenantId = await files.RequireTenantIdAsync(cancellationToken);
            if (!await files.CanExecuteHostCommandAsync(handler.Descriptor, request, cancellationToken))
                return Results.Forbid();

            await auditWriter.WriteAsync(actorUserId, tenantId, "platform.files.host-command.invoked",
                "file-explorer-command", handler.Descriptor.Id,
                new { request.ProviderId, request.FolderId, request.ItemId, request.ItemKind }, cancellationToken);
            var result = await handler.ExecuteAsync(new FileExplorerHostCommandContext(tenantId, actorUserId,
                request.ProviderId, request.FolderId, request.ItemId, request.ItemKind, request.Arguments), cancellationToken);
            return Results.Ok(result);
        });
        return api;
    }
}

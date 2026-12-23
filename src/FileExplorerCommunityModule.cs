using Audorix.Platform.Api.Authorization;
using Audorix.Platform.Api.Features;
using Audorix.Platform.Api.Modules;
using Audorix.Platform.Api.Persistence;

namespace Audorix.Platform.Api.Storage;

public sealed class FileExplorerCommunityModule : IPlatformModule
{
    public PlatformModuleDescriptor Descriptor { get; } = new(
        "file-explorer", "File Explorer Community", ["persistence", "storage", "access-control", "tenants"],
        PlatformModuleEdition.Community, "Audorix.Modules.FileExplorer.Community", "0.86.0");

    public void RegisterServices(WebApplicationBuilder builder)
    {
        builder.Services.AddDbContext<FileExplorerDbContext>((services, options) =>
            services.GetRequiredService<PlatformDatabaseOptions>().Configure(options,
                services.GetRequiredService<System.Data.Common.DbConnection>(), "__FileExplorerMigrationsHistory"));
        builder.Services.AddPlatformModuleMigration("file-explorer", "0001-FileExplorerOwnedFolders",
            (services, cancellationToken) => PlatformDatabaseMigrationCoordinator.MigrateAsync(
                services.GetRequiredService<FileExplorerDbContext>(), cancellationToken));
        builder.Services.AddSingleton<IPlatformPermissionDefinitionSource, FilePermissionDefinitionSource>();
        builder.Services.AddSingleton<IPlatformPermissionDefinitionSource, FileCopyPermissionDefinitionSource>();
        builder.Services.AddSingleton<IPlatformFeatureDefinitionSource, FileExplorerFeatureDefinitionSource>();
        builder.Services.AddSingleton<IPlatformModuleDefinitionSource, FileExplorerModuleDefinitionSource>();
        builder.Services.AddScoped<PlatformFileExplorerConnectorRegistry>();
        builder.Services.AddScoped<FileExplorerHostCommandRegistry>();
        builder.Services.AddScoped<PlatformFileExplorerService>();
        builder.Services.AddScoped<PlatformExternalFileExplorerService>();
        if (builder.Configuration.GetValue<bool>("Platform:FileExplorer:LocalFilesystem:Enabled"))
        {
            if (string.IsNullOrWhiteSpace(builder.Configuration["Platform:FileExplorer:LocalFilesystem:RootPath"]))
                throw new InvalidOperationException("Platform:FileExplorer:LocalFilesystem:RootPath is required when the local filesystem explorer is enabled.");
            builder.Services.AddScoped<IPlatformFileExplorerConnector, LocalFileSystemExplorerConnector>();
        }

        if (builder.Configuration.GetValue<bool>("Platform:FileExplorer:WebDav:Enabled"))
        {
            var rawUri = builder.Configuration["Platform:FileExplorer:WebDav:BaseUri"];
            if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var webDavUri) || webDavUri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(webDavUri.UserInfo) || !string.IsNullOrEmpty(webDavUri.Query) || !string.IsNullOrEmpty(webDavUri.Fragment))
                throw new InvalidOperationException("Platform:FileExplorer:WebDav:BaseUri must be an absolute HTTPS URI without embedded credentials, query, or fragment.");
            builder.Services.AddHttpClient("platform-file-explorer-webdav", client => client.Timeout = TimeSpan.FromSeconds(30))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            builder.Services.AddScoped<IPlatformFileExplorerConnector, WebDavFileExplorerConnector>();
        }
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapPlatformFileExplorerEndpoints();
}

public sealed class FileExplorerModuleDefinitionSource : IPlatformModuleDefinitionSource
{
    public IEnumerable<ModuleDefinition> GetModules() =>
    [
        new ModuleDefinition("files", "module.files.name", "module.files.description", true, true, "platform")
    ];
}

public sealed class FileExplorerFeatureDefinitionSource : IPlatformFeatureDefinitionSource
{
    public IEnumerable<FeatureDefinition> GetFeatures() =>
    [
        new FeatureDefinition("platform.files", "files", "feature.files.name", "feature.files.description", true, true,
            RequiredPermissionKey: "tenant.files.view")
    ];
}

public static class FileExplorerCommunityRegistration
{
    public static PlatformModuleRegistrationBuilder AddFileExplorerCommunity(this PlatformModuleRegistrationBuilder modules) =>
        modules.Add<FileExplorerCommunityModule>();
}

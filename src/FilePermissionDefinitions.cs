using Audorix.Platform.Api.Authorization;

namespace Audorix.Platform.Api.Storage;

internal sealed class FileCopyPermissionDefinitionSource : IPlatformPermissionDefinitionSource
{
    public IEnumerable<PermissionDefinition> GetPermissions() =>
    [
        new PermissionDefinition("tenant.files.copy", "tenant.files.copy", "tenant.files.copy", false,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Copy files", ["es"] = "Copiar archivos", ["ro"] = "Copiere fișiere"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Copy files to authorized folders.", ["es"] = "Copiar archivos a carpetas autorizadas.",
                ["ro"] = "Copiază fișiere în foldere autorizate."
            })
    ];
}

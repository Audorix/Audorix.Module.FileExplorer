# Audorix File Explorer Community

Permission-aware tenant file exploration for an Audorix SaaS modular-monolith host.

## Current package contents

- Explorer API and React view for browse, upload/download, folders, rename, copy, move and delete operations.
- Managed-file copy uses the dedicated `tenant.files.copy` permission on the source and `tenant.files.upload` on the destination; copies can target another configured managed-storage provider.
- Managed storage integration, bounded image/PDF/text previews and offline Office text previews.
- Optional tenant-isolated local filesystem and HTTPS WebDAV connectors.
- Host-provided support attachment connector integration, feature/permission definitions and explicit module registration.
- React extension props for host toolbar, item and context-menu actions, extra columns and custom preview handlers.
- Server-side host command registration with tenant/resource validation, permission and feature checks, and audit recording.

The host must provide Runtime storage, authorization, feature-policy and tenant services. File Explorer owns explicit folder metadata in `FileExplorerDbContext`, with a separate migration history and an additive migration from Runtime's legacy `PlatformFileFolders` table. Managed objects, storage providers, authorization and audit writing remain Runtime services. Folder rename/move enlist the Explorer and Runtime contexts in one transaction so folder rows and managed-object paths stay consistent. The Support module supplies its read-only attachment connector through the Runtime connector contract, so Explorer does not depend on Support persistence types.

## Install

Add the NuGet package using the same version as `Audorix.Platform.Runtime`:

```xml
<PackageReference Include="Audorix.Modules.FileExplorer.Community" Version="0.86.0" />
```

Register it with the module builder:

```csharp
modules.AddFileExplorerCommunity();
```

The corresponding React package is `@audorix/module-file-explorer-community`. The template web shell registers the exported explorer view through its installed-module view registry. Product code can register UI actions with `registerFileExplorerHostActions(...)`; actions that change server state should include a `commandId` and a matching server handler:

```csharp
services.AddFileExplorerHostCommand<ArchiveFileCommand>();

public sealed class ArchiveFileCommand : IFileExplorerHostCommandHandler
{
    public FileExplorerHostCommandDescriptor Descriptor =>
        new("product.archive-file", "tenant.files.archive", "files.archive");

    public Task<FileExplorerHostCommandResult> ExecuteAsync(
        FileExplorerHostCommandContext context, CancellationToken cancellationToken)
    {
        // Perform the product operation using the validated tenant and item context.
        return Task.FromResult(new FileExplorerHostCommandResult(RefreshExplorer: true));
    }
}
```

Register the matching UI contribution in product startup code. The action ID identifies the UI entry; `commandId` must match the server descriptor. The client permission value is informational and does not authorize the request:

```tsx
registerFileExplorerHostActions({
  id: 'product.archive-file.action',
  commandId: 'product.archive-file',
  requiredPermissionKey: 'tenant.files.archive',
  label: 'Archive',
  placement: 'context-menu',
  invoke: async () => {}
});
```

Every file operation is authorized server-side. Host actions and custom connectors must enforce tenant/provider boundaries and their own permission checks; client-provided permission metadata only controls presentation. Local filesystem exposure is disabled unless explicitly enabled and configured with a dedicated root path. WebDAV requires an HTTPS base URI; credentials should be supplied through host configuration, never embedded in the URI.

## Compatibility

This package is versioned with Runtime `0.86.0`. It is currently distributed from the template workspace's local package artifacts; the source is published in this repository. Public NuGet and npm package publication is still pending. The React package supports host toolbar/item/context-menu actions, columns and preview renderers. Managed-storage commands are checked against the handler's server-registered permission and feature requirements. Client-supplied permission keys are presentation metadata only. Handlers for external connectors must authorize the connector's own resource scope.

For existing generated applications, follow the [consumer upgrade guide](../../docs/modules/file-explorer-consumer-upgrade.md). File Explorer migration up/adoption/rollback has passed isolated SQLite and PostgreSQL qualification. Full generated-host PostgreSQL startup is qualified with the provider-specific Runtime migrations package; see [audit 91](../../docs/audit/91-postgresql-runtime-migrations.md).

## License

Copyright 2026 Audorix.

Licensed under the Apache License, Version 2.0. See LICENSE.
